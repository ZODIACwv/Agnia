using Agnia.Core;
using Agnia.Entities;
using Newtonsoft.Json;
using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;

namespace Agnia;

public partial class MainWindow
{
    private sealed record SavedTracklists(int ActiveIndex, List<TracklistTab> Tabs, List<TrackPlaylist>? Playlists = null);

    private sealed class LibraryTracks : ObservableCollection<TrackPosition>
    {
        internal void ReplaceWith(IReadOnlyList<TrackPosition> tracks)
        {
            CheckReentrancy();
            Items.Clear();
            foreach (var track in tracks)
                Items.Add(track);
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }

    private sealed class TracklistOrder : IComparer
    {
        public int Compare(object? x, object? y)
        {
            if (x is not TrackPosition first || y is not TrackPosition second)
                return 0;
            int pinned = second.IsPinned.CompareTo(first.IsPinned);
            return pinned != 0 ? pinned : first.LibraryOrder.CompareTo(second.LibraryOrder);
        }
    }

    private readonly LibraryTracks _libraryTracks = new();
    private readonly ObservableCollection<TracklistTab> _tabs = [];
    private readonly ObservableCollection<TrackPlaylist> _playlists = [];
    private readonly ObservableCollection<PlaylistTrackRow> _playlistTracks = [];
    private readonly Dictionary<string, TrackPosition> _libraryByPath = new(TrackPaths);
    private TracklistTab? _activeTab;
    private TrackPlaylist? _activePlaylist;
    private TrackPlaylist? _playingPlaylist;
    private ScrollViewer? _tracklistScroll;
    private TrackPosition? _pinnedBoundary;
    private bool _syncingWorkspace;
    private int _scrollRevision;
    private bool _scrollRestorePending;
    private string? _playlistTrainingStatus;

    private static string TracklistsPath => Path.Combine(AppStorage.Root, "Tracklists.json");

    private void InitializeTracklists()
    {
        SavedTracklists? saved = null;
        try
        {
            if (File.Exists(TracklistsPath))
                saved = JsonConvert.DeserializeObject<SavedTracklists>(File.ReadAllText(TracklistsPath));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to load tracklist tabs: {ex}");
        }

        foreach (var tab in saved?.Tabs ?? [])
        {
            if (tab is null)
                continue;
            tab.Name = string.IsNullOrWhiteSpace(tab.Name) ? "Library" : tab.Name;
            tab.Search ??= string.Empty;
            tab.Offset = double.IsFinite(tab.Offset) ? Math.Max(0, tab.Offset) : 0;
            tab.Selection = CleanPaths(tab.Selection).ToArray();
            tab.Pins = CleanPaths(tab.Pins).ToHashSet(TrackPaths);
            _tabs.Add(tab);
        }
        if (_tabs.Count == 0)
            _tabs.Add(new TracklistTab());

        foreach (var playlist in saved?.Playlists ?? [])
        {
            if (playlist is null || _playlists.Any(item => item.Id == playlist.Id))
                continue;
            playlist.Name = string.IsNullOrWhiteSpace(playlist.Name) ? "Playlist" : playlist.Name;
            var oldSelection = CleanPaths(playlist.Selection).ToHashSet(TrackPaths);
            var entryIds = new HashSet<Guid>();
            playlist.Entries = (playlist.Entries ?? [])
                .Where(entry => entry is not null && !string.IsNullOrWhiteSpace(entry.Path))
                .Select(entry => entry.Id != Guid.Empty && entryIds.Add(entry.Id) ? entry : NewPlaylistEntry(entry.Path))
                .ToList();
            if (playlist.LegacyTracks is { } oldTracks && playlist.Entries.Count == 0)
            {
                playlist.Entries.AddRange(oldTracks.Where(path => !string.IsNullOrWhiteSpace(path)).Select(NewPlaylistEntry));
                playlist.Selection = playlist.Entries.Where(entry => oldSelection.Contains(entry.Path)).Select(entry => entry.Key).ToArray();
                playlist.SelectionAnchor = playlist.Entries.LastOrDefault(entry => TrackPaths.Equals(entry.Path, playlist.SelectionAnchor))?.Key;
            }
            else
                playlist.Selection = playlist.Entries.Where(entry => oldSelection.Contains(entry.Key)).Select(entry => entry.Key).ToArray();
            playlist.LegacyTracks = null;
            _playlists.Add(playlist);
        }
        foreach (var tab in _tabs)
        {
            if (tab.Playlist is not null && !_playlists.Any(playlist => playlist.Id == tab.PlaylistId))
            {
                var playlist = new TrackPlaylist
                {
                    Name = tab.Name,
                    Entries = tab.Playlist.Where(path => !string.IsNullOrWhiteSpace(path)).Select(NewPlaylistEntry).ToList()
                };
                _playlists.Add(playlist);
                tab.PlaylistId = playlist.Id;
            }
            tab.Playlist = null;
        }
        if (_playlists.Count == 0)
            _playlists.Add(new TrackPlaylist());

        ((ListCollectionView)TracksView).CustomSort = new TracklistOrder();
        TracklistItems.ItemsSource = TracksView;
        PlaylistItems.ItemsSource = _playlistTracks;
        PlaylistPicker.ItemsSource = _playlists;
        TracklistTabs.ItemsSource = _tabs;
        TracklistTabs.SelectedIndex = Math.Clamp(saved?.ActiveIndex ?? 0, 0, _tabs.Count - 1);
    }

