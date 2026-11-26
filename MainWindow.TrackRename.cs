using Agnia.Core;
using Agnia.Entities;
using System.IO;

namespace Agnia;

public partial class MainWindow
{
    private void RenameLibraryTrack(TrackPosition track, string destination)
    {
        if (track.Path is not { } source || !_libraryByPath.TryGetValue(source, out var registered) ||
            !ReferenceEquals(track, registered))
            throw new IOException("This track is no longer in the library.");
        if (_updatingTracksThread is not null)
            throw new InvalidOperationException("Wait for the library to finish loading before renaming a track.");
        if (!TrackPaths.Equals(source, destination) &&
            (File.Exists(destination) || Directory.Exists(destination) || _libraryByPath.ContainsKey(destination)))
            throw new IOException("A track or file already uses this name.");

        CancelTrackGesture();
        CancelPendingPlay();
        var playback = _aud.ReleaseForRename(source);
        Action? restoreReferences = null;
        bool moved = false;
        bool wroteTracklists = false;
        bool wroteLibrary = false;
        try
        {
            TrackFileName.Move(source, destination);
            moved = true;
            ++_similarityRevision;
            restoreReferences = RenameWorkspaceReferences(source, destination);
            SetLibraryTrackPath(track, destination);
            SaveTracklists(throwOnFailure: true);
            wroteTracklists = true;
            SaveLibraryCache();
            wroteLibrary = true;
            _similarity.RenameTrack(source, destination);
        }
        catch (Exception renameError)
        {
            if (moved)
            {
                try
                {
                    TrackFileName.Move(destination, source);
                    SetLibraryTrackPath(track, source);
                    restoreReferences?.Invoke();
                    if (wroteTracklists)
                        SaveTracklists(throwOnFailure: true);
                    if (wroteLibrary)
                        SaveLibraryCache();
                }
                catch (Exception restoreError)
                {
                    throw new IOException($"Could not fully restore the rename. {restoreError.Message}",
                        new AggregateException(renameError, restoreError));
                }
            }
            throw;
        }
        finally
        {
            RefreshPlaylist();
            UpdatePlaybackList();
            if (playback is not null)
            {
                _aud.RestoreAfterRename(track.Path!, playback);
                if (_aud.NowPlaying is { } path)
                {
                    SyncCurrentTrackUi(path);
                    Slider_SetValue(_aud.Progress);
                }
                else
                    ResetPlayerUi();
            }
            RefreshTracklistQuery();
        }

        if (TrackPaths.Equals(_lastTrackPath, source))
            _lastTrackPath = destination;
        if (_askedTracks.Remove(source))
            _askedTracks.Add(destination);
        TrackCache.Default.RenameTrack(source, track);
        TrackCache.Default.Save();
        RefreshPersonalizedMap();
    }

    private void SetLibraryTrackPath(TrackPosition track, string path)
    {
        if (track.Path is { } previous)
            _libraryByPath.Remove(previous);
        track.Path = path;
        track.Name = Clasterizer.FormatTrackName(path, false);
        track.Tooltip = path;
        if (ReferenceEquals(_profileTrack, track))
            TrackProfileTitle.Text = track.Name;
        _libraryByPath[path] = track;
    }

    private Action RenameWorkspaceReferences(string source, string destination)
    {
        string Replace(string path) => TrackPaths.Equals(path, source) ? destination : path;
        string? ReplaceOptional(string? path) => path is null ? null : Replace(path);

        var tabs = _tabs.Select(tab => (Tab: tab, tab.Pins, tab.Selection, tab.SelectionAnchor, tab.SearchFocus, tab.RevealedTrack)).ToArray();
        var playlists = _playlists.Select(playlist => (Playlist: playlist, playlist.Entries)).ToArray();
        foreach (var state in tabs)
        {
            state.Tab.Pins = state.Pins.Select(Replace).ToHashSet(TrackPaths);
            state.Tab.Selection = state.Selection.Select(Replace).Distinct(TrackPaths).ToArray();
            state.Tab.SelectionAnchor = ReplaceOptional(state.SelectionAnchor);
            state.Tab.SearchFocus = ReplaceOptional(state.SearchFocus);
            state.Tab.RevealedTrack = ReplaceOptional(state.RevealedTrack);
        }
        foreach (var state in playlists)
            if (state.Entries.Any(entry => TrackPaths.Equals(entry.Path, source)))
                state.Playlist.Entries = state.Entries.Select(entry => TrackPaths.Equals(entry.Path, source)
                    ? entry with { Path = destination } : entry).ToList();

        return () =>
        {
            foreach (var state in tabs)
            {
                state.Tab.Pins = state.Pins;
                state.Tab.Selection = state.Selection;
                state.Tab.SelectionAnchor = state.SelectionAnchor;
                state.Tab.SearchFocus = state.SearchFocus;
                state.Tab.RevealedTrack = state.RevealedTrack;
            }
            foreach (var state in playlists)
                state.Playlist.Entries = state.Entries;
        };
    }
}
