using Agnia.Entities;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Agnia;

public partial class MainWindow
{
    private sealed class TrackGesture(ListBox list, ITrackListRow track, Point start, bool doubleClick, ModifierKeys keys)
    {
        internal ListBox List { get; } = list;
        internal ITrackListRow Track { get; } = track;
        internal Point Start { get; } = start;
        internal bool DoubleClick { get; } = doubleClick;
        internal ModifierKeys Keys { get; } = keys;
        internal bool Moved { get; set; }
        internal ITrackListRow[]? Range { get; set; }
        internal ITrackListRow? RangeEnd { get; set; }
        internal ITrackListRow[]? Transfer { get; set; }
    }

    private TrackGesture? _trackGesture;
    private DispatcherTimer? _singleClickTimer;
    private (ListBox List, ITrackListRow Track, TrackPlaylist? Playlist)? _pendingPlay;
    private bool _updatingListSelection;
    private ListBox? _contextList;
    private ITrackListRow? _contextTrack;

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    private static ITrackListRow[] SelectedRows(ListBox list)
    {
        if (list.SelectedItems.Count <= 1)
            return list.SelectedItem is ITrackListRow selected ? [selected] : [];
        var selection = list.SelectedItems.Cast<ITrackListRow>().ToHashSet(ReferenceEqualityComparer.Instance);
        return list.Items.Cast<ITrackListRow>().Where(selection.Contains).ToArray();
    }

    private static ListBoxItem? ContainerAt(ListBox list, object? source) =>
        source is DependencyObject element ? ItemsControl.ContainerFromElement(list, element) as ListBoxItem : null;

    private static ITrackListRow? TrackAt(ListBox list, object? source) => ContainerAt(list, source)?.Content as ITrackListRow;

    private static bool IsInside(FrameworkElement element, Point point) =>
        element.IsVisible && new Rect(element.RenderSize).Contains(point);

    private string[] SelectionFor(ListBox list) =>
        list == TracklistItems ? _activeTab?.Selection ?? [] : _activePlaylist?.Selection ?? [];

    private string? SelectionAnchorFor(ListBox list) =>
        list == TracklistItems ? _activeTab?.SelectionAnchor : _activePlaylist?.SelectionAnchor;

    private void SetListSelection(ListBox list, IEnumerable<string> paths, string? anchor)
    {
        var selection = paths.Distinct(TrackPaths).ToArray();
        if (list == TracklistItems && _activeTab is { } tab)
            (tab.Selection, tab.SelectionAnchor) = (selection, anchor);
        else if (list == PlaylistItems && _activePlaylist is { } playlist)
            (playlist.Selection, playlist.SelectionAnchor) = (selection, anchor);

        ApplyListSelection(list, selection);
        UpdatePlaylistActions();
    }

    private void ApplyListSelection(ListBox list, IEnumerable<string> paths)
    {
        var target = paths.ToHashSet(TrackPaths);
        bool wasUpdating = _updatingListSelection;
        _updatingListSelection = true;
        try
        {
            for (int i = list.SelectedItems.Count - 1; i >= 0; i--)
                if (list.SelectedItems[i] is ITrackListRow row &&
                    (!target.Contains(row.SelectionKey) || !list.Items.Contains(row)))
                    list.SelectedItems.RemoveAt(i);
            if (list == TracklistItems)
            {
                foreach (string key in target)
                    if (_libraryByPath.TryGetValue(key, out var track) && list.Items.Contains(track) &&
                        !list.SelectedItems.Contains(track))
                        list.SelectedItems.Add(track);
            }
            else if (target.Count > 0)
            {
                foreach (var row in _playlistTracks)
                    if (target.Contains(row.SelectionKey) && !list.SelectedItems.Contains(row))
                        list.SelectedItems.Add(row);
            }
        }
        finally
        {
            _updatingListSelection = wasUpdating;
        }
    }

