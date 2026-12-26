using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;

namespace GlassPlayer;

/// <summary>Playlists, search results, the queue view and followed artists.</summary>
public partial class MainWindow
{
    // Click = the user picked a service: if there's a search, run it on that service.
    void Provider_Click(object s, RoutedEventArgs e)
    {
        if (showingQueue || currentPlaylist != null) return;
        SearchBox.PlaceholderText = ProviderSearchHint;
        if ((SearchBox.Text ?? "").Trim().Length > 0) _ = SearchAsync();
    }

    string ProviderSearchHint => $"Search {provider?.Name ?? "songs"}";

    // Keep the selector showing the service of the song that's actually playing.
    void SyncProviderToTrack(Track t)
    {
        RadioButton? btn = t.Source switch { "Spotify" => SpotifyBtn, "SoundCloud" => SoundCloudBtn, _ => null };
        if (btn != null && btn.IsChecked != true) btn.IsChecked = true;
    }

    void Search_KeyDown(object s, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (showingQueue) { e.Handled = true; return; }
        if (currentPlaylist != null)
        {
            FilterCurrentPlaylist();
            e.Handled = true;
            return;
        }
        _ = SearchAsync();
    }

    void SearchBox_TextChanged(object s, TextChangedEventArgs e)
    {
        // Playlist search is always local and never calls a provider/API.
        if (currentPlaylist != null && !showingQueue) FilterCurrentPlaylist();
    }

