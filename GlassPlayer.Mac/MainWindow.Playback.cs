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

/// <summary>Starting songs, next/previous, shuffle, repeat, crossfade and resume.</summary>
public partial class MainWindow
{
    async Task PlayAsync(Track t, long startAtMs = 0, bool crossfade = false)
    {
        // Each click gets a generation number. Rapid skips invalidate any older
        // resolver/play request, and the semaphore prevents providers from starting
        // two tracks concurrently.
        int requestId = Interlocked.Increment(ref playbackRequestId);
        pendingResume = null;
        nowPlaying = t;
        media?.SetTrack(t);
        SyncProviderToTrack(t);
        if (lyricsOpen) _ = LoadLyricsAsync(t);
        if (fullscreen && cfg.FullscreenVideos) _ = LoadVideoAsync(t);
        advanced = false;
        fallbackMs = t.DurationMs;
        if (!PlayerPanel.IsVisible) RevealPlayer();
        Anim(ArtScale, ScaleTransform.ScaleXProperty, 1, 420, from: .95);
        Anim(ArtScale, ScaleTransform.ScaleYProperty, 1, 420, from: .95);
        updating = true;
        Seek.Maximum = 1;
        Seek.Value = 0;
        Cur.Text = "0:00";
        Dur.Text = t.DurationMs > 0 ? Fmt(TimeSpan.FromMilliseconds(t.DurationMs)) : "0:00";
        updating = false;
        TitleText.Text = t.Title;
        ArtistText.Text = t.Artist;
        Fade(TitleText, 0, 1, 220);
        Fade(ArtistText, 0, 1, 260);
        SetCover(null);
        _ = LoadPlayerArtworkAsync(t, requestId);

        await playbackGate.WaitAsync();
        try
        {
            if (requestId != Volatile.Read(ref playbackRequestId)) return;

            // Let the previous song go before resolving the new one so the UI and audible
            // track don't drift apart: a crossfade lets it fade out over the chosen time,
            // a manual skip gets a short fade instead of a hard cut.
            engine?.Release(crossfade ? CrossfadeMs : SkipFadeMs);
            if (activeSp != null)
            {
                var oldSp = activeSp;
                activeSp = null;
                rPlaying = false;
                await Safe(oldSp.PauseAsync);
                if (requestId != Volatile.Read(ref playbackRequestId)) return;
            }

            Status.Text = "";
            SetPlaying(false);
            if (t.Source == "Spotify" && providers["Spotify"] is Spotify sp)
            {
                // Free Spotify plan: Spotify won't let other apps play its music, so play
                // the same song from SoundCloud / YouTube Music instead.
                if (await sp.CheckPremiumAsync() == false)
                {
                    if (requestId != Volatile.Read(ref playbackRequestId)) return;
                    await PlayAlternativeAsync(t, requestId, "Spotify needs Premium to play songs.", freePlan: true, crossfade: crossfade, startAtMs: startAtMs);
                    return;
                }
                if (requestId != Volatile.Read(ref playbackRequestId)) return;
                Status.Text = "Starting Spotify…";
                if (sp.Web != null) await sp.Web.StartAsync();
                if (requestId != Volatile.Read(ref playbackRequestId)) return;

                if (spotifyRefused.Contains(t.Id))
                {
                    await PlayAlternativeAsync(t, requestId, "Spotify can't play this song here.", crossfade: crossfade, startAtMs: startAtMs);
                    return;
                }
                string device;
                try { device = await sp.PlayAsync(t.OpenUri!); }
                catch (SpotifyPremiumRequiredException)
                {
                    if (requestId != Volatile.Read(ref playbackRequestId)) return;
                    await PlayAlternativeAsync(t, requestId, "Spotify needs Premium to play songs.", freePlan: true, startAtMs: startAtMs);
                    return;
                }
                catch (SpotifyTrackUnavailableException unavailable)
                {
                    // Spotify refuses this one track for this account: play the same song
                    // from SoundCloud / YouTube Music instead of failing.
                    spotifyRefused.Add(t.Id);
                    if (requestId != Volatile.Read(ref playbackRequestId)) return;
                    await PlayAlternativeAsync(t, requestId, unavailable.Message, startAtMs: startAtMs);
                    return;
                }
                if (requestId != Volatile.Read(ref playbackRequestId))
                {
                    // A newer skip arrived while Spotify was starting. Stop this stale
                    // request before allowing the latest request through the gate.
                    await Safe(sp.PauseAsync);
                    return;
                }
                playStart = DateTime.UtcNow;
                activeSp = sp;
                rPlaying = true; rProgress = 0; rDuration = 0;
                rStamp = DateTime.UtcNow; lastPoll = DateTime.MinValue;
                SetPlaying(true);
                Status.Text = $"Playing on {device}";
                await Safe(() => sp.VolumeAsync((int)(Volume.Value * 100)));
                if (startAtMs > 0 && requestId == Volatile.Read(ref playbackRequestId))
                {
                    await Safe(() => sp.SeekAsync((int)startAtMs));
                    rProgress = (int)startAtMs; rStamp = DateTime.UtcNow; lastPoll = DateTime.UtcNow;
                }
            }
            else
            {
                var ready = preloader.GetAsync(t, false);
                if (!ready.IsCompleted) Status.Text = "Loading…";
                var song = await ready;
                if (requestId != Volatile.Read(ref playbackRequestId)) return;
                if (song == null)
                {
                    Status.Text = "This track can't be streamed.";
                    SetPlaying(false);
                    return;
                }
                streaming = (song.Played, song.Url);
                engine!.Open(song.Url, crossfade ? CrossfadeMs : 0);
                Preloader.KeepForReplay(song);
                playStart = DateTime.UtcNow;
                SetPlaying(true);
                Status.Text = "";
                if (startAtMs > 0) _ = SeekEngineWhenReadyAsync(startAtMs, requestId);
                PrepareUpcoming();
            }
        }
        catch (Exception ex)
        {
            if (requestId == Volatile.Read(ref playbackRequestId))
            {
                Status.Text = ex.Message;
                SetPlaying(false);
            }
        }
        finally { playbackGate.Release(); }
    }

