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

/// <summary>Bringing in playlists: Spotify and SoundCloud sync, importing, accounts and settings.</summary>
public partial class MainWindow
{
    async Task SyncPlaylistsAsync(bool showStatus = true)
    {
        void SetSyncMessage(string message)
        {
            SettingsSyncStatus.Text = message;
            if (showStatus) Status.Text = message;
        }

        if (spotify == null || !spotify.Enabled)
        {
            SetSyncMessage("Spotify isn't configured yet. Add your Spotify Client ID in config.json, then restart GlassPlayer.");
            return;
        }
        if (!spotify.SignedIn)
        {
            SetSyncMessage("Connect Spotify in Settings first.");
            return;
        }

        if (SpotifyCoolingDown())
        {
            SetSyncMessage($"Spotify asked GlassPlayer+ to pause syncing until {cfg.SpotifyCooldownUntilUtc.ToLocalTime():t}. Your saved playlists are kept as they are.");
            return;
        }

        SettingsSyncBtn.IsEnabled = false;
        SettingsSyncStatus.Text = "Syncing your Spotify library…";
        if (showStatus) Status.Text = SettingsSyncStatus.Text;
        int added = 0, synced = 0, unchanged = 0, skipped = 0, newPlaylists = 0;
        bool libraryAccess = false;
        try
        {
            var knownSnapshots = new Dictionary<string, string>();
            libraryAccess = await spotify.HasLibraryAccessAsync();
            if (libraryAccess)
            {
                // 1) Every playlist in your Spotify library. The list includes each playlist's
                //    version stamp, so no extra "has it changed?" request is needed.
                var mine = await spotify.MyPlaylistsAsync();
                var mineIds = new HashSet<string>(mine.Select(p => p.Id));
                foreach (var info in mine)
                {
                    knownSnapshots[info.Id] = info.Snapshot;
                    if (savedPlaylists.Any(p => p.SpotifyId == info.Id)) continue;
                    savedPlaylists.Add(new SavedPlaylist { SpotifyId = info.Id, Name = info.Name, SpotifyAuto = true });
                    newPlaylists++;
                }
                // Unfollowed on Spotify: drop the automatic copy (link imports are never removed).
                savedPlaylists.RemoveAll(p => p.SpotifyAuto && p.SpotifyId != "liked" && !mineIds.Contains(p.SpotifyId));

                // 2) Liked Songs: one cheap check, full download only when it changed.
                var stamp = await spotify.LikedStampAsync();
                var liked = savedPlaylists.FirstOrDefault(p => p.SpotifyId == "liked");
                if (liked == null)
                {
                    liked = new SavedPlaylist { SpotifyId = "liked", Name = "Liked Songs", SpotifyAuto = true };
                    savedPlaylists.Add(liked);
                }
                if (stamp != liked.SpotifySnapshot || liked.Tracks.Count == 0)
                {
                    SettingsSyncStatus.Text = "Syncing Liked Songs…";
                    var songs = await spotify.LikedSongsAsync();
                    var old = new HashSet<string>(liked.Tracks.Select(TrackKey), StringComparer.OrdinalIgnoreCase);
                    added += songs.Count(t => !old.Contains(TrackKey(t)));
                    liked.Tracks = songs;
                    liked.SpotifySnapshot = stamp;
                    synced++;
                }
                else unchanged++;

                // 3) Followed artists (their top songs load when you open one).
                SettingsSyncStatus.Text = "Syncing followed artists…";
                followedArtists = (await spotify.FollowedArtistsAsync()).Select(a => new FollowedArtist(a.Id, a.Name, a.Image)).ToList();
                SaveFollowedArtists();
            }

            // 4) Download only the playlists whose version stamp changed since last time.
            var linked = savedPlaylists.Where(p => !string.IsNullOrWhiteSpace(p.SpotifyId) && p.SpotifyId != "liked").ToList();
            int index = 0;
            foreach (var playlist in linked)
            {
                index++;
                SettingsSyncStatus.Text = $"Checking {playlist.Name}… ({index}/{linked.Count})";
                var snapshot = knownSnapshots.TryGetValue(playlist.SpotifyId, out var known) ? known : await spotify.PlaylistSnapshotAsync(playlist.SpotifyId);
                if (snapshot != null && snapshot == playlist.SpotifySnapshot && playlist.Tracks.Count > 0)
                {
                    unchanged++;
                    continue;
                }
                SettingsSyncStatus.Text = $"Syncing {playlist.Name}… ({index}/{linked.Count})";
                List<Track> latest;
                try { latest = await spotify.PlaylistAsync(playlist.SpotifyId); }
                catch (SpotifyRateLimitedException) { throw; }
                catch
                {
                    // Some playlists (e.g. Spotify-made mixes) can't be read by apps; skip them.
                    skipped++;
                    if (playlist.SpotifyAuto && playlist.Tracks.Count == 0) savedPlaylists.Remove(playlist);
                    continue;
                }
                var oldKeys = new HashSet<string>(playlist.Tracks.Select(TrackKey), StringComparer.OrdinalIgnoreCase);
                added += latest.Count(t => !oldKeys.Contains(TrackKey(t)));
                playlist.Tracks = latest;
                playlist.SpotifySnapshot = snapshot ?? "";
                AddToLibrary(latest);
                synced++;
            }
            SavePlaylists();
            RefreshViewAfterSync();
            string message = synced == 0
                ? $"Spotify is up to date • {unchanged} checked, no changes"
                : $"Spotify synced • {synced} updated, {added:N0} new song{(added == 1 ? "" : "s")}" + (unchanged > 0 ? $", {unchanged} unchanged" : "");
            if (newPlaylists > 0) message += $" • {newPlaylists} new playlist{(newPlaylists == 1 ? "" : "s")}";
            if (libraryAccess && followedArtists.Count > 0) message += $" • {followedArtists.Count} artists";
            if (skipped > 0) message += $" • {skipped} couldn't be read";
            message += ".";
            if (!libraryAccess) message += " Reconnect Spotify (Settings → Accounts) to also bring in all your playlists, Liked Songs and artists.";
            SetSyncMessage(message);
        }
        catch (SpotifyRateLimitedException ex)
        {
            if (synced > 0) SavePlaylists(); // keep whatever finished before the limit hit
            // Remember it across restarts so neither startup sync nor the button retries early.
            cfg.SpotifyCooldownUntilUtc = DateTime.UtcNow + ex.RetryAfter;
            cfg.Save();
            SetSyncMessage(ex.Message + " Your saved playlists are kept as they are.");
        }
        catch (Exception ex)
        {
            var detail = ex.Message;
            if (detail.Contains("not be registered", StringComparison.OrdinalIgnoreCase))
            {
                // Spotify development mode: only accounts added in the app's dashboard may use it.
                SetSyncMessage("This Spotify account isn't on GlassPlayer+'s allowed list yet. Ask the app's owner to add your Spotify email under User Management in the Spotify developer dashboard.");
                return;
            }
            if (detail.Contains("403", StringComparison.OrdinalIgnoreCase) || detail.Contains("scope", StringComparison.OrdinalIgnoreCase) || detail.Contains("Forbidden", StringComparison.OrdinalIgnoreCase))
                detail += " Reconnect Spotify in Settings → Accounts, then try again.";
            SetSyncMessage("Sync failed: " + detail);
        }
        finally { SettingsSyncBtn.IsEnabled = true; }
    }