    void FilterCurrentPlaylist()
    {
        if (currentPlaylist == null) return;
        string query = (SearchBox.Text ?? "").Trim();
        IEnumerable<Track> tracks = currentPlaylist.Tracks;
        if (query.Length > 0)
            tracks = tracks.Where(t =>
                (t.Title?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (t.Artist?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false));
        var rows = tracks.Select(ToRow).ToList();
        List.ItemsSource = rows;
        Status.Text = query.Length == 0
            ? $"{currentPlaylist.Name} • {rows.Count:N0} songs"
            : $"{rows.Count:N0} matching song{(rows.Count == 1 ? "" : "s")} • {currentPlaylist.Name}";
    }

    async Task SearchAsync()
    {
        if (provider == null || string.IsNullOrWhiteSpace(SearchBox.Text)) return;
        Status.Text = provider is Spotify { SignedIn: false } ? "Approve Glass in your browser to connect Spotify…" : "Searching…";
        try
        {
            var results = await provider.SearchAsync((SearchBox.Text ?? "").Trim());
            showingPlaylists = false;
            currentPlaylist = null;
            BackBtn.IsVisible = true;
            List.ItemsSource = results.Select(ToRow).ToList();
            ListToTop();
            AnimateListIn();
            UpdateProviderSelector();
            Status.Text = results.Count == 0 ? "No results. Try different words." : $"{provider.Name} results";
            }
        catch (Exception ex) { Status.Text = "Search failed: " + ex.Message; }
    }

    void List_SelectionChanged(object s, SelectionChangedEventArgs e)
    {
        if (navigatingTracks) return;
        if (List.SelectedItem is not LibraryRow row) return;
        if (showingQueue && row.Track != null)
        {
            var track = row.Track;
            queuedTracks.Remove(track);
                RefreshQueueView();
            _ = PlayAsync(track);
            return;
        }
        if (row.IsArtistsEntry) { ShowArtists(); return; }
        if (row.ArtistId != null) { _ = OpenArtistAsync(row); return; }
        if (row.Playlist != null)
        {
            OpenPlaylist(row.Playlist);
            return;
        }
        if (row.Track != null) _ = PlayAsync(row.Track);
    }

    void QueueTrack(Track track, bool playNext = false)
    {
        if (playNext) queuedTracks.Insert(0, track);
        else queuedTracks.Add(track);
        UpdateQueueButton();
        if (showingQueue) RefreshQueueView();
        Status.Text = $"Added to queue • {queuedTracks.Count} song{(queuedTracks.Count == 1 ? "" : "s")} up next";
        ShowQueueToast(playNext ? "Added to play next" : "Added to queue");
        PrepareUpcoming(); // the queued song starts instantly when its turn comes
    }

    void UpdateQueueButton()
    {
        // Count shows as a small badge, only when something is queued.
        QueueCount.Text = queuedTracks.Count.ToString("N0");
        QueueBadge.IsVisible = queuedTracks.Count > 0;
    }

    void ClearQueue_Click(object sender, RoutedEventArgs e)
    {
        if (queuedTracks.Count == 0) return;
        queuedTracks.Clear();
        RefreshQueueView();
        Status.Text = "Queue cleared.";
    }

    void Queue_Click(object sender, RoutedEventArgs e)
    {
        if (showingQueue)
        {
            CloseQueueView();
            return;
        }
        queueReturnShowingPlaylists = showingPlaylists;
        queueReturnPlaylist = currentPlaylist;
        showingQueue = true;
        SearchBox.Text = "";
        SearchBox.PlaceholderText = "Search disabled in queue";
        ClearQueueBtn.IsVisible = true;
        BackLabel.Text = "Back";
        BackBtn.IsVisible = true;
        SearchPill.IsVisible = false;
        ToggleSearch(false);
        RefreshQueueView();
        AnimateListIn();
    }

    void RefreshQueueView()
    {
        if (!showingQueue) return;
        List.ItemsSource = queuedTracks.Select(t => new LibraryRow
        {
            Title = t.Title, Artist = t.Artist, Art = t.Art, DurationText = t.DurationText,
            Track = t, IsQueued = true
        }).ToList();
        Status.Text = queuedTracks.Count == 0 ? "Your queue is empty. Use + beside a song to add it." : $"Up next • {queuedTracks.Count} song{(queuedTracks.Count == 1 ? "" : "s")} • ⌘-click + to play a song next";
        ClearQueueBtn.IsVisible = true;
        UpdateQueueButton();
        UpdateProviderSelector();
        ListToTop();
    }

    void CloseQueueView()
    {
        showingQueue = false;
        ClearQueueBtn.IsVisible = false;
        SearchBox.PlaceholderText = ProviderSearchHint;
        if (queueReturnPlaylist != null && !queueReturnShowingPlaylists)
            OpenPlaylist(queueReturnPlaylist);
        else
            ShowPlaylists();
        SearchPill.IsVisible = !(showingQueue);
        UpdateQueueButton();
    }

    void SearchPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (showingQueue) return;
        if (searchOpen)
        {
            ToggleSearch(false);
            return;
        }
        SearchBox.PlaceholderText = currentPlaylist != null ? "Search in this playlist" : ProviderSearchHint;
        ToggleSearch(true);
    }

    // ---- saved library and playlist navigation ----
    void LoadLibrary()
    {
        try
        {
            if (!File.Exists(LibraryPath)) return;
            var saved = JsonSerializer.Deserialize<List<Track>>(File.ReadAllText(LibraryPath));
            if (saved != null) { library.Clear(); library.AddRange(saved); }
        }
        catch { /* Keep GlassPlayer opening if a local data file is damaged. */ }
    }

    void SaveLibrary()
    {
        try
        {
            Directory.CreateDirectory(DataFolder);
            File.WriteAllText(LibraryPath, JsonSerializer.Serialize(library));
        }
        catch (Exception ex) { Status.Text = "Couldn't save My Library: " + ex.Message; }
    }

    void LoadLibraryPlaylistPreferences()
    {
        try
        {
            if (!File.Exists(LibraryPlaylistUiPath)) return;
            var preferences = JsonSerializer.Deserialize<LibraryPlaylistPreferences>(File.ReadAllText(LibraryPlaylistUiPath));
            if (preferences == null) return;
            if (!string.IsNullOrWhiteSpace(preferences.Name)) libraryDisplayName = preferences.Name.Trim();
            libraryArtwork = !string.IsNullOrWhiteSpace(preferences.Artwork) && File.Exists(preferences.Artwork) ? preferences.Artwork : "";
            libraryHidden = preferences.Hidden;
        }
        catch { /* Invalid optional UI preferences fall back to defaults. */ }
    }