    (Track Track, string Url)? streaming; // the web stream now playing, until it has been retried once

    /// <summary>YouTube sometimes refuses a stream address it just gave out; downloading the song still works.</summary>
    async Task<bool> RetryAsDownloadAsync()
    {
        if (streaming is not { Track.Source: "YouTube Music" } s || !s.Url.StartsWith("http")) return false;
        streaming = null;
        int requestId = Volatile.Read(ref playbackRequestId);
        Status.Text = "Loading…";
        try
        {
            var path = await Dlp.DownloadAsync("https://music.youtube.com/watch?v=" + s.Track.Id, "yt" + s.Track.Id);
            if (requestId != Volatile.Read(ref playbackRequestId)) return true;
            engine!.Open(path);
            playStart = DateTime.UtcNow;
            SetPlaying(true);
            Status.Text = "";
            return true;
        }
        catch (Exception ex) { AudioEngine.Log("Retry failed: " + ex.Message); return requestId != Volatile.Read(ref playbackRequestId); }
    }

    readonly HashSet<string> spotifyRefused = new(); // tracks Spotify refused this session

    async Task PlayAlternativeAsync(Track t, int requestId, string why, bool freePlan = false, bool crossfade = false, long startAtMs = 0)
    {
        var ready = preloader.GetAsync(t, true);
        if (!ready.IsCompleted)
            Status.Text = freePlan ? "Finding this song on SoundCloud / YouTube…"
                                   : "Spotify can't play this one here. Finding it on SoundCloud / YouTube…";
        ReadySong? song = null;
        try { song = await ready; } catch { }
        if (requestId != Volatile.Read(ref playbackRequestId)) return;
        if (song == null)
        {
            Status.Text = why + " It wasn't found on SoundCloud or YouTube either.";
            SetPlaying(false);
            return;
        }
        if (song.Played.DurationMs > 0) fallbackMs = song.Played.DurationMs;
        streaming = (song.Played, song.Url);
        engine!.Open(song.Url, crossfade ? CrossfadeMs : 0);
        Preloader.KeepForReplay(song);
        playStart = DateTime.UtcNow;
        SetPlaying(true);
        if (startAtMs > 0) _ = SeekEngineWhenReadyAsync(startAtMs, requestId);
        Status.Text = freePlan ? $"Playing from {song.Played.Source} (Spotify free plan)"
                               : $"Playing from {song.Played.Source} (not playable on Spotify here)";
        PrepareUpcoming();
    }