    async void SpotifySync_Click(object s, RoutedEventArgs e) => await SyncPlaylistsAsync();

    bool SpotifyCoolingDown() => DateTime.UtcNow < cfg.SpotifyCooldownUntilUtc;

    async void SoundCloudSync_Click(object s, RoutedEventArgs e)
    {
        if (scAccount is not { SignedIn: true })
        {
            ScSyncStatus.Text = "Connect SoundCloud in Accounts above first.";
            return;
        }
        await SyncSoundCloudAsync(showStatus: true);
    }

    // ---- SoundCloud account: Likes + library playlists become GlassPlayer playlists ----
    SoundCloudAccount? scAccount;
    bool scSyncing;

    async Task SyncSoundCloudAsync(bool showStatus)
    {
        if (scAccount is not { SignedIn: true } || scSyncing) return;
        scSyncing = true;
        void Say(string message)
        {
            ScSyncStatus.Text = message;
            if (showStatus) Status.Text = message;
        }
        ScSyncBtn.IsEnabled = false;
        try
        {
            Say("Syncing your SoundCloud likes and playlists…");
            int added = 0, synced = 0;
            var likes = await scAccount.LikesAsync();
            if (likes.Count > 0) { added += UpsertSoundCloudPlaylist("likes", "SoundCloud Likes", likes); synced++; }
            foreach (var info in await scAccount.PlaylistsAsync())
            {
                Say($"Syncing SoundCloud • {info.Title}…");
                List<Track> tracks;
                try { tracks = await scAccount.PlaylistTracksAsync(info.Id); }
                catch (SoundCloudSignedOutException) { throw; }
                catch { continue; } // one broken/private playlist shouldn't stop the rest
                if (tracks.Count == 0) continue;
                added += UpsertSoundCloudPlaylist(info.Id, info.Title, tracks);
                synced++;
            }
            SavePlaylists();
            RefreshViewAfterSync();
            Say($"SoundCloud synced • {synced} playlist{(synced == 1 ? "" : "s")}, {added:N0} new track{(added == 1 ? "" : "s")}.");
        }
        catch (SoundCloudSignedOutException ex)
        {
            scAccount.SignOut();
            Say(ex.Message);
            await RefreshAccountsAsync();
        }
        catch (Exception ex)
        {
            Say("SoundCloud sync failed: " + ex.Message);
            try { File.AppendAllText(Path.Combine(DataFolder, "audio.log"), $"{DateTime.Now:HH:mm:ss} SoundCloud sync failed: {ex}\n"); } catch { }
        }
        finally { scSyncing = false; ScSyncBtn.IsEnabled = true; }
    }