    void SaveLibraryPlaylistPreferences()
    {
        try
        {
            Directory.CreateDirectory(DataFolder);
            File.WriteAllText(LibraryPlaylistUiPath, JsonSerializer.Serialize(new LibraryPlaylistPreferences
            {
                Name = libraryDisplayName,
                Artwork = libraryArtwork,
                Hidden = libraryHidden
            }));
        }
        catch (Exception ex)
        {
            Status.Text = "Couldn't save My Library customization: " + ex.Message;
        }
    }

    void LoadPlaylists()
    {
        try
        {
            if (!File.Exists(PlaylistsPath)) return;
            var saved = JsonSerializer.Deserialize<List<SavedPlaylist>>(File.ReadAllText(PlaylistsPath));
            if (saved != null) { savedPlaylists.Clear(); savedPlaylists.AddRange(saved); }
        }
        catch { /* Playlist metadata can be rebuilt by importing the playlist again. */ }
    }

    void SavePlaylists()
    {
        try
        {
            Directory.CreateDirectory(DataFolder);
            File.WriteAllText(PlaylistsPath, JsonSerializer.Serialize(savedPlaylists));
        }
        catch (Exception ex) { Status.Text = "Couldn't save playlists: " + ex.Message; }
    }

    // The playback queue is intentionally session-only; it is not loaded or saved.

    static string TrackKey(Track t) => t.Source + "|" + (t.OpenUri ?? t.Id); 

    void AddToLibrary(IEnumerable<Track> tracks)
    {
        var keys = new HashSet<string>(library.Select(TrackKey), StringComparer.OrdinalIgnoreCase);
        foreach (var track in tracks)
            if (keys.Add(TrackKey(track))) library.Add(track);
        SaveLibrary();
    }

    static LibraryRow ToRow(Track t) => new()
    {
        Title = t.Title,
        Artist = t.Artist,
        Art = t.Art,
        DurationText = t.DurationText,
        Track = t
    };

    void ShowRows(IEnumerable<LibraryRow> rows, string message)
    {
        List.ItemsSource = rows.ToList();
        Status.Text = message;
        UpdateProviderSelector();
        if (quietListRefresh) return;
        ListToTop();
        AnimateListIn();
    }

    void ShowPlaylists()
    {
        showingQueue = false;
        SearchBox.PlaceholderText = ProviderSearchHint;
        SearchBox.Text = "";
        showingPlaylists = true;
        currentPlaylist = null;
        BackLabel.Text = "Playlists";
        BackBtn.IsVisible = false;
        SearchPill.IsVisible = true;
        ToggleSearch(false);
        RenderPlaylistRows();
    }

    // Which service a playlist belongs to, for the SoundCloud / Spotify switch.
    // Null = YouTube or local files, shown under both.
    static string? PlaylistService(SavedPlaylist p)
    {
        if (!string.IsNullOrWhiteSpace(p.SoundCloudId)) return "SoundCloud";
        if (!string.IsNullOrWhiteSpace(p.SpotifyId)) return "Spotify";
        var top = p.Tracks.GroupBy(t => t.Source).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key;
        return top is "SoundCloud" or "Spotify" ? top : null;
    }

    string SelectedService => provider?.Name == "Spotify" ? "Spotify" : "SoundCloud";