    // ---- getting songs ready ahead of time ----
    Preloader preloader = null!;
    const int SkipFadeMs = 160;
    int CrossfadeMs => Math.Clamp(cfg.CrossfadeSeconds, 0, 12) * 1000;

    /// <summary>True when this Spotify song will be played from SoundCloud / YouTube Music.</summary>
    bool PlaysElsewhere(Track t) => t.Source == "Spotify" && (spotify?.Premium == false || spotifyRefused.Contains(t.Id));

    /// <summary>Starts looking up a song so pressing play on it is instant.</summary>
    void Warm(Track? t, bool keep)
    {
        if (t == null || t.Source == "Local") return;
        if (t.Source == "Spotify" && !PlaysElsewhere(t)) return; // Spotify itself starts fast
        var task = preloader.GetAsync(t, t.Source == "Spotify");
        if (keep)
            _ = task.ContinueWith(x =>
            {
                if (x.Status == TaskStatus.RanToCompletion && x.Result is { } song) Preloader.KeepForReplay(song);
            }, TaskScheduler.Default);
    }

    /// <summary>Readies the next songs (queue, shuffle pick or playlist order), downloaded in full.</summary>
    void PrepareUpcoming()
    {
        try
        {
            var next = Upcoming().Take(2).ToList();
            foreach (var t in next) Warm(t, keep: true);
            // In full screen, the next song's music video downloads now so it's there when the song starts.
            if (fullscreen && cfg.FullscreenVideos && next.Count > 0) PrefetchVideo(next[0]);
        }
        catch { }
    }

    static void PrefetchVideo(Track t) => _ = Task.Run(async () =>
    {
        try { if (await MusicVideo.FindIdAsync(t) is { } id) await MusicVideo.DownloadAsync(id); } catch { }
    });

    // The shuffle pick for Next is made ahead of time so it can be prepared too.
    string? preparedShuffleKey;

    IEnumerable<Track> Upcoming()
    {
        var list = new List<Track>();
        list.AddRange(queuedTracks.Take(2));
        if (list.Count >= 2) return list;
        var rows = (showingQueue
                ? (queueReturnPlaylist?.Tracks ?? library).Select(ToRow)
                : List.Items.Cast<object>().OfType<LibraryRow>())
            .Where(row => row.Track != null).ToList();
        if (rows.Count == 0) return list;
        int current = nowPlaying == null ? -1 : rows.FindIndex(r => TrackKey(r.Track!) == TrackKey(nowPlaying));
        if (shuffleEnabled && rows.Count > 1)
        {
            if (shuffleForwardHistory.Count > 0) list.Add(shuffleForwardHistory[^1]);
            else
            {
                var pick = rows.FirstOrDefault(r => TrackKey(r.Track!) == preparedShuffleKey);
                if (pick == null || (nowPlaying != null && TrackKey(pick.Track!) == TrackKey(nowPlaying)))
                {
                    pick = rows[PickShuffleTarget(rows, current)];
                    preparedShuffleKey = TrackKey(pick.Track!);
                }
                list.Add(pick.Track!);
            }
        }
        else if (rows.Count > 1)
        {
            list.Add(rows[(current + 1) % rows.Count].Track!);
            if (list.Count < 2) list.Add(rows[(current + 2 + rows.Count) % rows.Count].Track!);
        }
        return list;
    }

    void SetPlaying(bool on)
    {
        playing = on;
        PlayBtn.Content = Ic(on ? "IcPause" : "IcPlay");
        media?.SetPlaying(on);
    }

    // A stream needs a moment before it can be seeked; wait until it's actually playing.
    async Task SeekEngineWhenReadyAsync(long ms, int requestId)
    {
        for (int i = 0; i < 60; i++)
        {
            await Task.Delay(150);
            if (requestId != Volatile.Read(ref playbackRequestId) || engine == null) return;
            if (engine.LengthMs > 0 && engine.TimeMs > 0) { engine.TimeMs = ms; return; }
        }
    }

