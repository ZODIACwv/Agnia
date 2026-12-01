using Agnia.Core;
using Agnia.Entities;
using Agnia.Sync;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Agnia;

public partial class MainWindow
{
    private sealed record SyncSource(string Path, float[]? Vector);
    private sealed record IndexedAudio(string Id, long Size, DateTime Modified);
    private sealed record DesktopTrack(SyncTrack Track, string Path);
    private static string MobileWorkspacePath => Path.Combine(AppStorage.Root, "MobileSync.json");

    private void MobileSync_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingTracksThread is not null)
        {
            MessageBox.Show(this, "Wait for Agnia to finish indexing the library.", "Agnia", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var panel = new StackPanel { Margin = new Thickness(20) };
        var dialog = new Window
        {
            Owner = this, Title = "Agnia · Phone sync", Width = 490, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(18, 25, 22)), Content = panel
        };
        var intro = new TextBlock
        {
            Text = "Music moves from this PC to Android. Playlists, track names, genres and ratings merge in both directions.",
            Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12)
        };
        var pairing = new TextBox
        {
            IsReadOnly = true, Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap,
            Padding = new Thickness(8), Margin = new Thickness(0, 0, 0, 10)
        };
        var status = new TextBlock
        {
            Text = "For USB, enable File transfer and start USB sync in Agnia on the phone first.",
            Foreground = new SolidColorBrush(Color.FromRgb(183, 207, 193)),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12)
        };
        var buttons = new WrapPanel();
        var usb = NewButton("USB");
        var wifi = NewButton("Wi-Fi");
        var cancel = NewButton("Close");
        panel.Children.Add(intro);
        panel.Children.Add(pairing);
        panel.Children.Add(status);
        panel.Children.Add(buttons);
        buttons.Children.Add(usb);
        buttons.Children.Add(wifi);
        buttons.Children.Add(cancel);
        CancellationTokenSource? active = null;
        dialog.Closing += (_, args) =>
        {
            if (active is null)
                return;
            args.Cancel = true;
            active.Cancel();
        };
        cancel.Click += (_, _) =>
        {
            if (active is null)
                dialog.Close();
            else
                active.Cancel();
        };
        usb.Click += async (_, _) => await Run(false);
        wifi.Click += async (_, _) => await Run(true);
        dialog.ShowDialog();

        Button NewButton(string label) => new()
        {
            Content = label, MinWidth = 84, Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(0, 0, 8, 0), Style = (Style)FindResource("PlayerButton")
        };

        async Task Run(bool wireless)
        {
            if (active is not null)
                return;
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(30));
            active = cancellation;
            usb.IsEnabled = wifi.IsEnabled = false;
            cancel.Content = "Cancel";
            var progress = new Progress<string>(value => { if (active == cancellation) status.Text = value; });
            string staging = Path.Combine(AppStorage.Root, "MobileTransfer", Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(staging);
                string[] pendingNames = [];
                if (wireless)
                {
                    using var server = new LocalSyncServer();
                    var addresses = NetworkInterface.GetAllNetworkInterfaces()
                        .Where(network => network.OperationalStatus == OperationalStatus.Up)
                        .Select(network => (Network: network, Properties: network.GetIPProperties()))
                        .OrderByDescending(item => item.Properties.GatewayAddresses.Any(gateway =>
                            gateway.Address.AddressFamily == AddressFamily.InterNetwork &&
                            !System.Net.IPAddress.Any.Equals(gateway.Address)))
                        .ThenByDescending(item => item.Network.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                        .SelectMany(item => item.Properties.UnicastAddresses.Select(address => address.Address)
                            .Where(ip => ip.AddressFamily == AddressFamily.InterNetwork && !System.Net.IPAddress.IsLoopback(ip))
                            .Select(ip => (Address: ip, Adapter: item.Network.Name)))
                        .DistinctBy(item => item.Address).Select(item => $"{item.Address}:{server.Port}   ·   {item.Adapter}").ToArray();
                    if (addresses.Length == 0)
                        throw new IOException("The PC has no local IPv4 address. Connect it to the same Wi-Fi network as Android.");
                    pairing.Text = string.Join(Environment.NewLine, addresses) + Environment.NewLine + Environment.NewLine + server.Code;
                    pairing.Visibility = Visibility.Visible;
                    status.Text = "Use the address of the adapter connected to the phone’s network and enter the code. Keep this window open.";
                    string request = Path.Combine(staging, "request.zip");
                    string response = Path.Combine(staging, "response.zip");
                    await server.ServeAsync(request, response, () =>
                        Dispatcher.InvokeAsync(async () =>
                        {
                            pendingNames = await MergeFromPhoneAsync(request, response, progress, cancellation.Token);
                        }).Task.Unwrap(),
                        cancellation.Token);
                }
                else
                {
                    await UsbMobileSync.OnShellThreadAsync(async () =>
                    {
                        using var transport = await UsbMobileSync.WaitForRequestAsync(progress, cancellation.Token);
                        string request = await transport.ReadRequestAsync(staging, progress, cancellation.Token);
                        Guid exchange;
                        using (var bundle = SyncBundle.Open(request, request: true))
                            exchange = bundle.Manifest.Exchange;
                        string response = Path.Combine(staging, SyncBundle.UsbResponseName(exchange));
                        pendingNames = await Dispatcher.InvokeAsync(() =>
                            MergeFromPhoneAsync(request, response, progress, cancellation.Token)).Task.Unwrap();
                        await transport.WriteResponseAsync(response, exchange, progress, cancellation.Token);
                    });
                }
                status.Text = "PC sync complete. Agnia on the phone will finish importing the package." +
                    (pendingNames.Length == 0 ? "" : $"\nPending renames ({pendingNames.Length}) · {string.Join(", ", pendingNames.Take(3))}");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                status.Text = "Sync canceled. A new transfer can be started.";
            }
            catch (Exception ex)
            {
                status.Text = ex.Message;
            }
            finally
            {
                pairing.Visibility = Visibility.Collapsed;
                cancel.Content = "Close";
                usb.IsEnabled = wifi.IsEnabled = true;
                active = null;
                try
                {
                    if (Directory.Exists(staging))
                    {
                        foreach (string file in Directory.EnumerateFiles(staging))
                            File.Delete(file);
                        Directory.Delete(staging);
                    }
                }
                catch (IOException ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
            }
        }
    }

    private async Task<string[]> MergeFromPhoneAsync(string requestPath, string responsePath, IProgress<string> progress, CancellationToken token)
    {
        using var request = SyncBundle.Open(requestPath, request: true);
        var incoming = request.Manifest;
        var sources = TracksList.Where(track => track.Path is not null).Select(track => new SyncSource(track.Path!, track.Vector32))
            .Concat(_playlists.SelectMany(playlist => playlist.Entries).Select(entry => new SyncSource(entry.Path, null)))
            .DistinctBy(source => source.Path, TrackPaths).ToArray();

        progress.Report("Matching tracks with the phone…");
        var localTracks = await IndexForPhoneAsync(sources, progress, token);
        var byPath = localTracks.ToDictionary(track => track.Path, track => track.Track.Id, TrackPaths);
        var byId = localTracks.DistinctBy(track => track.Track.Id).ToDictionary(track => track.Track.Id, track => track.Path);
        var known = byId.Keys.ToHashSet();
        string? IdFor(string path) => byPath.GetValueOrDefault(path);
        string? PathFor(string id) => byId.GetValueOrDefault(id);
        var old = SyncState.Open(MobileWorkspacePath);
        var localLists = _playlists.Select(playlist => new PlaylistView(playlist.Id, playlist.Name,
            playlist.Entries.Where(entry => byPath.ContainsKey(entry.Path))
                .Select(entry => (entry.Id, byPath[entry.Path])).ToArray())).ToArray();
        var edits = _similarity.ObservePersonalFeedback(IdFor);
        foreach (var (id, path) in byId)
        {
            string nameKey = "name:" + id;
            if (old.ObserveTrackName(id) && (old.FeedbackEdits?.ContainsKey(nameKey) == true ||
                incoming.Workspace.FeedbackEdits?.ContainsKey(nameKey) != true))
                edits[nameKey] = Path.GetFileName(path);
        }
        var observed = old.Observe(localLists, known)
            .ObserveFeedback(edits, key => old.CanObserveDeletion(key, known));
        observed.Save(MobileWorkspacePath);
        var merged = observed.Merge(incoming.Workspace);
        token.ThrowIfCancellationRequested();
        var failedNames = new List<string>();
        foreach (var (id, path) in byId.ToArray())
        {
            string? name = merged.FeedbackEdits?.GetValueOrDefault("name:" + id)?.Value;
            if (name is null || name == Path.GetFileName(path) || !_libraryByPath.TryGetValue(path, out var track))
                continue;
            if (!IsSafeSyncedFileName(name, path))
            {
                failedNames.Add(name);
                known.Remove(id);
                continue;
            }
            string destination = Path.Combine(Path.GetDirectoryName(path)!, name);
            try
            {
                RenameLibraryTrack(track, destination);
                byId[id] = destination;
                byPath.Remove(path);
                byPath[destination] = id;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failedNames.Add(name);
                known.Remove(id);
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        _similarity.BindSyncedTracks(byId.Select(item => (item.Key, item.Value)));
        _similarity.ImportForSync(incoming.Feedback, PathFor);
        _similarity.ApplyPersonalFeedback(merged, PathFor, IdFor);
        ApplySyncedPlaylists(merged, byId, byPath);
        (merged with { ObservedTracks = known }).Save(MobileWorkspacePath);
        RefreshTracklistQuery();
        RefreshPersonalizedMap();

        var phoneIds = incoming.Tracks.Select(track => track.Id).ToHashSet();
        var catalog = localTracks.DistinctBy(track => track.Track.Id)
            .Select(item => item.Track with { FileName = Path.GetFileName(byId[item.Track.Id]) }).ToArray();
        string[] missing = catalog.Where(track => !phoneIds.Contains(track.Id)).Select(track => track.Id).ToArray();
        string feedback = _similarity.ExportForSync(IdFor);
        string notes = failedNames.Count > 0 ? $" · {failedNames.Count:N0} rename(s) could not be applied" : "";
        var manifest = new SyncManifest(incoming.Exchange, false, merged with { ObservedTracks = null }, feedback,
            ContrastiveEncoder.CacheFileName, catalog, missing);
        progress.Report($"Packing {missing.Length:N0} new audio files{notes}");
        await SyncBundle.WriteAsync(responsePath, manifest, byId,
            new Progress<int>(count => progress.Report($"Packed {count:N0} / {missing.Length:N0} files{notes}")), token);
        return failedNames.ToArray();
    }

    private static bool IsSafeSyncedFileName(string name, string oldPath) =>
        name.Length is > 0 and <= 255 && name == Path.GetFileName(name) &&
        name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        Path.GetExtension(name).Equals(Path.GetExtension(oldPath), StringComparison.OrdinalIgnoreCase);

    private static Task<DesktopTrack[]> IndexForPhoneAsync(SyncSource[] sources, IProgress<string> progress, CancellationToken token) =>
        Task.Run(async () =>
        {
            string indexPath = Path.Combine(AppStorage.Root, "MobileAudioIndex.json");
            var previous = File.Exists(indexPath)
                ? JsonSerializer.Deserialize<Dictionary<string, IndexedAudio>>(File.ReadAllText(indexPath)) ?? []
                : [];
            var indexed = new Dictionary<string, IndexedAudio>(TrackPaths);
            var tracks = new List<DesktopTrack>();
            int count = 0;
            foreach (var source in sources)
            {
                token.ThrowIfCancellationRequested();
                var info = new FileInfo(source.Path);
                if (!info.Exists || info.Length == 0)
                    continue;
                long length = info.Length;
                DateTime modified = info.LastWriteTimeUtc;
                if (!previous.TryGetValue(source.Path, out var cached) || cached.Size != length || cached.Modified != modified)
                {
                    await using var audio = File.OpenRead(source.Path);
                    cached = new IndexedAudio(await SyncFiles.HashAsync(audio, token), length, modified);
                }
                indexed[source.Path] = cached;
                float[]? vector = SimilarityFeedback.ValidVector(source.Vector) ? source.Vector : null;
                tracks.Add(new DesktopTrack(new SyncTrack(cached.Id, info.Name, length, vector), source.Path));
                if (++count % 40 == 0)
                    progress.Report($"Matched {count:N0} / {sources.Length:N0} files");
            }
            SyncFiles.WriteJson(indexPath, indexed);
            return tracks.ToArray();
        }, token);

    private void ApplySyncedPlaylists(SyncState workspace, Dictionary<string, string> byId, Dictionary<string, string> byPath)
    {
        var visible = workspace.Visible(byId.Keys.ToHashSet()).ToArray();
        var active = _activePlaylist;
        _syncingWorkspace = true;
        try
        {
            foreach (var deleted in _playlists.Where(playlist => workspace.Playlists.GetValueOrDefault(playlist.Id)?.Deleted == true).ToArray())
                _playlists.Remove(deleted);
            foreach (var incoming in visible)
            {
                var list = _playlists.FirstOrDefault(item => item.Id == incoming.Id);
                if (list is null)
                {
                    list = new TrackPlaylist { Id = incoming.Id };
                    _playlists.Add(list);
                }
                list.Name = incoming.Name;
                var rows = incoming.Entries.Select(entry => new TrackPlaylistEntry(entry.Id, byId[entry.Track])).ToList();
                var mergedIds = rows.Select(entry => entry.Id).ToHashSet();
                rows.AddRange(list.Entries.Where(entry => !mergedIds.Contains(entry.Id) && !byPath.ContainsKey(entry.Path) &&
                    workspace.Playlists[incoming.Id].Entries.GetValueOrDefault(entry.Id)?.Deleted != true));
                list.Entries = rows;
            }
            if (_playlists.Count == 0)
                _playlists.Add(new TrackPlaylist());
            if (_playingPlaylist is not null && !_playlists.Contains(_playingPlaylist))
                _playingPlaylist = null;
            ActivatePlaylist(active is not null && _playlists.Contains(active) ? active : _playlists[0]);
        }
        finally
        {
            _syncingWorkspace = false;
        }
        UpdatePlaybackList();
        SaveTracklists(throwOnFailure: true);
    }
}