    // The playlists home shows only the selected service's playlists.
    void RenderPlaylistRows()
    {
        string service = SelectedService;
        var rows = new List<LibraryRow>();
        // Liked Songs first, then everything else in the order Spotify/SoundCloud gave it.
        foreach (var playlist in savedPlaylists.OrderBy(p => p.SpotifyId == "liked" ? 0 : 1))
        {
            var owner = PlaylistService(playlist);
            if (owner != null && owner != service) continue;
            var first = playlist.Tracks.FirstOrDefault();
            rows.Add(new LibraryRow
            {
                Title = playlist.Name,
                Artist = $"{(playlist.SpotifyId == "liked" ? "Liked songs" : "Playlist")} • {playlist.Tracks.Count:N0} song{(playlist.Tracks.Count == 1 ? "" : "s")}",
                Art = GetPlaylistArtwork(playlist, first),
                DurationText = "›",
                Playlist = playlist,
                IsEditablePlaylist = true
            });
        }
        if (service == "Spotify" && followedArtists.Count > 0)
        {
            int at = rows.Count > 0 && rows[0].Playlist?.SpotifyId == "liked" ? 1 : 0; // right after Liked Songs
            rows.Insert(at, new LibraryRow
            {
                Title = "Followed artists",
                Artist = $"{followedArtists.Count:N0} artist{(followedArtists.Count == 1 ? "" : "s")}",
                Art = followedArtists.FirstOrDefault(a => a.Image != null)?.Image,
                DurationText = "›",
                IsArtistsEntry = true
            });
        }
        if (library.Count > 0 && !libraryHidden)
        {
            rows.Insert(0, new LibraryRow
            {
                Title = libraryDisplayName,
                Artist = $"All saved songs • {library.Count:N0} songs",
                Art = !string.IsNullOrWhiteSpace(libraryArtwork) && File.Exists(libraryArtwork) ? libraryArtwork : library.FirstOrDefault()?.Art,
                DurationText = "›",
                Playlist = new SavedPlaylist { Name = libraryDisplayName, Artwork = libraryArtwork, Tracks = library.ToList() },
                IsEditablePlaylist = true,
                IsLibraryPlaylist = true
            });
        }
        string empty = service == "SoundCloud"
            ? (scAccount is { SignedIn: true } ? "No SoundCloud playlists yet. Make or like one on SoundCloud, then Sync now in Settings." : "Connect SoundCloud in Settings to bring in your Likes and playlists.")
            : (spotify is { SignedIn: true } ? "No Spotify playlists yet. Press Sync Spotify in Settings to bring in your library." : "Connect Spotify in Settings to bring in your playlists, Liked Songs and artists.");
        ShowRows(rows, rows.Count == 0 ? empty : $"Your {service} playlists");
    }

    static string? GetPlaylistArtwork(SavedPlaylist playlist, Track? first)
    {
        if (!string.IsNullOrWhiteSpace(playlist.Artwork) && File.Exists(playlist.Artwork)) return playlist.Artwork;
        return first?.Art;
    }