    // ---- what happens when a song ends: repeat one / next / stop at the end ----
    enum RepeatMode { Off, All, One }
    RepeatMode repeatMode;
    MacMedia? media;

    void OnTrackFinished(bool crossfade = false)
    {
        if (repeatMode == RepeatMode.One && nowPlaying != null) { _ = PlayAsync(nowPlaying); return; }
        if (!cfg.Autoplay) { SetPlaying(false); return; }
        if (repeatMode == RepeatMode.Off && queuedTracks.Count == 0 && !shuffleEnabled && IsLastInList())
        {
            SetPlaying(false);
            Status.Text = "End of the playlist. Turn on repeat to loop it.";
            return;
        }
        Step(1, crossfade); // wraps around to the first song when repeat is on
    }

    /// <summary>
    /// Crossfade: a few seconds before a song ends, the next one starts and the two blend.
    /// Only between songs the built-in player plays (Spotify Premium plays inside Spotify).
    /// </summary>
    DateTime lastCrossfadeAt;

    void MaybeStartCrossfade(long pos, long len)
    {
        int ms = CrossfadeMs;
        if (ms <= 0 || advanced || !playing || engine is not { CanCrossfade: true }) return;
        if (len < ms * 3L || pos < 1000 || pos < len - ms) return; // too short to blend, or not there yet
        if (repeatMode == RepeatMode.One || !cfg.Autoplay) return;
        if (repeatMode == RepeatMode.Off && queuedTracks.Count == 0 && !shuffleEnabled && IsLastInList()) return;
        if ((DateTime.UtcNow - lastCrossfadeAt).TotalMilliseconds < ms) return; // one blend at a time
        var next = Upcoming().FirstOrDefault();
        if (next == null || (next.Source == "Spotify" && !PlaysElsewhere(next))) return;
        lastCrossfadeAt = DateTime.UtcNow;
        advanced = true;
        OnTrackFinished(crossfade: true);
    }

    bool IsLastInList()
    {
        if (nowPlaying == null) return false;
        var rows = (showingQueue
                ? (queueReturnPlaylist?.Tracks ?? library).Select(ToRow)
                : List.Items.Cast<object>().OfType<LibraryRow>())
            .Where(row => row.Track != null).ToList();
        int index = rows.FindIndex(row => TrackKey(row.Track!) == TrackKey(nowPlaying));
        return index >= 0 && index == rows.Count - 1;
    }

    void Repeat_Click(object sender, RoutedEventArgs e)
    {
        repeatMode = (RepeatMode)(((int)repeatMode + 1) % 3);
        cfg.Repeat = repeatMode.ToString();
        cfg.Save();
        UpdateRepeatButton();
        Status.Text = repeatMode switch
        {
            RepeatMode.All => "Repeat is on: the playlist loops.",
            RepeatMode.One => "Repeating this song.",
            _ => "Repeat is off."
        };
    }

    // ---- resume: reopen where you left off ----
    sealed class SessionState
    {
        public Track? Track { get; set; }
        public long PositionMs { get; set; }
        public List<Track> Queue { get; set; } = new();
    }
    static readonly string SessionPath = Path.Combine(DataFolder, "session.json");
    Track? pendingResume;   // restored song, shown paused until you press play
    long pendingResumeMs;

    void SaveSession()
    {
        try
        {
            var track = pendingResume ?? nowPlaying;
            long position = pendingResume != null ? pendingResumeMs : (track != null ? CurrentPositionMs() : 0);
            File.WriteAllText(SessionPath, JsonSerializer.Serialize(new SessionState { Track = track, PositionMs = position, Queue = queuedTracks.ToList() }));
        }
        catch { }
    }

