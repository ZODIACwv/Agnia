using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Agnia.Sync;

internal sealed class LocalSyncServer : IDisposable
{
    private const int PinBytes = 6;
    private const int PreferredPort = 49716;
    private const string ServerName = "agnia.local";
    private const long RequestLimit = 128L * 1024 * 1024;
    private const long ResponseLimit = 512L * 1024 * 1024 * 1024;
    private readonly TcpListener _listener;
    private readonly X509Certificate2 _certificate;
    private readonly string _secret = RandomNumberGenerator.GetInt32(0, 1000000).ToString("D6");

    internal string Code { get; }
    internal int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    internal LocalSyncServer()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=" + ServerName, key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(ServerName);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-2), DateTimeOffset.UtcNow.AddHours(1));
        // Schannel needs an OS-backed private key. The imported key is temporary
        // and the certificate is pinned by the phone instead of being trusted system-wide.
        byte[] pfx = generated.Export(X509ContentType.Pkcs12);
        try
        {
            _certificate = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfx);
        }
        Code = Pin(_certificate) + "-" + _secret;
        try
        {
            _listener = StartListener(PreferredPort);
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
        {
            _listener = StartListener(0);
        }
        catch
        {
            _certificate.Dispose();
            throw;
        }
    }

    private static TcpListener StartListener(int port)
    {
        var listener = new TcpListener(IPAddress.Any, port);
        listener.Start(2);
        return listener;
    }

    internal async Task ServeAsync(string request, string response, Func<Task> prepareResponse, CancellationToken token)
    {
        while (true)
        {
            using var client = await _listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            using var stream = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(token);
            handshake.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate },
                    handshake.Token).ConfigureAwait(false);
                byte[] secret = new byte[6];
                await stream.ReadExactlyAsync(secret, handshake.Token).ConfigureAwait(false);
                if (!CryptographicOperations.FixedTimeEquals(secret, Encoding.ASCII.GetBytes(_secret)))
                {
                    await stream.WriteAsync(new byte[] { 0 }, handshake.Token).ConfigureAwait(false);
                    continue;
                }
            }
            catch (Exception ex) when (ex is IOException or AuthenticationException ||
                                       ex is OperationCanceledException && !token.IsCancellationRequested)
            {
                continue;
            }

            await stream.WriteAsync(new byte[] { 1 }, token).ConfigureAwait(false);
            await ReceiveFileAsync(stream, request, RequestLimit, progress: null, token).ConfigureAwait(false);
            await prepareResponse().ConfigureAwait(false);
            await SendFileAsync(stream, response, token).ConfigureAwait(false);
            return;
        }
    }

    internal static async Task ExchangeAsync(string endpoint, string code, string request, string response,
        IProgress<long>? progress, CancellationToken token)
    {
        if (!IPEndPoint.TryParse(endpoint.Split('·', 2)[0].Trim(), out var target) || target.Port < 1)
            throw new ArgumentException("Введите IP-адрес и порт с ПК, например 192.168.1.20:45000.");
        string[] parts = code.Trim().ToUpperInvariant().Split('-');
        if (parts is not [{ Length: PinBytes * 2 }, { Length: 6 }] ||
            !parts[0].All(char.IsAsciiHexDigit) || !parts[1].All(char.IsAsciiDigit))
            throw new ArgumentException("Введите код из окна Agnia на ПК.");

        using var client = new TcpClient(target.AddressFamily);
        using var connect = CancellationTokenSource.CreateLinkedTokenSource(token);
        connect.CancelAfter(TimeSpan.FromSeconds(15));
        bool paired = false;
        try
        {
            await client.ConnectAsync(target.Address, target.Port, connect.Token).ConfigureAwait(false);
            using var stream = new SslStream(client.GetStream(), leaveInnerStreamOpen: false,
                (_, certificate, _, _) => certificate is not null && Pin(certificate) == parts[0]);
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = ServerName },
                connect.Token).ConfigureAwait(false);
            await stream.WriteAsync(Encoding.ASCII.GetBytes(parts[1]), connect.Token).ConfigureAwait(false);
            byte[] accepted = new byte[1];
            await stream.ReadExactlyAsync(accepted, connect.Token).ConfigureAwait(false);
            if (accepted[0] != 1)
                throw new InvalidDataException("ПК отклонил код подключения.");
            paired = true;
            await SendFileAsync(stream, request, token).ConfigureAwait(false);
            progress?.Report(0);
            await ReceiveFileAsync(stream, response, ResponseLimit, progress, token).ConfigureAwait(false);
        }
        catch (AuthenticationException ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            throw new AuthenticationException("Не удалось проверить ПК. Сверьте адрес и код из текущего окна Agnia.", ex);
        }
        catch (SocketException ex)
        {
            throw new IOException("Телефон не смог подключиться к ПК. Проверьте адрес и подключение к одной сети.", ex);
        }
        catch (IOException ex) when (!paired)
        {
            throw new IOException($"Соединение с {target} закрылось до начала обмена. Выберите в окне ПК адрес адаптера, подключённого к сети телефона.", ex);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException("Не удалось подключиться к Agnia на ПК за 15 секунд.");
        }
    }

    private static string Pin(X509Certificate certificate) =>
        Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()).AsSpan(0, PinBytes));

    private static async Task SendFileAsync(Stream stream, string file, CancellationToken token)
    {
        await using var source = File.OpenRead(file);
        byte[] size = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(size, source.Length);
        await stream.WriteAsync(size, token).ConfigureAwait(false);
        await source.CopyToAsync(stream, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    private static async Task ReceiveFileAsync(Stream stream, string file, long limit, IProgress<long>? progress, CancellationToken token)
    {
        byte[] header = new byte[8];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        long remaining = BinaryPrimitives.ReadInt64LittleEndian(header);
        if (remaining <= 0 || remaining > limit)
            throw new InvalidDataException("Invalid Agnia sync payload size.");
        await using var output = File.Create(file);
        byte[] buffer = new byte[128 * 1024];
        long reported = 0;
        while (remaining > 0)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), token).ConfigureAwait(false);
            if (read == 0)
                throw new EndOfStreamException("The Agnia sync connection ended early.");
            await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            remaining -= read;
            if (output.Position - reported >= 4 * 1024 * 1024 || remaining == 0)
            {
                reported = output.Position;
                progress?.Report(reported);
            }
        }
    }

    public void Dispose()
    {
        _listener.Stop();
        _certificate.Dispose();
    }
}