    void PlaylistEdit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: LibraryRow { Playlist: not null, IsEditablePlaylist: true } row })
            TogglePlaylistEditor(true, row.Playlist, row.IsLibraryPlaylist);
        e.Handled = true;
    }

    void PlaylistEditorDim_Click(object sender, PointerPressedEventArgs e) => TogglePlaylistEditor(false);
    void PlaylistEditorClose_Click(object sender, RoutedEventArgs e) => TogglePlaylistEditor(false);

    void TogglePlaylistEditor(bool open, SavedPlaylist? playlist = null, bool isLibraryPlaylist = false)
    {
        playlistEditorOpen = open;
        if (open)
        {
            if (playlist == null) return;
            editingPlaylist = playlist;
            editingLibraryPlaylist = isLibraryPlaylist;
            PlaylistEditorDeleteButton.IsVisible = true; // the library can be removed (hidden) too
            PlaylistEditorName.IsEnabled = true;
            editorArtworkPath = !string.IsNullOrWhiteSpace(playlist.Artwork) && File.Exists(playlist.Artwork) ? playlist.Artwork : null;
            PlaylistEditorName.Text = playlist.Name;
            PlaylistEditorStatus.Text = "";
            PlaylistEditorCoverStatus.Text = editorArtworkPath == null ? "Using the first song's cover." : Path.GetFileName(editorArtworkPath);
            LoadPlaylistEditorPreview(playlist, editorArtworkPath);
            PlaylistEditorOverlay.IsVisible = true;
            Anim(PlaylistEditorCard, OpacityProperty, 1, 220);
            Anim(PlaylistEditorScale, ScaleTransform.ScaleXProperty, 1, 280);
            Anim(PlaylistEditorScale, ScaleTransform.ScaleYProperty, 1, 280);
            Dispatcher.UIThread.Post(() => PlaylistEditorName.Focus(), DispatcherPriority.Input);
        }
        else
        {
            Anim(PlaylistEditorCard, OpacityProperty, 0, 160);
            Anim(PlaylistEditorScale, ScaleTransform.ScaleXProperty, .96, 180, () =>
            {
                if (!playlistEditorOpen) PlaylistEditorOverlay.IsVisible = false;
            });
            editingPlaylist = null;
            editingLibraryPlaylist = false;
        }
    }

    void PlaylistEditorResetCover_Click(object sender, RoutedEventArgs e)
    {
        editorArtworkPath = null;
        if (editingPlaylist != null) LoadPlaylistEditorPreview(editingPlaylist, null);
        PlaylistEditorCoverStatus.Text = "Using the first song's cover.";
        PlaylistEditorStatus.Text = "Default cover selected. Save changes to apply it.";
    }

    void PlaylistEditorSave_Click(object sender, RoutedEventArgs e)
    {
        if (editingPlaylist == null) return;
        string name = (PlaylistEditorName.Text ?? "").Trim();
        if (name.Length == 0)
        {
            PlaylistEditorStatus.Text = "Enter a playlist name first.";
            PlaylistEditorName.Focus();
            return;
        }
        if (savedPlaylists.Any(p => !ReferenceEquals(p, editingPlaylist) && string.Equals(p.Name.Trim(), name, StringComparison.OrdinalIgnoreCase)))
        {
            PlaylistEditorStatus.Text = "A playlist with that name already exists.";
            return;
        }
        if (editorArtworkPath != null && !File.Exists(editorArtworkPath))
        {
            PlaylistEditorStatus.Text = "That image file can no longer be found. Choose another image.";
            return;
        }
        string persistedArtwork = "";
        if (!string.IsNullOrWhiteSpace(editorArtworkPath))
        {
            try { persistedArtwork = PersistPlaylistArtwork(editorArtworkPath); }
            catch (Exception ex)
            {
                PlaylistEditorStatus.Text = "Couldn't save that cover: " + ex.Message;
                return;
            }
        }
        editingPlaylist.Name = name;
        editingPlaylist.Artwork = persistedArtwork;
        var updated = editingPlaylist;
        bool isLibrary = editingLibraryPlaylist;
        if (isLibrary)
        {
            libraryDisplayName = name;
            libraryArtwork = persistedArtwork;
            SaveLibraryPlaylistPreferences();
        }
        else
        {
            SavePlaylists();
        }
        TogglePlaylistEditor(false);
        if (!isLibrary && currentPlaylist != null && currentPlaylist.SpotifyId == updated.SpotifyId && !string.IsNullOrWhiteSpace(updated.SpotifyId))
            OpenPlaylist(updated);
        else if (!isLibrary && ReferenceEquals(currentPlaylist, updated)) OpenPlaylist(updated);
        else ShowPlaylists();
        Status.Text = isLibrary ? "Saved changes to My Library." : $"Saved changes to {updated.Name}.";
    }

    string PersistPlaylistArtwork(string sourcePath)
    {
        string fullSource = Path.GetFullPath(sourcePath);
        string coverFolder = Path.Combine(DataFolder, "playlist-covers");
        Directory.CreateDirectory(coverFolder);
        string fullFolder = Path.GetFullPath(coverFolder) + Path.DirectorySeparatorChar;
        if (fullSource.StartsWith(fullFolder, StringComparison.OrdinalIgnoreCase)) return fullSource;
        string extension = Path.GetExtension(fullSource).ToLowerInvariant();
        if (extension is not ".png" and not ".jpg" and not ".jpeg" and not ".webp" and not ".bmp" and not ".gif")
            throw new InvalidOperationException("Choose a PNG, JPG, WEBP, BMP, or GIF image.");
        string destination = Path.Combine(coverFolder, "cover-" + Guid.NewGuid().ToString("N") + extension);
        File.Copy(fullSource, destination, overwrite: false);
        return destination;
    }

    void OpenPlaylist(SavedPlaylist playlist)
    {
        showingQueue = false;
        SearchBox.PlaceholderText = "Search in this playlist";
        SearchBox.Text = "";
        showingPlaylists = false;
        currentPlaylist = playlist;
        BackLabel.Text = "Playlists";
        BackBtn.IsVisible = true;
        SearchPill.IsVisible = true;
        var rows = playlist.Tracks.Select(ToRow).ToList();
        ShowRows(rows, $"{playlist.Name} • {rows.Count:N0} songs");
    }

    void Back_Click(object s, RoutedEventArgs e)
    {
        if (showingQueue) CloseQueueView();
        else if (artistPlaylist != null && ReferenceEquals(currentPlaylist, artistPlaylist)) ShowArtists(); // artist → artists list
        else if (!showingPlaylists) ShowPlaylists();
    }

    // ---- followed artists (Spotify) ----
    static readonly string ArtistsPath = Path.Combine(DataFolder, "spotify-artists.json");
    List<FollowedArtist> followedArtists = new();
    readonly Dictionary<string, List<Track>> artistTopTracks = new(); // per session; fetched when opened
    SavedPlaylist? artistPlaylist; // the artist page currently shown (not saved as a playlist)

    void LoadFollowedArtists()
    {
        try { if (File.Exists(ArtistsPath)) followedArtists = JsonSerializer.Deserialize<List<FollowedArtist>>(File.ReadAllText(ArtistsPath)) ?? new(); }
        catch { followedArtists = new(); }
    }

    void SaveFollowedArtists()
    {
        try { File.WriteAllText(ArtistsPath, JsonSerializer.Serialize(followedArtists)); } catch { }
    }

    void ShowArtists()
    {
        showingQueue = false;
        showingPlaylists = false;
        currentPlaylist = null;
        artistPlaylist = null;
        SearchBox.Text = "";
        ToggleSearch(false);
        BackLabel.Text = "Playlists";
        BackBtn.IsVisible = true;
        var rows = followedArtists.Select(a => new LibraryRow
        {
            Title = a.Name,
            Artist = "Artist",
            Art = a.Image,
            DurationText = "›",
            ArtistId = a.Id
        }).ToList();
        ShowRows(rows, rows.Count == 0 ? "You don't follow any artists on Spotify yet." : $"{rows.Count:N0} followed artist{(rows.Count == 1 ? "" : "s")}");
    }

    // An artist's top songs, loaded on demand (one request, then cached for the session).
    async Task OpenArtistAsync(LibraryRow row)
    {
        if (spotify == null || row.ArtistId == null) return;
        if (!artistTopTracks.TryGetValue(row.ArtistId, out var tracks))
        {
            Status.Text = $"Loading {row.Title}'s top songs…";
            try { tracks = await spotify.ArtistTopTracksAsync(row.ArtistId); artistTopTracks[row.ArtistId] = tracks; }
            catch (Exception ex) { Status.Text = ex.Message; return; }
        }
        artistPlaylist = new SavedPlaylist { Name = row.Title, Tracks = tracks };
        OpenPlaylist(artistPlaylist);
        BackLabel.Text = "Artists";
        Status.Text = $"{row.Title} • top songs";
    }
}