    private static IEnumerable<string> CleanPaths(IEnumerable<string>? paths) =>
        (paths ?? []).Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(TrackPaths);

    private static TrackPlaylistEntry NewPlaylistEntry(string path) => new(Guid.NewGuid(), path);

    private void SaveTracklists(bool throwOnFailure = false)
    {
        CaptureTracklistPosition();
        string path = TracklistsPath;
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            try
            {
                File.WriteAllText(temporary, JsonConvert.SerializeObject(new SavedTracklists(
                    TracklistTabs.SelectedIndex, [.. _tabs], [.. _playlists])));
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
        catch (Exception ex) when (!throwOnFailure)
        {
            Debug.WriteLine($"Failed to save tracklist tabs: {ex}");
            PlaylistStatus.Text = "Could not save this tab.";
        }
    }

    private void CaptureTracklistPosition()
    {
        if (_activeTab is null || _syncingWorkspace)
            return;
        if (!_scrollRestorePending && _tracklistScroll is not null)
            _activeTab.Offset = _tracklistScroll.VerticalOffset;
    }

    private void RestoreTracklistPosition()
    {
        if (_activeTab is not { } tab)
            return;

        ApplyListSelection(TracklistItems, tab.Selection);

        _scrollRestorePending = true;
        int revision = ++_scrollRevision;
        Dispatcher.InvokeAsync(() =>
        {
            if (revision != _scrollRevision)
                return;
            TracklistItems.UpdateLayout();
            if (_tracklistScroll is null)
            {
                TracklistItems.ApplyTemplate();
                _tracklistScroll = TracklistItems.Template.FindName("PART_ScrollViewer", TracklistItems) as ScrollViewer;
                if (_tracklistScroll is null &&
                    System.Windows.Media.VisualTreeHelper.GetChildrenCount(TracklistItems) > 0 &&
                    System.Windows.Media.VisualTreeHelper.GetChild(TracklistItems, 0) is Decorator decorator)
                    _tracklistScroll = decorator.Child as ScrollViewer;
            }
            _tracklistScroll?.ScrollToVerticalOffset(tab.Offset);
            _scrollRestorePending = false;
        }, DispatcherPriority.Loaded);
    }

    private void Tracklist_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is ScrollViewer scroll)
            _tracklistScroll = scroll;
    }

