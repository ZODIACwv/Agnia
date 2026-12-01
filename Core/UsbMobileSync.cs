using Agnia.Sync;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Agnia.Core;

internal sealed class UsbMobileSync : IDisposable
{
    private sealed class RequestNotReadyException(bool phoneVisible) : IOException
    {
        internal bool PhoneVisible { get; } = phoneVisible;
    }
    private const int ThisPc = 17;
    private const int SilentCopy = 4 | 16 | 512 | 1024;
    private readonly dynamic _shell;
    private readonly dynamic _folder;
    private readonly string _name;

    private UsbMobileSync()
    {
        var shellType = Type.GetTypeFromProgID("Shell.Application")
            ?? throw new PlatformNotSupportedException("Windows Shell is unavailable.");
        _shell = Activator.CreateInstance(shellType) ?? throw new IOException("Windows Shell could not be opened.");
        try
        {
            dynamic computer = _shell.NameSpace(ThisPc);
            var matches = new List<(object Folder, string Name)>();
            bool phoneVisible = false;
            foreach (dynamic device in computer.Items())
            {
                if (device.IsFileSystem || !device.IsFolder)
                    continue;
                dynamic? volumes = FolderOf(device);
                if (volumes is null)
                    continue;
                phoneVisible = true;
                AddIfReady((object)volumes, (string)device.Name);
                foreach (dynamic volume in volumes.Items())
                {
                    object? root = FolderOf((object)volume);
                    if (root is not null)
                        AddIfReady(root, (string)device.Name);
                }
            }
            if (matches.Count == 0)
                throw new RequestNotReadyException(phoneVisible);
            if (matches.Count > 1)
                throw new IOException("Найдено несколько запросов на разных устройствах. Оставьте подключённым один телефон.");
            (_folder, _name) = matches[0];
            void AddIfReady(object root, string name)
            {
                dynamic storage = root;
                dynamic? documents = FolderOf(Find(storage, "Documents"));
                if (documents is null)
                    return;
                object? folder = FolderOf(Find(documents, "Agnia"));
                if (folder is not null && !Requests(folder).IsEmpty)
                    matches.Add((folder, name));
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal static async Task<UsbMobileSync> WaitForRequestAsync(IProgress<string> progress, CancellationToken token)
    {
        bool? visible = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            while (true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                try { return new UsbMobileSync(); }
                catch (RequestNotReadyException ex)
                {
                    if (visible != ex.PhoneVisible)
                    {
                        visible = ex.PhoneVisible;
                        progress.Report(ex.PhoneVisible
                            ? "Windows sees a portable device. Start USB sync in Agnia on the phone."
                            : "Windows does not see a portable device. Unlock the phone and choose File transfer.");
                    }
                    await Task.Delay(1000, timeout.Token);
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException(visible == true
                ? "Windows sees a portable device, but no sync request arrived in Documents/Agnia."
                : "Windows could not find a portable device. Check File transfer mode and the USB cable.");
        }
    }

    internal static Task OnShellThreadAsync(Func<Task> transfer)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.BeginInvoke(new Action(async () =>
            {
                try
                {
                    await transfer();
                    completion.SetResult();
                }
                catch (OperationCanceledException ex)
                {
                    completion.SetCanceled(ex.CancellationToken);
                }
                catch (Exception ex)
                {
                    completion.SetException(ex);
                }
                finally
                {
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            }));
            Dispatcher.Run();
        }) { IsBackground = true, Name = "Agnia USB" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static object? FolderOf(object? value)
    {
        if (value is null)
            return null;
        dynamic item = value;
        try { return item.IsFolder ? item.GetFolder : null; }
        catch (COMException) { return null; }
    }

    private static (bool IsEmpty, string Name, long Size) Requests(object location)
    {
        dynamic folder = location;
        string name = "";
        long size = 0;
        foreach (dynamic item in folder.Items())
        {
            string candidate = FileName(item);
            if (!candidate.StartsWith("Agnia-", StringComparison.OrdinalIgnoreCase) ||
                !candidate.EndsWith(SyncBundle.RequestExtension, StringComparison.OrdinalIgnoreCase) ||
                string.CompareOrdinal(candidate, name) <= 0)
                continue;
            long bytes = Size(item);
            name = candidate;
            size = bytes;
        }
        return (name.Length == 0, name, size);
    }

    internal async Task<string> ReadRequestAsync(string targetDirectory, IProgress<string> progress, CancellationToken token)
    {
        (bool empty, string name, long bytes) = Requests((object)_folder);
        if (empty)
            throw new IOException("Телефон ещё не создал запрос на слияние.");
        dynamic? destination = _shell.NameSpace(targetDirectory);
        dynamic? source = Find(_folder, name);
        if (destination is null || source is null)
            throw new IOException("Нужный файл недоступен. Проверьте подключение телефона.");
        string path = Path.Combine(targetDirectory, name);
        progress.Report("Чтение запроса · " + _name);
        destination.CopyHere(source, SilentCopy);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            while (!RequestCopyComplete(path, bytes))
                await Task.Delay(400, timeout.Token);
            return path;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException("Windows не смогла прочитать запрос через USB.");
        }
    }

    private static bool RequestCopyComplete(string path, long expectedSize)
    {
        try
        {
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (expectedSize > 0 && file.Length != expectedSize)
                return false;
            using var bundle = SyncBundle.Open(file, request: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException)
        {
            return false;
        }
    }

    internal async Task WriteResponseAsync(string path, Guid exchange, IProgress<string> progress, CancellationToken token)
    {
        progress.Report("Передача файлов · " + _name);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(20));
        try
        {
            await CopyToPhoneAsync(path, timeout.Token);
            string ready = Path.Combine(Path.GetDirectoryName(path)!, SyncBundle.UsbReadyName(exchange));
            await File.WriteAllTextAsync(ready, new FileInfo(path).Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
                timeout.Token);
            await CopyToPhoneAsync(ready, timeout.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException("Windows не подтвердила передачу через USB. Проверьте результат на телефоне.");
        }
    }

    private async Task CopyToPhoneAsync(string path, CancellationToken token)
    {
        string name = Path.GetFileName(path);
        long bytes = new FileInfo(path).Length;
        _folder.CopyHere(path, SilentCopy);
        while (Find(_folder, name) is not { } item || Size(item) != bytes)
            await Task.Delay(750, token);
    }

    private static object? Find(dynamic folder, string name)
    {
        foreach (dynamic item in folder.Items())
            if (string.Equals(FileName(item), name, StringComparison.OrdinalIgnoreCase) ||
                string.Equals((string)item.Name, name, StringComparison.OrdinalIgnoreCase))
                return item;
        return null;
    }

    private static long Size(dynamic item)
    {
        try
        {
            object? size = item.ExtendedProperty("System.Size");
            long bytes = size is null ? 0 : Convert.ToInt64(size);
            return bytes > 0 ? bytes : Convert.ToInt64(item.Size);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or OverflowException)
        {
            return 0;
        }
    }

    private static string FileName(dynamic item)
    {
        try { return item.ExtendedProperty("System.FileName") as string ?? (string)item.Name; }
        catch (COMException) { return (string)item.Name; }
    }

    public void Dispose()
    {
        if (Marshal.IsComObject(_shell))
            Marshal.ReleaseComObject(_shell);
    }
}