    void RestoreSession()
    {
        try
        {
            if (!File.Exists(SessionPath)) return;
            var state = JsonSerializer.Deserialize<SessionState>(File.ReadAllText(SessionPath));
            if (state == null) return;
            if (state.Queue.Count > 0) { queuedTracks.AddRange(state.Queue); UpdateQueueButton(); }
            if (state.Track == null) return;

            var t = state.Track;
            pendingResume = t;
            pendingResumeMs = state.PositionMs;
            nowPlaying = t;
            fallbackMs = t.DurationMs;
            // The player stays hidden until you play something: the library fills the window.
            // Your play key or the media controls pick this song up where it stopped.
            media?.SetTrack(t);
            TitleText.Text = t.Title;
            ArtistText.Text = t.Artist;
            ArtScale.ScaleX = ArtScale.ScaleY = 1;
            updating = true;
            Seek.Maximum = t.DurationMs > 0 ? t.DurationMs / 1000.0 : 1;
            Seek.Value = Math.Min(Seek.Maximum, state.PositionMs / 1000.0);
            Cur.Text = Fmt(TimeSpan.FromMilliseconds(state.PositionMs));
            Dur.Text = t.DurationMs > 0 ? Fmt(TimeSpan.FromMilliseconds(t.DurationMs)) : "0:00";
            updating = false;
            SetPlaying(false);
        }
        catch { pendingResume = null; }
    }

    internal Track? MiniTrack => nowPlaying;
    internal bool MiniIsPlaying => playing;
    internal IImage? MiniCover => coverImage;
    internal double MiniProgress => Seek.Maximum > 0 ? Seek.Value / Seek.Maximum : 0;
    internal void MiniTogglePlay() => PlayPause_Click(this, new RoutedEventArgs());
    internal void MiniNext() => Step(1);
    internal void MiniPrevious() => Step(-1);

    async void PlayPause_Click(object s, RoutedEventArgs e)
    {
        if (pendingResume != null)
        {
            // First play after reopening: continue the restored song from where it was.
            var resumeTrack = pendingResume;
            long at = pendingResumeMs;
            await PlayAsync(resumeTrack, at > 3000 ? at : 0);
            return;
        }
        if (nowPlaying == null && List.SelectedItem is not LibraryRow { Track: not null }) return;
        if (nowPlaying == null && List.SelectedItem is LibraryRow row && row.Track != null)
        {
            await PlayAsync(row.Track);
            return;
        }
        bool resume = !playing;
        SetPlaying(resume);
        if (activeSp != null)
        {
            rPlaying = resume; rStamp = DateTime.UtcNow; lastPoll = DateTime.UtcNow;
            var sp = activeSp;
            await Safe(() => resume ? sp.ResumeAsync() : sp.PauseAsync());
        }
        else engine?.SetPaused(!resume);
    }