    // Updates the playlist with this SoundCloud id (keeping any name/cover you changed) or adds it.
    int UpsertSoundCloudPlaylist(string soundCloudId, string name, List<Track> tracks)
    {
        var playlist = savedPlaylists.FirstOrDefault(p => p.SoundCloudId == soundCloudId);
        if (playlist == null)
        {
            playlist = new SavedPlaylist { SoundCloudId = soundCloudId, Name = name };
            savedPlaylists.Add(playlist);
        }
        var oldKeys = new HashSet<string>(playlist.Tracks.Select(TrackKey), StringComparer.OrdinalIgnoreCase);
        int added = tracks.Count(t => !oldKeys.Contains(TrackKey(t)));
        playlist.Tracks = tracks;
        return added;
    }

    void Import_Click(object s, RoutedEventArgs e) => ToggleImport(true);
    void SettingsImport_Click(object s, RoutedEventArgs e) { ToggleSettings(false); ToggleImport(true); }
    void ImportDim_Click(object s, PointerPressedEventArgs e) => ToggleImport(false);
    void Import_KeyDown(object s, KeyEventArgs e) { if (e.Key == Key.Enter) ImportGo_Click(s, e); }

    async void ImportGo_Click(object s, RoutedEventArgs e)
    {
        var link = (ImportBox.Text ?? "").Trim();
        if (link.Length == 0) return;
        ImportGo.IsEnabled = false;
        ImportStatus.Text = "Importing…";
        try
        {
            List<Track> tracks;
            string spotifyId = "";
            var sp = Regex.Match(link, "playlist[/:]([A-Za-z0-9]+)");
            if (link.Contains("spotify", StringComparison.OrdinalIgnoreCase))
            {
                if (!sp.Success) throw new Exception("For Spotify, paste a playlist link.");
                if (!spotify!.Enabled) throw new Exception("Spotify needs a Client ID first (see Settings).");
                spotifyId = sp.Groups[1].Value;
                tracks = await spotify.PlaylistAsync(spotifyId);
            }
            else if (Regex.IsMatch(link, "youtube\\.com|youtu\\.be|soundcloud\\.com", RegexOptions.IgnoreCase))
                tracks = await Importer.FromLinkAsync(link);
            else
                throw new Exception("Paste a link from YouTube, YouTube Music, SoundCloud or Spotify.");

            if (tracks.Count == 0) ImportStatus.Text = "Nothing found at that link.";
            else
            {
                AddToLibrary(tracks);
                if (!string.IsNullOrWhiteSpace(spotifyId))
                {
                    var playlist = savedPlaylists.FirstOrDefault(p => p.SpotifyId == spotifyId);
                    if (playlist == null)
                    {
                        playlist = new SavedPlaylist { SpotifyId = spotifyId, Name = "Spotify playlist " + spotifyId[..Math.Min(6, spotifyId.Length)] };
                        savedPlaylists.Add(playlist);
                    }
                    playlist.Tracks = tracks;
                    SavePlaylists();
                }
                else
                {
                    savedPlaylists.Add(new SavedPlaylist { Name = "Imported playlist", Tracks = tracks });
                    SavePlaylists();
                }
                ShowPlaylists();
                Status.Text = $"Added {tracks.Count:N0} song{(tracks.Count == 1 ? "" : "s")} • My Library has {library.Count:N0} songs";
                ImportBox.Text = "";
                ToggleImport(false);
            }
        }
        catch (Exception ex) { ImportStatus.Text = ex.Message; }
        ImportGo.IsEnabled = true;
    }