    private void TrackList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingListSelection || _syncingWorkspace || e.OriginalSource is not ListBox list)
            return;

        var visible = list.Items.Cast<ITrackListRow>().Select(row => row.SelectionKey).ToHashSet(TrackPaths);
        var selection = SelectionFor(list).Where(key => !visible.Contains(key))
            .Concat(SelectedRows(list).Select(row => row.SelectionKey)).ToArray();
        var added = e.AddedItems.OfType<ITrackListRow>().LastOrDefault();
        string? anchor = added?.SelectionKey ?? SelectionAnchorFor(list);
        if (added is not null)
            RememberSearchTrack(list, added);
        SetListSelection(list, selection, anchor is not null && selection.Contains(anchor, TrackPaths) ? anchor : selection.LastOrDefault());
    }

    private void SelectTrackGesture(ListBox list, ITrackListRow track, ModifierKeys keys)
    {
        string key = track.SelectionKey;
        var previous = SelectionFor(list);
        if (keys.HasFlag(ModifierKeys.Shift) && previous.Length > 0)
        {
            string? anchor = SelectionAnchorFor(list);
            var startingTrack = list.Items.Cast<ITrackListRow>().FirstOrDefault(row => TrackPaths.Equals(row.SelectionKey, anchor)) ??
                SelectedRows(list).LastOrDefault() ?? track;
            SetListSelection(list, previous.Concat(TrackRange(list, startingTrack, track).Select(item => item.SelectionKey)), key);
        }
        else if (keys.HasFlag(ModifierKeys.Control))
        {
            if (!previous.Contains(key, TrackPaths))
                SetListSelection(list, previous.Append(key), key);
        }
        else
            SetListSelection(list, [key], key);
    }

    private static ITrackListRow[] TrackRange(ListBox list, ITrackListRow from, ITrackListRow to)
    {
        int first = list.Items.IndexOf(from);
        int last = list.Items.IndexOf(to);
        if (first < 0 || last < 0)
            return [to];
        int start = Math.Min(first, last);
        int count = Math.Abs(first - last) + 1;
        return Enumerable.Range(start, count).Select(index => (ITrackListRow)list.Items[index]).ToArray();
    }

    private void TrackList_LeftDown(object sender, MouseButtonEventArgs e)
    {
        var list = (ListBox)sender;
        if (TrackAt(list, e.OriginalSource) is not { } track)
            return;
        e.Handled = true;
        list.Focus();
        // Capturing a ListBox starts its native selection autoscroll.
        if (MainLayout.CaptureMouse())
            BeginTrackGesture(list, track, e.GetPosition(list), e.ClickCount, Keyboard.Modifiers);
    }

    private void BeginTrackGesture(ListBox list, ITrackListRow track, Point point, int clicks, ModifierKeys keys)
    {
        bool doubleClick = keys == ModifierKeys.None && clicks >= 2 && _pendingPlay is { } pending &&
            pending.List == list && ReferenceEquals(pending.Track, track);
        if (doubleClick)
            CancelPendingPlay();
        _trackGesture = new TrackGesture(list, track, point, doubleClick, keys);
    }

    private void TrackGesture_Move(object sender, MouseEventArgs e)
    {
        if (_trackGesture is not { } gesture || e.LeftButton != MouseButtonState.Pressed)
            return;
        UpdateTrackGesture(gesture, e.GetPosition(gesture.List));
        e.Handled = true;
    }

    private void UpdateTrackGesture(TrackGesture gesture, Point point)
    {
        var list = gesture.List;
        var offset = point - gesture.Start;
        bool inside = IsInside(list, point);
        if (!gesture.Moved && inside && Math.Abs(offset.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(offset.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        gesture.Moved = true;
        if (gesture.Transfer is null && !inside)
        {
            var selected = SelectedRows(list);
            gesture.Transfer = gesture.Range ??
                (selected.Contains(gesture.Track, ReferenceEqualityComparer.Instance) ? selected : [gesture.Track]);
            ShowTransfer(list, gesture.Transfer);
            if (gesture.Range is not null)
                ApplyListSelection(list, SelectionFor(list));
        }

        if (gesture.Transfer is not null)
        {
            var cursor = list.TranslatePoint(point, MainLayout);
            Canvas.SetLeft(TransferGhost, cursor.X + 10 + TransferGhost.Width > MainLayout.ActualWidth
                ? cursor.X - TransferGhost.Width - 10 : cursor.X + 10);
            Canvas.SetTop(TransferGhost, Math.Min(cursor.Y + 12, MainLayout.ActualHeight - TransferGhost.ActualHeight));
            PlaylistPane.BorderBrush = IsInside(PlaylistPane, list.TranslatePoint(point, PlaylistPane))
                ? (System.Windows.Media.Brush)FindResource("PlayerAccent")
                : (System.Windows.Media.Brush)FindResource("PlayerPaneBorder");
        }
        else if ((gesture.Range is not null ||
            (Math.Abs(offset.Y) >= SystemParameters.MinimumVerticalDragDistance && Math.Abs(offset.Y) >= Math.Abs(offset.X))) &&
            TrackAt(list, list.InputHitTest(point)) is { } last)
        {
            var range = TrackRange(list, gesture.Track, last);
            gesture.RangeEnd = last;
            if (gesture.Range is null || !gesture.Range.SequenceEqual(range, ReferenceEqualityComparer.Instance))
            {
                gesture.Range = range;
                ApplyListSelection(list, range.Select(row => row.SelectionKey));
            }
        }
    }

    private void TrackGesture_LeftUp(object sender, MouseButtonEventArgs e)
    {
        if (_trackGesture is not { } gesture)
            return;
        var point = e.GetPosition(gesture.List);
        UpdateTrackGesture(gesture, point);
        _trackGesture = null;
        HideTransfer();
        MainLayout.ReleaseMouseCapture();
        e.Handled = true;
        CompleteTrackGesture(gesture, point);
    }

    private void CompleteTrackGesture(TrackGesture gesture, Point point)
    {
        var list = gesture.List;
        if (gesture.Transfer is { } transfer)
        {
            var drop = list.TranslatePoint(point, PlaylistPane);
            if (IsInside(PlaylistPane, drop))
            {
                var item = ContainerAt(PlaylistItems, PlaylistItems.InputHitTest(list.TranslatePoint(point, PlaylistItems)));
                var target = (item?.Content as PlaylistTrackRow)?.Entry.Id;
                bool after = item is not null && list.TranslatePoint(point, item).Y >= item.ActualHeight / 2;
                if (list == PlaylistItems)
                    PlacePlaylistEntries(transfer.Cast<PlaylistTrackRow>().Select(row => row.Entry).ToArray(), target, after, move: true);
                else
                    InsertPlaylistTracks(transfer.Select(row => row.Track.Path!), target, after);
            }
        }
        else if (gesture.Range is { } range)
        {
            if (gesture.RangeEnd is { } end)
                RememberSearchTrack(list, end);
            SetListSelection(list, range.Select(row => row.SelectionKey), gesture.RangeEnd?.SelectionKey);
        }
        else if (!gesture.Moved && IsInside(list, point))
        {
            RememberSearchTrack(list, gesture.Track);
            if (gesture.Keys.HasFlag(ModifierKeys.Control) || gesture.Keys.HasFlag(ModifierKeys.Shift))
                SelectTrackGesture(list, gesture.Track, gesture.Keys);
            else if (gesture.DoubleClick)
                SelectTrackGesture(list, gesture.Track, ModifierKeys.None);
            else
                QueueSingleClick(list, gesture.Track);
        }
    }

    private void QueueSingleClick(ListBox list, ITrackListRow track)
    {
        PlayPendingTrack();
        if (_singleClickTimer is null)
        {
            _singleClickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(GetDoubleClickTime()) };
            _singleClickTimer.Tick += (_, _) => PlayPendingTrack();
        }
        _pendingPlay = (list, track, list == PlaylistItems ? _activePlaylist : null);
        _singleClickTimer.Start();
    }

    private void PlayPendingTrack()
    {
        var pending = _pendingPlay;
        CancelPendingPlay();
        if (pending is { } requested)
        {
            if (!SelectionFor(requested.List).Contains(requested.Track.SelectionKey, TrackPaths))
                ClearListSelections();
            PlayTrack(requested.Track.Track, requested.Playlist, (requested.Track as PlaylistTrackRow)?.Entry.Id, toggleCurrent: true);
        }
    }

    private void CancelPendingPlay()
    {
        _singleClickTimer?.Stop();
        _pendingPlay = null;
    }

    private void TrackGesture_LostCapture(object sender, MouseEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, MainLayout))
            CancelTrackGesture();
    }

    private void CancelTrackGesture()
    {
        if (_trackGesture is not { } gesture)
            return;
        _trackGesture = null;
        HideTransfer();
        if (MainLayout.IsMouseCaptured)
            MainLayout.ReleaseMouseCapture();
        ApplyListSelection(gesture.List, SelectionFor(gesture.List));
        UpdatePlaylistActions();
    }

    private void ShowTransfer(ListBox list, ITrackListRow[] tracks)
    {
        TransferGhost.Width = Math.Clamp(list.ActualWidth, 150, 270);
        TransferContent.ContentTemplate = tracks.Length == 1 ? (DataTemplate)FindResource("TrackListElementTemplate") : null;
        TransferContent.Content = tracks.Length == 1 ? tracks[0] : new TextBlock
        {
            Text = $"{tracks.Length} tracks",
            Margin = new Thickness(8, 6, 8, 6),
            Foreground = (System.Windows.Media.Brush)FindResource("PlayerControlText")
        };
        TransferGhost.Visibility = Visibility.Visible;
    }

    private void HideTransfer()
    {
        TransferGhost.Visibility = Visibility.Collapsed;
        TransferContent.Content = null;
        PlaylistPane.BorderBrush = (System.Windows.Media.Brush)FindResource("PlayerPaneBorder");
    }

    private void TrackList_KeyDown(object sender, KeyEventArgs e)
    {
        var list = (ListBox)sender;
        if (e.Key == Key.Enter && list.SelectedItem is ITrackListRow track)
            PlayFromList(list, track);
        else if (e.Key == Key.Delete && list == PlaylistItems)
            RemovePlaylistTracks(SelectedRows(list));
        else if (e.Key == Key.Escape)
        {
            if (_trackGesture?.List == list)
                CancelTrackGesture();
            else
                SetListSelection(list, [], null);
        }
        else
            return;
        e.Handled = true;
    }

    private void PlayFromList(ListBox list, ITrackListRow row)
    {
        CancelPendingPlay();
        RememberSearchTrack(list, row);
        PlayTrack(row.Track, list == PlaylistItems ? _activePlaylist : null, (row as PlaylistTrackRow)?.Entry.Id, toggleCurrent: true);
    }

    private void TrackList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var list = (ListBox)sender;
        _contextList = list;
        _contextTrack = e.CursorLeft >= 0 ? TrackAt(list, list.InputHitTest(Mouse.GetPosition(list))) : null;
    }

    private void TrackList_RightDown(object sender, MouseButtonEventArgs e)
    {
        if (TrackAt((ListBox)sender, e.OriginalSource) is not null)
            e.Handled = true;
    }

    private ITrackListRow[] MenuTracks(ListBox list)
    {
        var selected = SelectedRows(list);
        return _contextList == list && _contextTrack is { } target &&
            !selected.Contains(target, ReferenceEqualityComparer.Instance) ? [target] : selected;
    }

    private void RememberSearchTrack(ListBox list, ITrackListRow row)
    {
        if (list == TracklistItems && _activeTab is { } tab && !string.IsNullOrWhiteSpace(SearchQuery))
            tab.SearchFocus = row.Track.Path;
    }

    private void ClearListSelections()
    {
        if (SelectionFor(TracklistItems).Length > 0)
            SetListSelection(TracklistItems, [], null);
        if (SelectionFor(PlaylistItems).Length > 0)
            SetListSelection(PlaylistItems, [], null);
    }

    private void MainWindow_LeftDown(object sender, MouseButtonEventArgs e)
    {
        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0 ||
            TrackAt(TracklistItems, e.OriginalSource) is not null || TrackAt(PlaylistItems, e.OriginalSource) is not null)
            return;
        for (var element = e.OriginalSource as DependencyObject; element is not null; element = element switch
            {
                Visual visual => VisualTreeHelper.GetParent(visual),
                FrameworkContentElement content => content.Parent,
                _ => null
            })
        {
            if (element == AddToPlaylist || element == RemoveFromPlaylist || element == EditTrackButton || element == TracklistTabs ||
                element is TextBox or ComboBox or System.Windows.Controls.Primitives.ScrollBar)
                return;
        }
        ClearListSelections();
    }
}