    private void CenterTracklistOn(string path, bool followOnly = false)
    {
        if (_activeTab is not { } tab || !_libraryByPath.TryGetValue(path, out var track))
            return;
        int revision = ++_scrollRevision;
        string search = tab.Search;
        _scrollRestorePending = true;
        Dispatcher.InvokeAsync(() =>
        {
            if (revision != _scrollRevision)
                return;
            _scrollRestorePending = false;
            if (!ReferenceEquals(tab, _activeTab) || tab.Search != search || !TracklistItems.Items.Contains(track) ||
                (followOnly && (!tab.FollowPlayback || !ReferenceEquals(_currentTrack, track))))
                return;
            TracklistItems.ScrollIntoView(track);
            TracklistItems.UpdateLayout();
            if (_tracklistScroll is { } scroll &&
                TracklistItems.ItemContainerGenerator.ContainerFromItem(track) is ListBoxItem row)
            {
                double center = row.TranslatePoint(new Point(0, row.ActualHeight / 2), scroll).Y;
                scroll.ScrollToVerticalOffset(Math.Clamp(scroll.VerticalOffset + center - scroll.ViewportHeight / 2,
                    0, scroll.ScrollableHeight));
            }
        }, DispatcherPriority.Loaded);
    }

    private void CenterFollowedTrack()
    {
        if (_activeTab?.FollowPlayback == true && _currentTrack?.Path is { } path)
            CenterTracklistOn(path, followOnly: true);
    }