    void Step(int d, bool crossfade = false)
    {
        // Queued songs take priority on Next, before playlist order or shuffle picks.
        if (d > 0 && queuedTracks.Count > 0)
        {
            if (nowPlaying != null)
            {
                shuffleBackHistory.Add(nowPlaying);
                shuffleForwardHistory.Clear();
            }
            var nextQueued = queuedTracks[0];
            queuedTracks.RemoveAt(0);
                if (showingQueue) RefreshQueueView();
            _ = PlayAsync(nextQueued, crossfade: crossfade);
            return;
        }
        // Navigate playable tracks only. Playlist rows and empty search states must never
        // become navigation targets. Use the actual playing track first, not just the
        // ListBox index, which can be stale after filtering or async provider changes.
        var rows = (showingQueue
                ? (queueReturnPlaylist?.Tracks ?? library).Select(ToRow)
                : List.Items.Cast<object>().OfType<LibraryRow>())
            .Where(row => row.Track != null)
            .ToList();
        if (rows.Count == 0) return;

        int current = nowPlaying == null
            ? -1
            : rows.FindIndex(row => TrackKey(row.Track!) == TrackKey(nowPlaying));
        if (current < 0 && List.SelectedItem is LibraryRow selected && selected.Track != null)
            current = rows.FindIndex(row => TrackKey(row.Track!) == TrackKey(selected.Track));

        int target;
        if (shuffleEnabled && rows.Count > 1)
        {
            // Previous walks backward through the actual shuffle history.
            if (d < 0 && shuffleBackHistory.Count > 0)
            {
                if (nowPlaying != null)
                    shuffleForwardHistory.Add(nowPlaying);

                var previousTrack = shuffleBackHistory[^1];
                shuffleBackHistory.RemoveAt(shuffleBackHistory.Count - 1);
                target = rows.FindIndex(row => TrackKey(row.Track!) == TrackKey(previousTrack));
                if (target < 0)
                {
                    // Queued tracks may not belong to the currently visible playlist.
                    // They are still valid history entries and should play directly.
                    _ = PlayAsync(previousTrack);
                    return;
                }
            }
            // If the user went backward, Next retraces forward before creating a new shuffle pick.
            else if (d > 0 && shuffleForwardHistory.Count > 0)
            {
                if (nowPlaying != null)
                    shuffleBackHistory.Add(nowPlaying);

                var forwardTrack = shuffleForwardHistory[^1];
                shuffleForwardHistory.RemoveAt(shuffleForwardHistory.Count - 1);
                target = rows.FindIndex(row => TrackKey(row.Track!) == TrackKey(forwardTrack));
                if (target < 0)
                {
                    _ = PlayAsync(forwardTrack, crossfade: crossfade);
                    return;
                }
            }
            else if (d > 0)
            {
                if (nowPlaying != null)
                    shuffleBackHistory.Add(nowPlaying);
                shuffleForwardHistory.Clear();

                // Use the pick that was made (and prepared) ahead of time, if still valid.
                int prepared = preparedShuffleKey == null ? -1 : rows.FindIndex(row => TrackKey(row.Track!) == preparedShuffleKey);
                target = prepared >= 0 && prepared != current ? prepared : PickShuffleTarget(rows, current);
                preparedShuffleKey = null;
            }
            else
            {
                // No history yet: choose a different track rather than returning the same one.
                target = current < 0 ? 0 : shuffleRandom.Next(rows.Count - 1);
                if (current >= 0 && target >= current) target++;
            }
        }
        else if (current < 0)
        {
            target = d >= 0 ? 0 : rows.Count - 1;
        }
        else
        {
            target = (current + d % rows.Count + rows.Count) % rows.Count;
        }

        var targetRow = rows[target];
        // Explicitly start playback instead of relying only on ListBox SelectionChanged.
        // This keeps Previous/Next working even if the target row is already selected
        // or the ListBox selection event is suppressed during a UI refresh.
        navigatingTracks = true;
        try { List.SelectedItem = targetRow; }
        finally { navigatingTracks = false; }
        List.ScrollIntoView(targetRow);
        _ = PlayAsync(targetRow.Track!, crossfade: crossfade);
    }
    int PickShuffleTarget(List<LibraryRow> rows, int current)
    {
        if (nowPlaying != null)
        {
            string currentKey = TrackKey(nowPlaying);
            recentShuffleKeys.Remove(currentKey);
            recentShuffleKeys.Add(currentKey);
            if (recentShuffleKeys.Count > 6) recentShuffleKeys.RemoveAt(0);
        }

        var recent = new HashSet<string>(recentShuffleKeys, StringComparer.OrdinalIgnoreCase);
        var candidates = Enumerable.Range(0, rows.Count)
            .Where(i => i != current && !recent.Contains(TrackKey(rows[i].Track!)))
            .ToList();

        // On small playlists, relax the recent-track avoidance rather than getting stuck.
        if (candidates.Count == 0)
            candidates = Enumerable.Range(0, rows.Count).Where(i => i != current).ToList();
        return candidates.Count == 0 ? Math.Max(0, current) : candidates[shuffleRandom.Next(candidates.Count)];
    }

    void Next_Click(object s, RoutedEventArgs e) => Step(1);
    void Prev_Click(object s, RoutedEventArgs e) => Step(-1);

    void Seek_ValueChanged(object s, RangeBaseValueChangedEventArgs e)
    {
        if (updating) return;
        if (pendingResume != null)
        {
            // Restored song not started yet: just move where it will resume from.
            pendingResumeMs = (long)(e.NewValue * 1000);
            Cur.Text = Fmt(TimeSpan.FromMilliseconds(pendingResumeMs));
            return;
        }
        if (activeSp != null)
        {
            rProgress = (int)(e.NewValue * 1000); rStamp = DateTime.UtcNow; lastPoll = DateTime.UtcNow;
            seekDebounce.Stop(); seekDebounce.Start();
        }
        else if (engine != null) engine.TimeMs = (long)(e.NewValue * 1000);
    }

    void Volume_ValueChanged(object s, RangeBaseValueChangedEventArgs e)
    {
        if (engine != null) engine.Volume = e.NewValue;
        if (activeSp != null) { volDebounce.Stop(); volDebounce.Start(); }
    }
}