    // ---- settings sheet ----
    void Settings_Click(object s, RoutedEventArgs e) => ToggleSettings(!settingsOpen);
    void CloseSettings_Click(object s, RoutedEventArgs e) => ToggleSettings(false);
    void Dim_Click(object s, PointerPressedEventArgs e) => ToggleSettings(false);

    async void ToggleSettings(bool open)
    {
        settingsOpen = open;
        if (open)
        {
            Overlay.IsVisible = true;
            Anim(Dim, OpacityProperty, 1, 300);
            Anim(Sheet, OpacityProperty, 1, 350);
            Anim(SheetScale, ScaleTransform.ScaleXProperty, 1, 450);
            Anim(SheetScale, ScaleTransform.ScaleYProperty, 1, 450);
            _ = RefreshCacheSizeAsync();
            await RefreshAccountsAsync();
        }
        else
        {
            Anim(Dim, OpacityProperty, 0, 250);
            Anim(Sheet, OpacityProperty, 0, 250);
            Anim(SheetScale, ScaleTransform.ScaleXProperty, .94, 280);
            Anim(SheetScale, ScaleTransform.ScaleYProperty, .94, 280, () => { if (!settingsOpen) Overlay.IsVisible = false; });
        }
    }

    void Quality_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { IsChecked: true, Tag: string tag } || !int.TryParse(tag, out int height)) return;
        MusicVideo.MaxHeight = height;
        if (cfg.VideoQuality != height) { cfg.VideoQuality = height; cfg.Save(); }
    }

    void Crossfade_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { IsChecked: true, Tag: string tag } || !int.TryParse(tag, out int seconds)) return;
        if (cfg.CrossfadeSeconds != seconds) { cfg.CrossfadeSeconds = seconds; cfg.Save(); }
    }

    async Task RefreshCacheSizeAsync()
    {
        CacheSizeText.Text = "Calculating…";
        var (bytes, files) = await Task.Run(() =>
        {
            try
            {
                if (!Directory.Exists(Cache.Dir)) return (0L, 0);
                var all = new DirectoryInfo(Cache.Dir).GetFiles();
                return (all.Sum(f => f.Length), all.Length);
            }
            catch { return (0L, 0); }
        });
        CacheSizeText.Text = files == 0
            ? "Empty"
            : $"{bytes / 1048576.0:0.#} MB in {files:N0} file{(files == 1 ? "" : "s")} • cleared automatically after 3 days";
    }

    async void ClearCache_Click(object sender, RoutedEventArgs e)
    {
        ClearCacheBtn.IsEnabled = false;
        var (freed, skipped) = await Task.Run(() =>
        {
            long total = 0; int busy = 0;
            if (Directory.Exists(Cache.Dir))
                foreach (var f in new DirectoryInfo(Cache.Dir).GetFiles())
                {
                    try { long size = f.Length; f.Delete(); total += size; }
                    catch { busy++; } // e.g. the song playing right now
                }
            return (total, busy);
        });
        await RefreshCacheSizeAsync();
        if (freed > 0 || skipped > 0)
            CacheSizeText.Text = $"Freed {freed / 1048576.0:0.#} MB" + (skipped > 0 ? $" • {skipped} in use, kept" : "");
        ClearCacheBtn.IsEnabled = true;
    }

    async Task RefreshAccountsAsync()
    {
        SoundCloudDetail.Text = "Works out of the box. No sign-in needed.";
        await RefreshSoundCloudCardAsync();

        if (spotify == null || !spotify.Enabled)
        {
            SpotifyName.Text = "Spotify";
            SpotifyDetail.Text = "Add your free Spotify Client ID to config.json in the data folder to turn it on (see the README).";
            SpotifyAction.IsVisible = false;
            SetAvatar(null, "S");
            return;
        }
        SpotifyAction.IsVisible = true;
        if (!spotify.SignedIn)
        {
            SpotifyName.Text = "Not connected";
            SpotifyDetail.Text = "Connect to bring in your playlists. With Premium, songs play through the Spotify app; without it, from SoundCloud / YouTube Music.";
            SpotifyAction.Content = "Connect";
            SetAvatar(null, "S");
            return;
        }

        SpotifyAction.Content = "Sign out";
        SpotifyName.Text = "Loading…";
        SpotifyDetail.Text = "";
        try
        {
            var pr = await spotify.ProfileAsync();
            if (pr == null)
            {
                SpotifyName.Text = "Connected";
                SpotifyDetail.Text = "Couldn't load your profile. Sign out and connect again.";
                SetAvatar(null, "S");
                return;
            }
            SpotifyName.Text = pr.Name;
            string plan = pr.Plan switch
            {
                "premium" => "Spotify Premium",
                null => "Connected",
                _ => "Free plan. Songs play from SoundCloud / YouTube Music"
            };
            SpotifyDetail.Text = pr.Country != null ? $"{plan} ({pr.Country})" : plan;
            SetAvatar(pr.Image, pr.Name.Length > 0 ? pr.Name[..1].ToUpper() : "S");
            // Signed in before Liked Songs / artists were supported: offer a one-time reconnect.
            spotifyNeedsReconnect = !await spotify.HasLibraryAccessAsync();
            if (spotifyNeedsReconnect)
            {
                SpotifyDetail.Text += " • Reconnect once to bring in Liked Songs and artists";
                SpotifyAction.Content = "Reconnect";
            }
        }
        catch (Exception ex) { SpotifyName.Text = "Connected"; SpotifyDetail.Text = ex.Message; }
    }

    async Task RefreshSoundCloudCardAsync()
    {
        void Avatar(string? url, string initial)
        {
            ScAvatarImage.Url = url;
            ScAvatarInitial.Text = initial;
            ScAvatarInitial.IsVisible = url == null;
        }
        if (scAccount is not { SignedIn: true })
        {
            ScName.Text = "SoundCloud";
            ScDetail.Text = "Sign in to bring in your Likes and playlists. Search works without it.";
            SoundCloudAction.Content = "Connect";
            Avatar(null, "S");
            return;
        }
        SoundCloudAction.Content = "Sign out";
        ScName.Text = "Loading…";
        ScDetail.Text = "";
        try
        {
            var (name, avatar) = await scAccount.ProfileAsync();
            ScName.Text = name;
            int imported = savedPlaylists.Count(p => !string.IsNullOrWhiteSpace(p.SoundCloudId));
            ScDetail.Text = imported > 0 ? $"SoundCloud • {imported} playlist{(imported == 1 ? "" : "s")} synced" : "SoundCloud • connected";
            Avatar(avatar, name.Length > 0 ? name[..1].ToUpper() : "S");
        }
        catch (SoundCloudSignedOutException ex)
        {
            scAccount.SignOut();
            ScName.Text = "SoundCloud";
            ScDetail.Text = ex.Message;
            SoundCloudAction.Content = "Connect";
            Avatar(null, "S");
        }
        catch (Exception ex) { ScName.Text = "Connected"; ScDetail.Text = "Couldn't load your profile: " + ex.Message; }
    }

    bool spotifyNeedsReconnect;

    async void SpotifyAction_Click(object s, RoutedEventArgs e)
    {
        if (spotify == null) return;
        if (spotify.SignedIn && spotifyNeedsReconnect)
        {
            // Sign in again so Spotify asks for the new permissions, then pull in the library.
            if (activeSp != null) { await Safe(spotify.PauseAsync); activeSp = null; SetPlaying(false); }
            spotify.SignOut();
            SpotifyAction.IsEnabled = false;
            SpotifyDetail.Text = "Approve GlassPlayer+ in your browser…";
            try { await spotify.ConnectAsync(); }
            catch (Exception ex) { SpotifyDetail.Text = ex.Message; SpotifyAction.IsEnabled = true; return; }
            SpotifyAction.IsEnabled = true;
            await RefreshAccountsAsync();
            await SyncPlaylistsAsync();
            return;
        }
        if (spotify.SignedIn)
        {
            if (activeSp != null) { await Safe(spotify.PauseAsync); activeSp = null; SetPlaying(false); }
            spotify.SignOut();
            await RefreshAccountsAsync();
            return;
        }
        SpotifyAction.IsEnabled = false;
        SpotifyDetail.Text = "Approve GlassPlayer+ in your browser…";
        try { await spotify.ConnectAsync(); }
        catch (Exception ex) { SpotifyDetail.Text = ex.Message; SpotifyAction.IsEnabled = true; return; }
        SpotifyAction.IsEnabled = true;
        await RefreshAccountsAsync();
        await SyncPlaylistsAsync(); // bring in playlists, Liked Songs and artists straight away
    }

    void Setting_Click(object s, RoutedEventArgs e)
    {
        if (s is not ToggleButton { Tag: string key } tb) return;
        bool on = tb.IsChecked == true;
        switch (key)
        {
            case "Autoplay": cfg.Autoplay = on; break;
            case "Launch": cfg.LaunchSpotify = on; Spotify.AutoLaunch = on; break;
            case "Volume": cfg.RememberVolume = on; break;
            case "Glow": cfg.AmbientGlow = on; Anim(Ambient, OpacityProperty, on ? 1 : 0, 600); break;
            case "AutoSync": cfg.AutoSync = on; break;
            case "Resume": cfg.ResumeSession = on; break;
            case "AutoHide":
                cfg.FullscreenAutoHide = on;
                if (!on) ShowFullscreenControls();
                break;
            case "Videos":
                cfg.FullscreenVideos = on;
                if (fullscreen)
                {
                    if (on) _ = LoadVideoAsync(nowPlaying);
                    else { StopVideo(); videoTrack = null; }
                }
                break;
        }
        cfg.Save();
    }
}
