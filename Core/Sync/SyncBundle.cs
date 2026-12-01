using System.IO;
using System.IO.Compression;
using System.Text.Json;

namespace Agnia.Sync;

internal sealed record SyncManifest(Guid Exchange, bool Request, SyncState Workspace, string Feedback,
    string Encoder, SyncTrack[] Tracks, string[] Audio);

internal sealed class SyncBundle : IDisposable
{
    private const string ManifestName = "agnia-sync-v1.json";
    private const string AudioPrefix = "audio/";
    private const long MetadataLimit = 128L * 1024 * 1024;
    internal const string RequestExtension = ".agnia-request.zip";
    internal const string ResponseExtension = ".agnia-sync.zip";
    internal static string UsbResponseName(Guid exchange) => $"Agnia-{exchange:N}{ResponseExtension}";
    internal static string UsbReadyName(Guid exchange) => $"Agnia-{exchange:N}.agnia-ready";
    private readonly ZipArchive _archive;

    internal SyncManifest Manifest { get; }

    private SyncBundle(ZipArchive archive, SyncManifest manifest)
    {
        _archive = archive;
        Manifest = manifest;
    }

    internal static SyncBundle Open(string path, bool request) => Open(File.OpenRead(path), request);

    internal static SyncBundle Open(Stream input, bool request)
    {
        ZipArchive? archive = null;
        try
        {
            if (!input.CanSeek)
                throw new IOException("The Agnia sync package must be on seekable storage.");
            archive = new ZipArchive(input, ZipArchiveMode.Read);
            var header = archive.GetEntry(ManifestName);
            if (header is null || header.Length > MetadataLimit)
                throw new InvalidDataException("Invalid or oversized Agnia sync manifest.");
            using var stream = header.Open();
            var manifest = JsonSerializer.Deserialize<SyncManifest>(stream);
            if (manifest is null || manifest.Request != request || manifest.Exchange == Guid.Empty ||
                manifest.Workspace is null || string.IsNullOrWhiteSpace(manifest.Encoder) ||
                manifest.Tracks is null || manifest.Audio is null || manifest.Feedback is null ||
                manifest.Tracks.Any(t => t is null || !SyncFiles.IsTrackId(t.Id) || t.Length < 1 ||
                    string.IsNullOrWhiteSpace(t.FileName) || t.FileName.IndexOfAny(['/', '\\', ':']) >= 0 ||
                    t.Vector is not null && (t.Vector.Length != 32 || t.Vector.Any(v => !float.IsFinite(v)))) ||
                manifest.Tracks.Select(t => t.Id).Distinct().Count() != manifest.Tracks.Length ||
                request && manifest.Audio.Length != 0)
                throw new InvalidDataException("Invalid Agnia sync manifest.");
            manifest.Workspace.Validate();
            var tracks = manifest.Tracks.ToDictionary(t => t.Id, StringComparer.Ordinal);
            foreach (string id in manifest.Audio)
                if (id is null || !tracks.TryGetValue(id, out var track) || archive.GetEntry(AudioPrefix + id)?.Length != track.Length)
                    throw new InvalidDataException("Invalid audio entry in the Agnia sync package.");
            if (manifest.Audio.Distinct().Count() != manifest.Audio.Length)
                throw new InvalidDataException("Duplicate audio entries in the Agnia sync package.");
            return new SyncBundle(archive, manifest);
        }
        catch
        {
            if (archive is not null)
                archive.Dispose();
            else
                input.Dispose();
            throw;
        }
    }

    internal Stream OpenAudio(string id) =>
        _archive.GetEntry(AudioPrefix + id)?.Open() ?? throw new InvalidDataException("Audio entry not found.");

    internal static async Task WriteAsync(string path, SyncManifest manifest, IReadOnlyDictionary<string, string> audioPaths,
        IProgress<int>? progress, CancellationToken token)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = File.Create(temporary))
            {
                using var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
                await using (var metadata = archive.CreateEntry(ManifestName, CompressionLevel.Fastest).Open())
                    await JsonSerializer.SerializeAsync(metadata, manifest, cancellationToken: token).ConfigureAwait(false);
                int copied = 0;
                foreach (string id in manifest.Audio)
                {
                    token.ThrowIfCancellationRequested();
                    await using var source = File.OpenRead(audioPaths[id]);
                    await using var destination = archive.CreateEntry(AudioPrefix + id, CompressionLevel.NoCompression).Open();
                    await source.CopyToAsync(destination, token).ConfigureAwait(false);
                    progress?.Report(++copied);
                }
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public void Dispose() => _archive.Dispose();
}