    private void Tracklist_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.HeightChanged)
            CenterFollowedTrack();
    }

    private void FollowTrack_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTab is not { } tab)
            return;
        tab.FollowPlayback = !tab.FollowPlayback;
        UpdateFollowButton();
        RefreshTracklistQuery();
        SaveTracklists();
    }

    private void UpdateFollowButton()
    {
        bool follows = _activeTab?.FollowPlayback == true;
        FollowTrackButton.Tag = follows;
        FollowTrackButton.ToolTip = follows ? "Stop following the playing track" : "Keep the playing track centered in Tracklist";
    }

    private void OnMapTrackClicked(TrackPosition track)
    {
        PlayTrack(track);
        if (_activeTab is { } tab)
        {
            string? reveal = !MatchesQuery(track, _trackSearch) &&
                (!tab.FollowPlayback || !ReferenceEquals(track, _currentTrack)) ? track.Path : null;
            if (!TrackPaths.Equals(tab.RevealedTrack, reveal))
            {
                tab.RevealedTrack = reveal;
                RefreshTracklistQuery();
            }
        }
        if (track.Path is { } path)
            CenterTracklistOn(path);
    }

    private void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource != TracklistTabs || TracklistTabs.SelectedItem is not TracklistTab next)
            return;
        CancelTrackGesture();
        CaptureTracklistPosition();
        _activeTab = next;
        UpdateFollowButton();
        _playlistTrainingStatus = null;
        _syncingWorkspace = true;
        try
        {
            SearchQuery = next.Search;
            RefreshPins();
            ActivatePlaylist(_playlists.FirstOrDefault(playlist => playlist.Id == next.PlaylistId) ?? _playlists[0]);
            RestoreTracklistPosition();
        }
        finally
        {
            _syncingWorkspace = false;
        }
        UpdatePlaylistActions();
        UpdateTabPositions();
        CenterFollowedTrack();
    }

    private void AddTab_Click(object sender, RoutedEventArgs e)
    {
        int number = 2;
        while (_tabs.Any(tab => string.Equals(tab.Name, $"Tab {number}", StringComparison.OrdinalIgnoreCase)))
            number++;
        var next = new TracklistTab { Name = $"Tab {number}", PlaylistId = _activePlaylist?.Id ?? Guid.Empty };
        _tabs.Add(next);
        TracklistTabs.SelectedItem = next;
        TracklistTabs.ScrollIntoView(next);
        SaveTracklists();
    }

    private void Tabs_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(TracklistTabs, source) is ListBoxItem item)
            TracklistTabs.SelectedItem = item.Content;
    }

    private void TabMenu_Opened(object sender, RoutedEventArgs e) => CloseTabItem.IsEnabled = _tabs.Count > 1;

    private void RenameTab_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTab is { } tab && PromptForName("Rename tracklist tab", tab.Name, "Rename") is { } name)
        {
            tab.Name = name;
            UpdateTabPositions();
            SaveTracklists();
        }
    }

    private string? PromptForName(string title, string name, string action)
    {
        var input = new TextBox
        {
            Text = name, MaxLength = 50, Margin = new Thickness(0, 0, 0, 10),
            Style = (Style)FindResource("PlayerTextBox")
        };
        AutomationProperties.SetName(input, title);
        var save = new Button
        {
            Content = action, IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right,
            Style = (Style)FindResource("PlayerPrimaryButton")
        };
        var panel = new StackPanel { Margin = new Thickness(12) };
        panel.Children.Add(input);
        panel.Children.Add(save);
        var dialog = new Window
        {
            Title = title, Owner = this, Width = 290, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            Background = (System.Windows.Media.Brush)FindResource("PlayerControlBackground"),
            Content = panel
        };
        save.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(input.Text))
                dialog.DialogResult = true;
        };
        dialog.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        return dialog.ShowDialog() == true ? input.Text.Trim() : null;
    }

    private void CloseTab_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTab is not { } tab || _tabs.Count <= 1)
            return;
        if (tab.Pins.Count > 0 &&
            MessageBox.Show(this, $"Close “{tab.Name}” and discard its pins?", "Close tab",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;

        int index = _tabs.IndexOf(tab);
        TracklistTabs.SelectedIndex = index == 0 ? 1 : index - 1;
        _tabs.Remove(tab);
        SaveTracklists();
    }

    private void ReplaceTrackList(IReadOnlyList<TrackPosition> tracks)
    {
        CancelTrackGesture();
        CaptureTracklistPosition();
        _syncingWorkspace = true;
        try
        {
            _libraryByPath.Clear();
            for (int i = 0; i < tracks.Count; i++)
            {
                var track = tracks[i];
                track.LibraryOrder = i;
                if (track.Path is { } path)
                {
                    track.Name = Clasterizer.FormatTrackName(path, false);
                    track.IsPinned = _activeTab?.Pins.Contains(path) == true;
                    track.IsLinked = _similarity.IsLinked(path);
                    _libraryByPath[path] = track;
                }
            }
            _libraryTracks.ReplaceWith(tracks);
            RefreshTracklistRows();
            RefreshPlaylist();
            RestoreTracklistPosition();
            UpdatePlaybackList();
            SetPlayingTrack(_currentTrack?.Path);
        }
        finally
        {
            _syncingWorkspace = false;
        }
        UpdatePlaylistActions();
    }

    private void RefreshPins()
    {
        foreach (var track in TracksList)
            track.IsPinned = track.Path is { } path && _activeTab?.Pins.Contains(path) == true;
        TracksView.Refresh();
        RefreshTracklistRows();
        UpdateCanvasFilter();
    }

    private void RefreshTracklistRows()
    {
        TrackPosition? boundary = null;
        int index = 0;
        foreach (TrackPosition track in TracksView)
        {
            track.ListNumber = TrackPosition.FormatListNumber(index++);
            if (track.IsPinned)
                boundary = track;
        }
        if (ReferenceEquals(boundary, _pinnedBoundary))
            return;
        if (_pinnedBoundary is not null)
            _pinnedBoundary.IsPinnedBoundary = false;
        _pinnedBoundary = boundary;
        if (boundary is not null)
            boundary.IsPinnedBoundary = true;
    }

    private void RefreshTracklistQuery()
    {
        if (_syncingWorkspace)
            return;
        if (_trackGesture?.List == TracklistItems)
            CancelTrackGesture();
        _syncingWorkspace = true;
        try
        {
            TracksView.Refresh();
            ApplyListSelection(TracklistItems, _activeTab?.Selection ?? []);
        }
        finally
        {
            _syncingWorkspace = false;
        }
        RefreshTracklistRows();
        UpdateCanvasFilter();
        UpdateTabPositions();
        UpdatePlaylistActions();
        CenterFollowedTrack();
    }

    private void UpdateTabPositions()
    {
        int currentNumber = -1;
        foreach (var tab in _tabs)
        {
            int position = 0;
            int playlistPosition = 0;
            if (_currentTrack is { Path: { } path } current)
            {
                position = TracklistPosition(tab, current, tab.Search);
                if (ReferenceEquals(tab, _activeTab))
                    currentNumber = (position > 0 ? position : TracklistPosition(tab, current, string.Empty)) - 1;

                if (_playlists.FirstOrDefault(playlist => playlist.Id == tab.PlaylistId) is { } playlist)
                {
                    Guid? entryId = ReferenceEquals(playlist, _playingPlaylist) ? _aud.CurrentEntryId : null;
                    playlistPosition = playlist.Entries.Where(entry => _libraryByPath.ContainsKey(entry.Path)).ToList()
                        .FindIndex(entry => entryId is { } id ? entry.Id == id : TrackPaths.Equals(entry.Path, path)) + 1;
                }
            }
            tab.UpdatePosition(position, playlistPosition);
        }
        CurrentTrackNumberLabel.Text = TrackPosition.FormatListNumber(currentNumber);
    }

    private int TracklistPosition(TracklistTab tab, TrackPosition current, string search)
    {
        var pins = tab.Pins;
        if (pins.Contains(current.Path!))
            return TracksList.Count(track => track.LibraryOrder <= current.LibraryOrder && pins.Contains(track.Path!));
        var query = TrackSearch.Parse(search);
        if (!MatchesTracklistQuery(tab, current, query))
            return 0;
        return TracksList.Count(track => pins.Contains(track.Path!) ||
            (track.LibraryOrder <= current.LibraryOrder && MatchesTracklistQuery(tab, track, query)));
    }

    private void RefreshPlaylist()
    {
        var existing = _playlistTracks.ToDictionary(row => row.Entry.Id);
        var rows = (_activePlaylist?.Entries ?? []).Where(entry => _libraryByPath.ContainsKey(entry.Path)).Select(entry =>
        {
            var track = _libraryByPath[entry.Path];
            return existing.TryGetValue(entry.Id, out var row) && ReferenceEquals(row.Track, track) && row.Entry == entry
                ? row : new PlaylistTrackRow(entry, track);
        }).ToArray();
        for (int index = 0; index < rows.Length; index++)
            rows[index].ListNumber = TrackPosition.FormatListNumber(index);
        if (!_playlistTracks.SequenceEqual(rows, ReferenceEqualityComparer.Instance))
        {
            bool wasUpdating = _updatingListSelection;
            _updatingListSelection = true;
            try
            {
                _playlistTracks.Clear();
                foreach (var row in rows)
                    _playlistTracks.Add(row);
            }
            finally
            {
                _updatingListSelection = wasUpdating;
            }
        }
        ApplyListSelection(PlaylistItems, _activePlaylist?.Selection ?? []);
        UpdatePlaylistRowPlayback();
        PlaylistStatus.Text = _playlistTrainingStatus ?? (rows.Length == 1 ? "1 track" : $"{rows.Length} tracks");
    }

    private void UpdatePlaybackList()
    {
        if (_playingPlaylist is { } playlist)
        {
            var entries = playlist.Entries.Where(entry => _libraryByPath.ContainsKey(entry.Path))
                .Select(entry => new AudioDispatcher.QueueEntry(entry.Path, entry.Id)).ToArray();
            if (entries.Length > 0)
            {
                _aud.SetPlaylist(entries);
                return;
            }
            _playingPlaylist = null;
        }
        _aud.SetPlaylist(TracksList.Select(track => track.Path).OfType<string>());
        UpdatePlaylistRowPlayback();
    }

    private void UpdatePlaylistRowPlayback()
    {
        Guid? entry = ReferenceEquals(_activePlaylist, _playingPlaylist) ? _aud.CurrentEntryId : null;
        foreach (var row in _playlistTracks)
            row.IsPlaying = row.Entry.Id == entry;
    }

    private void UpdatePlaylistActions()
    {
        AddToPlaylist.IsEnabled = TracklistItems.SelectedItems.Count > 0;
        RemoveFromPlaylist.IsEnabled = PlaylistItems.SelectedItems.Count > 0;
        ClearPlaylist.IsEnabled = _activePlaylist?.Entries.Count > 0;
        EditTrackButton.IsEnabled = TrackForEditing() is not null;
        TrainPlaylist.IsEnabled = _playlistTracks.Count >= 2 && NowLoadingGrid.Visibility != Visibility.Visible;
    }

    private void TrackMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu { PlacementTarget: ListBox list } menu || _activeTab is not { } tab)
            return;
        var rows = MenuTracks(list);
        var paths = rows.Select(row => row.Track.Path!).Distinct(TrackPaths).ToArray();
        foreach (MenuItem item in menu.Items.OfType<MenuItem>())
            item.IsEnabled = item.Tag switch
            {
                "Play" => rows.Length > 0,
                "Rate" => rows.Length == 1 && SimilarityFeedback.ValidVector(rows[0].Track.Vector32) && TracksList.Count > 1,
                "Edit" => rows.Length == 1,
                "Add" => _activePlaylist is not null && rows.Length > 0,
                "Up" => CanMovePlaylistTracks(rows, -1),
                "Down" => CanMovePlaylistTracks(rows, 1),
                "Pin" => paths.Any(path => !tab.Pins.Contains(path)),
                "Unpin" => paths.Any(tab.Pins.Contains),
                "Link" => paths.Length > 1,
                "Unlink" => paths.Any(_similarity.IsLocallyLinked),
                _ => rows.Length > 0
            };
    }

    private void TrackMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Parent: ContextMenu { PlacementTarget: ListBox list }, Tag: string action } ||
            _activeTab is not { } tab)
            return;

        var rows = MenuTracks(list);
        if (rows.Length == 0)
            return;
        var paths = rows.Select(row => row.Track.Path!).ToArray();
        switch (action)
        {
            case "Play": PlayFromList(list, rows[0]); break;
            case "Rate": ShowTrackRating(rows[0].Track); break;
            case "Edit": ShowTrackEditor(rows[0].Track); break;
            case "Add": InsertPlaylistTracks(paths); break;
            case "Remove": RemovePlaylistTracks(rows); break;
            case "Up": MovePlaylistTracks(rows, -1); break;
            case "Down": MovePlaylistTracks(rows, 1); break;
            case "Link":
            case "Unlink":
                if (UpdateFeedback(() => _similarity.SetLinks(paths, action == "Link")))
                    foreach (var track in TracksList)
                        track.IsLinked = _similarity.IsLinked(track.Path!);
                break;
            case "Pin":
            case "Unpin":
                CaptureTracklistPosition();
                if (action == "Pin")
                    tab.Pins.UnionWith(paths);
                else
                    tab.Pins.ExceptWith(paths);
                _syncingWorkspace = true;
                try { RefreshPins(); }
                finally { _syncingWorkspace = false; }
                RestoreTracklistPosition();
                UpdateTabPositions();
                CenterFollowedTrack();
                SaveTracklists();
                break;
        }
    }

    private void AddToPlaylist_Click(object sender, RoutedEventArgs e) =>
        InsertPlaylistTracks(SelectedRows(TracklistItems).Select(row => row.Track.Path!));

    private void RemoveFromPlaylist_Click(object sender, RoutedEventArgs e) => RemovePlaylistTracks(SelectedRows(PlaylistItems));

    private void ClearPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (_activePlaylist is not { Entries.Count: > 0 } playlist)
            return;
        playlist.Entries.Clear();
        playlist.Selection = [];
        playlist.SelectionAnchor = null;
        PlaylistEdited();
    }

    private void AddPlaylist_Click(object sender, RoutedEventArgs e)
    {
        int number = 1;
        while (_playlists.Any(playlist => string.Equals(playlist.Name, $"Playlist {number}", StringComparison.OrdinalIgnoreCase)))
            number++;
        if (PromptForName("New playlist", $"Playlist {number}", "Create") is not { } name)
            return;
        var playlist = new TrackPlaylist { Name = name };
        _playlists.Add(playlist);
        ActivatePlaylist(playlist);
        SaveTracklists();
    }

    private void RenamePlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (_activePlaylist is not { } playlist || PromptForName("Rename playlist", playlist.Name, "Rename") is not { } name)
            return;
        playlist.Name = name;
        SaveTracklists();
    }

    private void PlaylistPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PlaylistPicker.SelectedItem is TrackPlaylist playlist && !ReferenceEquals(playlist, _activePlaylist))
        {
            ActivatePlaylist(playlist);
            if (!_syncingWorkspace)
                SaveTracklists();
        }
    }

    private void ActivatePlaylist(TrackPlaylist playlist)
    {
        if (!ReferenceEquals(playlist, _activePlaylist))
        {
            _playlistTrainingStatus = null;
            if (_trackGesture?.List == PlaylistItems)
                CancelTrackGesture();
        }
        _activePlaylist = playlist;
        if (_activeTab is not null)
            _activeTab.PlaylistId = playlist.Id;
        PlaylistPicker.SelectedItem = playlist;
        RefreshPlaylist();
        UpdatePlaylistActions();
        UpdateTabPositions();
    }

    private bool CanMovePlaylistTracks(IEnumerable<ITrackListRow> rows, int direction)
    {
        if (_activePlaylist is not { } playlist)
            return false;
        var selected = rows.OfType<PlaylistTrackRow>().Select(row => row.Entry.Id).ToHashSet();
        return Enumerable.Range(0, playlist.Entries.Count).Any(index => CanMove(index));

        bool CanMove(int index) => index + direction >= 0 && index + direction < playlist.Entries.Count &&
            selected.Contains(playlist.Entries[index].Id) && !selected.Contains(playlist.Entries[index + direction].Id);
    }

    private void MovePlaylistTracks(IEnumerable<ITrackListRow> rows, int direction)
    {
        if (_activePlaylist is not { } playlist)
            return;
        var selected = rows.OfType<PlaylistTrackRow>().Select(row => row.Entry.Id).ToHashSet();
        var tracks = playlist.Entries;
        int start = direction < 0 ? 1 : tracks.Count - 2;
        int end = direction < 0 ? tracks.Count : -1;
        for (int index = start; index >= 0 && index < tracks.Count && index != end; index -= direction)
        {
            int neighbor = index + direction;
            if (selected.Contains(tracks[index].Id) && !selected.Contains(tracks[neighbor].Id))
                (tracks[neighbor], tracks[index]) = (tracks[index], tracks[neighbor]);
        }
        PlaylistEdited();
    }

    private void InsertPlaylistTracks(IEnumerable<string> paths, Guid? target = null, bool after = false) =>
        PlacePlaylistEntries(paths.Select(NewPlaylistEntry).ToArray(), target, after, move: false);

    private void PlacePlaylistEntries(TrackPlaylistEntry[] entries, Guid? target, bool after, bool move)
    {
        if (_activePlaylist is not { } playlist || entries.Length == 0 ||
            (target is { } id && entries.Any(entry => entry.Id == id)))
            return;
        if (move)
        {
            var moving = entries.Select(entry => entry.Id).ToHashSet();
            playlist.Entries.RemoveAll(entry => moving.Contains(entry.Id));
        }
        int index = target is null ? -1 : playlist.Entries.FindIndex(entry => entry.Id == target);
        playlist.Entries.InsertRange(index < 0 ? playlist.Entries.Count : index + (after ? 1 : 0), entries);
        PlaylistEdited();
        if (_playlistTracks.FirstOrDefault(row => row.Entry.Id == entries[0].Id) is { } first)
            PlaylistItems.ScrollIntoView(first);
    }

    private void RemovePlaylistTracks(IEnumerable<ITrackListRow> rows)
    {
        var entries = rows.OfType<PlaylistTrackRow>().Select(row => row.SelectionKey).ToHashSet(TrackPaths);
        if (_activePlaylist is { } playlist && playlist.Entries.RemoveAll(entry => entries.Contains(entry.Key)) > 0)
        {
            playlist.Selection = playlist.Selection.Where(key => !entries.Contains(key)).ToArray();
            if (playlist.SelectionAnchor is { } anchor && entries.Contains(anchor))
                playlist.SelectionAnchor = playlist.Selection.LastOrDefault();
            PlaylistEdited();
        }
    }

    private void PlaylistEdited()
    {
        _playlistTrainingStatus = null;
        RefreshPlaylist();
        if (ReferenceEquals(_playingPlaylist, _activePlaylist))
            UpdatePlaybackList();
        UpdatePlaylistActions();
        UpdateTabPositions();
        SaveTracklists();
    }

    private void TrainPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (_playlistTracks.Count < 2 || NowLoadingGrid.Visibility == Visibility.Visible)
            return;
        bool? changed = null;
        UpdateFeedback(() => (changed = _similarity.TrainFromPlaylist(_playlistTracks.Select(row => row.Track))).Value);
        if (changed.HasValue)
            PlaylistStatus.Text = _playlistTrainingStatus = changed.Value ? "Similarity model updated." : "No new training pairs.";
    }
}
