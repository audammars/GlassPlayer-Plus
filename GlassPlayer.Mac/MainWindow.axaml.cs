using System.Diagnostics;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace GlassPlayer;

/// <summary>
/// The main window: startup, animation, the search field, dialogs and shortcuts. The rest is in
/// MainWindow.Library / Playback / Sync (mostly the same logic as the Windows app's window) and
/// MainWindow.Fullscreen (lyrics, full screen and music videos).
/// </summary>
public partial class MainWindow : Window
{
    readonly AppSettings cfg = AppSettings.Load();
    AudioEngine? engine;
    long fallbackMs;
    bool importOpen;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    readonly DispatcherTimer seekDebounce = new() { Interval = TimeSpan.FromMilliseconds(300) };
    readonly DispatcherTimer volDebounce = new() { Interval = TimeSpan.FromMilliseconds(300) };
    readonly DispatcherTimer queueToastTimer = new() { Interval = TimeSpan.FromMilliseconds(1800) };
    readonly DispatcherTimer hoverWarmTimer = new() { Interval = TimeSpan.FromMilliseconds(220) };
    readonly SemaphoreSlim playbackGate = new(1, 1);
    int playbackRequestId;
    readonly Dictionary<string, IProvider> providers = new();
    readonly List<Track> library = new();
    readonly List<SavedPlaylist> savedPlaylists = new();
    readonly List<Track> queuedTracks = new();
    readonly Random shuffleRandom = new();
    readonly List<Track> shuffleBackHistory = new();
    readonly List<Track> shuffleForwardHistory = new();
    readonly List<string> recentShuffleKeys = new();
    bool shuffleEnabled, navigatingTracks, showingQueue;
    bool showingPlaylists = true, queueReturnShowingPlaylists = true;
    SavedPlaylist? currentPlaylist, queueReturnPlaylist, editingPlaylist;
    static readonly string DataFolder = AppPaths.Local;
    static readonly string LibraryPath = Path.Combine(DataFolder, "library.json");
    static readonly string PlaylistsPath = Path.Combine(DataFolder, "playlists.json");
    static readonly string LibraryPlaylistUiPath = Path.Combine(DataFolder, "library-playlist-ui.json");
    string libraryDisplayName = "My Library", libraryArtwork = "";
    bool libraryHidden, editingLibraryPlaylist;
    string? editorArtworkPath;
    IProvider? provider;
    Spotify? spotify;
    bool updating, playing, advanced, polling, settingsOpen, searchOpen, playlistEditorOpen, seekDragging, loaded;
    Track? hoverTrack;

    // Spotify remote state: non-null while a Spotify track is the one playing
    Spotify? activeSp;
    Track? nowPlaying;
    int rProgress, rDuration;
    DateTime rStamp, lastPoll, playStart;
    bool rPlaying;
    IImage? coverImage;

    ScaleTransform SheetScale => (ScaleTransform)Sheet.RenderTransform!;
    ScaleTransform ImportScale => (ScaleTransform)ImportCard.RenderTransform!;
    ScaleTransform PlaylistEditorScale => (ScaleTransform)PlaylistEditorCard.RenderTransform!;
    ScaleTransform ProviderSelectorScale => (ScaleTransform)ProviderSelector.RenderTransform!;
    ScaleTransform ArtScale => (ScaleTransform)ArtBox.RenderTransform!;
    ScaleTransform LyricsScale => (ScaleTransform)LyricsView.RenderTransform!;
    ScaleTransform ToastScale => (ScaleTransform)((TransformGroup)QueueToast.RenderTransform!).Children[0];
    TranslateTransform ToastShift => (TranslateTransform)((TransformGroup)QueueToast.RenderTransform!).Children[1];
    TranslateTransform ProviderIndicatorShift => (TranslateTransform)ProviderIndicator.RenderTransform!;
    TranslateTransform StageLift => (TranslateTransform)Stage.RenderTransform!;
    TranslateTransform NowPlayingShift => (TranslateTransform)NowPlayingStack.RenderTransform!;

    public MainWindow()
    {
        InitializeComponent();
        // On a Mac the system's window buttons sit top-left; on Windows (development only) top-right.
        if (!OperatingSystem.IsMacOS()) SettingsBtn.Margin = new Thickness(0, 0, 150, 0);
        SetLibraryWide(true); // nothing playing yet: the library uses the whole window
        queueToastTimer.Tick += (_, _) =>
        {
            queueToastTimer.Stop();
            Anim(QueueToast, OpacityProperty, 0, 260, () => QueueToast.IsVisible = false);
            Anim(ToastShift, TranslateTransform.YProperty, 10, 300);
        };

        LoadLibrary();
        LoadPlaylists();
        LoadFollowedArtists();
        LoadLibraryPlaylistPreferences();
        foreach (IProvider p in new IProvider[] { new YouTubeMusic(), new SoundCloud(), new Spotify(), new LocalFiles() })
            providers[p.Name] = p;
        spotify = (Spotify)providers["Spotify"];
        Spotify.AutoLaunch = cfg.LaunchSpotify;
        scAccount = new SoundCloudAccount((SoundCloud)providers["SoundCloud"]);
        preloader = new Preloader(providers);
        ShowPlaylists();
        UpdateQueueButton();
        _ = Task.Run(Cache.Cleanup);

        AutoplayToggle.IsChecked = cfg.Autoplay;
        LaunchToggle.IsChecked = cfg.LaunchSpotify;
        VolumeToggle.IsChecked = cfg.RememberVolume;
        GlowToggle.IsChecked = cfg.AmbientGlow;
        AutoSyncToggle.IsChecked = cfg.AutoSync;
        ResumeToggle.IsChecked = cfg.ResumeSession;
        VideosToggle.IsChecked = cfg.FullscreenVideos;
        AutoHideToggle.IsChecked = cfg.FullscreenAutoHide;
        MusicVideo.MaxHeight = cfg.VideoQuality >= 720 ? 720 : 480;
        (MusicVideo.MaxHeight >= 720 ? Quality720 : Quality480).IsChecked = true;
        (cfg.CrossfadeSeconds switch { >= 12 => Crossfade12, >= 9 => Crossfade9, >= 6 => Crossfade6, >= 3 => Crossfade3, _ => Crossfade0 }).IsChecked = true;
        var version = typeof(MainWindow).Assembly.GetName().Version;
        AboutVersion.Text = SettingsVersion.Text = $"GlassPlayer+ v{version?.ToString(3)} for Mac";
        if (!cfg.AmbientGlow) Ambient.Opacity = 0;
        if (cfg.RememberVolume) Volume.Value = cfg.Volume;
        (cfg.LastProvider == "Spotify" ? SpotifyBtn : SoundCloudBtn).IsChecked = true;

        StartEngine();
        if (OperatingSystem.IsMacOS())
        {
            try
            {
                media = new MacMedia();
                media.Play += () => { if (!playing) PlayPause_Click(this, new RoutedEventArgs()); };
                media.Pause += () => { if (playing) PlayPause_Click(this, new RoutedEventArgs()); };
                media.Toggle += () => PlayPause_Click(this, new RoutedEventArgs());
                media.Next += () => Step(1);
                media.Previous += () => Step(-1);
                media.SeekRequested += at => { if (Seek.Maximum > 0) Seek.Value = Math.Min(Seek.Maximum, at.TotalSeconds); };
            }
            catch (Exception ex) { AudioEngine.Log("Media keys unavailable: " + ex.Message); media = null; }
        }

        repeatMode = Enum.TryParse<RepeatMode>(cfg.Repeat, out var savedRepeat) ? savedRepeat : RepeatMode.Off;
        UpdateRepeatButton();
        if (cfg.ResumeSession) RestoreSession();

        Seek.AddHandler(PointerPressedEvent, (_, _) => seekDragging = true, RoutingStrategies.Tunnel, true);
        Seek.AddHandler(PointerReleasedEvent, (_, _) => seekDragging = false, RoutingStrategies.Bubble | RoutingStrategies.Tunnel, true);
        Seek.AddHandler(PointerCaptureLostEvent, (_, _) => seekDragging = false, RoutingStrategies.Bubble, true);
        seekDebounce.Tick += async (_, _) => { seekDebounce.Stop(); await Safe(() => activeSp?.SeekAsync((int)(Seek.Value * 1000)) ?? Task.CompletedTask); };
        volDebounce.Tick += async (_, _) => { volDebounce.Stop(); await Safe(() => activeSp?.VolumeAsync((int)(Volume.Value * 100)) ?? Task.CompletedTask); };
        timer.Tick += async (_, _) => await TickAsync();
        timer.Start();
        AddHandler(KeyDownEvent, Shortcuts, RoutingStrategies.Tunnel);

        Opened += (_, _) =>
        {
            if (loaded) return; // also raised when coming back from the mini player
            loaded = true;
            Anim(Root, OpacityProperty, 1, 300);
            Dispatcher.UIThread.Post(() => MoveProviderIndicator(false), DispatcherPriority.Loaded);
            if (Program.SelfTestFolder is { } folder) { _ = new SelfTest(this, folder).RunAsync(); return; }
            WarmUpServices();
            if (!cfg.AutoSync) return;
            if (spotify is { SignedIn: true } && !SpotifyCoolingDown()) _ = SyncPlaylistsAsync(false);
            if (scAccount is { SignedIn: true }) _ = SyncSoundCloudAsync(false);
        };
    }

    async Task TickAsync()
    {
        if (activeSp != null) { await RemoteTickAsync(activeSp); return; }
        if (engine == null || pendingResume != null) return; // restored song: keep showing its saved position
        long len = engine.LengthMs > 0 ? engine.LengthMs : fallbackMs;
        if (len <= 0) return;
        long pos = Math.Max(0, engine.TimeMs);
        media?.SetTimeline(pos, len);
        ShowPosition(pos, len);
        MaybeStartCrossfade(pos, len);
    }

    void ShowPosition(long pos, long len)
    {
        updating = true;
        Seek.Maximum = len / 1000.0;
        if (!seekDragging) Seek.Value = pos / 1000.0;
        Cur.Text = Fmt(TimeSpan.FromMilliseconds(pos));
        Dur.Text = Fmt(TimeSpan.FromMilliseconds(len));
        updating = false;
    }

    // Spotify progress: ask about every 1.5 s and fill in between.
    async Task RemoteTickAsync(Spotify sp)
    {
        var now = DateTime.UtcNow;
        if (!polling && (now - lastPoll).TotalMilliseconds > 1500)
        {
            polling = true; lastPoll = now;
            try
            {
                if (await sp.StateAsync() is { } st && ReferenceEquals(activeSp, sp) && (st.Uri == nowPlaying?.OpenUri || (DateTime.UtcNow - playStart).TotalSeconds > 3))
                {
                    rPlaying = st.Playing; rProgress = st.Progress; rDuration = st.Duration; rStamp = DateTime.UtcNow;
                    SetPlaying(st.Playing);
                }
            }
            catch (Exception ex) { Status.Text = ex.Message; }
            polling = false;
        }
        if (rDuration <= 0 || !ReferenceEquals(activeSp, sp)) return;
        int pos = rPlaying ? Math.Min(rProgress + (int)(DateTime.UtcNow - rStamp).TotalMilliseconds, rDuration) : rProgress;
        ShowPosition(pos, rDuration);
        media?.SetTimeline(pos, rDuration);
        if (rPlaying && pos >= rDuration - 1500 && !advanced) { advanced = true; OnTrackFinished(); }
    }

    protected override void OnClosed(EventArgs e)
    {
        if (Program.SelfTestFolder == null)
        {
            cfg.Volume = Volume.Value;
            cfg.Save();
            SaveLibrary();
            SaveSession();
        }
        base.OnClosed(e);
        Environment.Exit(Environment.ExitCode); // no background audio left behind
    }

    static string Fmt(TimeSpan t) => $"{(int)t.TotalMinutes}:{t.Seconds:00}";
    Geometry Ic(string key) => App.Icon(key);
    static void SetOn(Button b, bool on) => b.Classes.Set("on", on);

    async Task Safe(Func<Task> action)
    {
        try { await action(); } catch (Exception ex) { Status.Text = ex.Message; }
    }

    void StartEngine()
    {
        engine = new AudioEngine(Volume.Value);
        engine.Ended += () =>
        {
            if (activeSp != null) return;
            // A stream that "ends" at once never really played (very short files aside).
            if ((DateTime.UtcNow - playStart).TotalSeconds < 3 && fallbackMs is 0 or > 5000) { Status.Text = "Couldn't play this track. Try another one."; SetPlaying(false); return; }
            OnTrackFinished();
        };
        engine.Failed += async msg =>
        {
            SetPlaying(false);
            if (!await RetryAsDownloadAsync()) Status.Text = msg;
        };
    }

    void WarmUpServices()
    {
        hoverWarmTimer.Tick += (_, _) => { hoverWarmTimer.Stop(); Warm(hoverTrack, keep: false); };
        if (spotify != null && Environment.GetEnvironmentVariable("GLASSPLAYER_TEST_FREE_SPOTIFY") == "1") spotify.Premium = false;
        _ = Task.Run(async () =>
        {
            try { await Dlp.EnsureAsync(); } catch { }
            try { await ((SoundCloud)providers["SoundCloud"]).ClientIdAsync(); } catch { }
        });
        Dispatcher.UIThread.Post(async () =>
        {
            if (spotify is { SignedIn: true }) { try { await spotify.CheckPremiumAsync(); } catch { } }
            Warm(pendingResume, keep: true);
        });
    }

    // ---- animation ----
    static readonly Easing FadeEase = new CubicEaseOut(), MoveEase = new QuinticEaseOut(), Spring = new BackEaseOut();
    sealed class Tween { public AvaloniaObject Target = null!; public AvaloniaProperty Prop = null!; public double From, To, Ms; public Easing Ease = null!; public Action? Done; public long Start; }
    static readonly List<Tween> tweens = new();
    static readonly DispatcherTimer tweenTimer = MakeTweenTimer();
    static DispatcherTimer MakeTweenTimer()
    {
        var t = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(8) };
        t.Tick += (_, _) =>
        {
            foreach (var w in tweens.ToArray())
            {
                double k = Math.Clamp(Stopwatch.GetElapsedTime(w.Start).TotalMilliseconds / w.Ms, 0, 1);
                w.Target.SetValue(w.Prop, w.From + (w.To - w.From) * w.Ease.Ease(k));
                if (k >= 1 && tweens.Remove(w)) w.Done?.Invoke();
            }
            if (tweens.Count == 0) t.Stop();
        };
        return t;
    }

    /// <summary>Glides a number (opacity, scale, position) to a new value; a newer call replaces an older one.</summary>
    static void Anim(AvaloniaObject target, AvaloniaProperty prop, double to, int ms = 350, Action? done = null, double? from = null, Easing? ease = null)
    {
        Still(target, prop);
        double start = from ?? (double)target.GetValue(prop)!;
        if (double.IsNaN(start)) start = to;
        target.SetValue(prop, start);
        tweens.Add(new Tween { Target = target, Prop = prop, From = start, To = to, Ms = ms, Done = done, Ease = ease ?? (prop == OpacityProperty ? FadeEase : MoveEase), Start = Stopwatch.GetTimestamp() });
        tweenTimer.Start();
    }

    static void Still(AvaloniaObject target, AvaloniaProperty prop) => tweens.RemoveAll(w => ReferenceEquals(w.Target, target) && w.Prop == prop);
    static void Fade(Control el, double from, double to, int ms) => Anim(el, OpacityProperty, to, ms, from: from);

    void AnimateListIn()
    {
        if (!loaded || quietListRefresh) return;
        Fade(List, 0, 1, 240);
        Anim((TranslateTransform)List.RenderTransform!, TranslateTransform.YProperty, 0, 380, from: 12);
    }

    void ListToTop() => SetListOffset(0);
    double ListOffset => List.Scroll?.Offset.Y ?? 0;
    void SetListOffset(double y) { if (List.Scroll != null) List.Scroll.Offset = new Vector(0, y); }

    // ---- library fills the window until the first song plays ----
    void SetLibraryWide(bool wide)
    {
        foreach (var el in new Control[] { LibraryGlass, LibraryPanel })
        {
            Still(el, WidthProperty);
            el.Width = double.NaN;
            el.HorizontalAlignment = HorizontalAlignment.Stretch;
            Grid.SetColumnSpan(el, wide ? 3 : 1);
        }
    }

    void RevealPlayer()
    {
        double from = LibraryPanel.Bounds.Width, to = MainGrid.ColumnDefinitions[0].Width.Value;
        PlayerPanel.IsVisible = true;
        var shift = new TranslateTransform(48, 0);
        PlayerPanel.RenderTransform = shift;
        if (Grid.GetColumnSpan(LibraryPanel) > 1 && from > to + 1)
            foreach (var el in new Control[] { LibraryGlass, LibraryPanel })
            {
                el.HorizontalAlignment = HorizontalAlignment.Left;
                Anim(el, WidthProperty, to, 560, ReferenceEquals(el, LibraryPanel) ? () => SetLibraryWide(false) : null, from: from);
            }
        else SetLibraryWide(false);
        Fade(PlayerPanel, 0, 1, 460);
        Anim(shift, TranslateTransform.XProperty, 0, 620);
    }

    // ---- artwork ----
    void SetCover(Bitmap? image)
    {
        coverImage = image;
        ArtBox.Background = image == null ? new SolidColorBrush(Color.FromArgb(0x14, 255, 255, 255)) : new ImageBrush(image) { Stretch = Stretch.UniformToFill };
    }

    async Task LoadPlayerArtworkAsync(Track track, int requestId)
    {
        if (string.IsNullOrWhiteSpace(track.Art)) { AmbientArtwork.Source = FsArt.Source = null; return; }
        try
        {
            var bytes = await ArtImage.BytesAsync(track.Art);
            var (bitmap, accent) = await Task.Run(() => (Bitmap.DecodeToWidth(new MemoryStream(bytes), 640), AccentFrom(bytes)));
            // Rapid skips must never let an older request paint over the current track.
            if (requestId != Volatile.Read(ref playbackRequestId) || !ReferenceEquals(nowPlaying, track)) return;
            SetCover(bitmap);
            Fade(ArtBox, 0, 1, 280);
            AmbientArtwork.Source = bitmap;
            FsArt.Source = bitmap;
            Fade(AmbientArtwork, 0, .28, 600);
            lyricsAccent = accent;
            if (!fullscreen) LyricsView.Background = new SolidColorBrush(accent);
        }
        catch (Exception ex) { AudioEngine.Log($"Cover failed for '{track.Title}': {ex.Message}"); }
    }

    // ---- SoundCloud / Spotify switch ----
    bool providerSelectorShown = true;

    void Provider_Checked(object? s, RoutedEventArgs e)
    {
        if (s is not RadioButton { IsChecked: true, Tag: string name } || !providers.TryGetValue(name, out var p)) return;
        provider = p;
        if (cfg.LastProvider != name) { cfg.LastProvider = name; cfg.Save(); }
        MoveProviderIndicator(loaded);
        if (currentPlaylist == null && !showingQueue) SearchBox.PlaceholderText = ProviderSearchHint;
        if (showingPlaylists && currentPlaylist == null && !showingQueue && !(searchOpen && !string.IsNullOrWhiteSpace(SearchBox.Text)))
            RenderPlaylistRows();
    }

    void ProviderPills_SizeChanged(object? sender, SizeChangedEventArgs e) => MoveProviderIndicator(false);

    void MoveProviderIndicator(bool animate)
    {
        var btn = SpotifyBtn.IsChecked == true ? SpotifyBtn : SoundCloudBtn;
        if (btn.Bounds.Width <= 0) return;
        ProviderIndicator.Height = btn.Bounds.Height;
        Anim(ProviderIndicatorShift, TranslateTransform.XProperty, btn.Bounds.X, animate ? 420 : 1);
        Anim(ProviderIndicator, WidthProperty, btn.Bounds.Width, animate ? 420 : 1);
    }

    void UpdateProviderSelector()
    {
        bool show = !showingQueue && currentPlaylist == null;
        if (show == providerSelectorShown) return;
        providerSelectorShown = show;
        ProviderSelector.IsHitTestVisible = show;
        Anim(ProviderSelector, OpacityProperty, show ? 1 : 0, show ? 240 : 180);
        Anim(ProviderSelectorScale, ScaleTransform.ScaleXProperty, show ? 1 : .92, 320);
        Anim(ProviderSelectorScale, ScaleTransform.ScaleYProperty, show ? 1 : .92, 320);
    }

    // ---- search field: the round button grows into it ----
    void SearchHost_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (!searchOpen) return;
        Still(SearchPill, WidthProperty);
        SearchPill.Width = Math.Max(32, SearchHost.Bounds.Width);
    }

    void SearchClose_Click(object? sender, RoutedEventArgs e) => ToggleSearch(false);

    void ToggleSearch(bool open)
    {
        searchOpen = open;
        Anim(SearchPill, WidthProperty, open ? Math.Max(32, SearchHost.Bounds.Width) : 32, open ? 440 : 320);
        foreach (var el in new Control[] { SearchBox, SearchCloseBtn })
        {
            el.IsVisible = open;
            if (open) Fade(el, 0, 1, 350); else Still(el, OpacityProperty);
        }
        if (open) Dispatcher.UIThread.Post(() => { SearchBox.Focus(); SearchBox.SelectAll(); }, DispatcherPriority.Input);
        else if (!string.IsNullOrEmpty(SearchBox.Text))
        {
            SearchBox.Text = "";
            if (currentPlaylist != null && !showingQueue) FilterCurrentPlaylist();
        }
    }

    // ---- list actions ----
    void QueueAdd_Click(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { DataContext: LibraryRow { Track: { } track } }) return;
        if (showingQueue)
        {
            queuedTracks.Remove(track);
            RefreshQueueView();
            Status.Text = "Removed from queue.";
        }
        else QueueTrack(track, playNext: heldKeys.HasFlag(KeyModifiers.Meta) || heldKeys.HasFlag(KeyModifiers.Control));
    }

    KeyModifiers heldKeys;
    protected override void OnPointerMoved(PointerEventArgs e) { heldKeys = e.KeyModifiers; base.OnPointerMoved(e); }
    protected override void OnKeyUp(KeyEventArgs e) { heldKeys = e.KeyModifiers; base.OnKeyUp(e); }

    // Resting on a song for a moment gets it ready, so clicking it starts instantly.
    void List_PointerMoved(object? sender, PointerEventArgs e)
    {
        var t = ((e.Source as StyledElement)?.DataContext as LibraryRow)?.Track;
        if (ReferenceEquals(t, hoverTrack)) return;
        hoverTrack = t;
        hoverWarmTimer.Stop();
        if (t != null) hoverWarmTimer.Start();
    }

    void ShowQueueToast(string message)
    {
        QueueToastText.Text = message;
        queueToastTimer.Stop();
        QueueToast.IsVisible = true;
        Fade(QueueToast, 0, 1, 200);
        Anim(ToastShift, TranslateTransform.YProperty, 0, 460, from: 18, ease: Spring);
        Anim(ToastScale, ScaleTransform.ScaleXProperty, 1, 460, from: .9, ease: Spring);
        Anim(ToastScale, ScaleTransform.ScaleYProperty, 1, 460, from: .9, ease: Spring);
        queueToastTimer.Start();
    }

    void UpdateRepeatButton()
    {
        RepeatBtn.Content = Ic(repeatMode == RepeatMode.One ? "IcRepeatOne" : "IcRepeat");
        SetOn(RepeatBtn, repeatMode != RepeatMode.Off);
        ToolTip.SetTip(RepeatBtn, repeatMode switch { RepeatMode.All => "Repeat all (R)", RepeatMode.One => "Repeat this song (R)", _ => "Repeat is off (R)" });
    }

    void Shuffle_Click(object? s, RoutedEventArgs e)
    {
        shuffleEnabled = !shuffleEnabled;
        SetOn(ShuffleBtn, shuffleEnabled);
        Status.Text = shuffleEnabled ? "Shuffle is on." : "Shuffle is off.";
        ToolTip.SetTip(ShuffleBtn, Status.Text.TrimEnd('.') + " (⌘S)");
    }

    bool quietListRefresh;

    void RefreshViewAfterSync()
    {
        // A background sync must not yank you around: same place, same filter.
        if (showingQueue) return;
        double offset = ListOffset;
        if (currentPlaylist != null)
        {
            if (!savedPlaylists.Contains(currentPlaylist))
                currentPlaylist = savedPlaylists.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.SpotifyId) && p.SpotifyId == currentPlaylist.SpotifyId) ?? currentPlaylist;
            FilterCurrentPlaylist();
        }
        else if (showingPlaylists && !(searchOpen && !string.IsNullOrEmpty(SearchBox.Text)))
        {
            quietListRefresh = true;
            try { ShowPlaylists(); } finally { quietListRefresh = false; }
        }
        else return;
        Dispatcher.UIThread.Post(() => SetListOffset(offset), DispatcherPriority.Loaded);
    }

    // ---- questions ----
    TaskCompletionSource<int>? confirm;

    /// <summary>Asks a question over the window; returns the button's index, or -1 for Escape.</summary>
    async Task<int> AskAsync(string title, string text, params string[] buttons)
    {
        confirm?.TrySetResult(-1);
        var answer = confirm = new TaskCompletionSource<int>();
        ConfirmTitle.Text = title;
        ConfirmText.Text = text;
        ConfirmButtons.Children.Clear();
        for (int i = 0; i < buttons.Length; i++)
        {
            int index = i;
            var b = new Button { Content = buttons[i] };
            b.Classes.Add("Action");
            b.Click += (_, _) => answer.TrySetResult(index);
            ConfirmButtons.Children.Add(b);
        }
        ConfirmOverlay.IsVisible = true;
        int picked = await answer.Task;
        if (ReferenceEquals(confirm, answer)) { ConfirmOverlay.IsVisible = false; confirm = null; }
        return picked;
    }

    async void PlaylistEditorDelete_Click(object? sender, RoutedEventArgs e)
    {
        if (editingPlaylist is not { } deleting) return;
        if (editingLibraryPlaylist)
        {
            if (await AskAsync($"Remove '{libraryDisplayName}'?", "This is the built-in list of every saved song. Your other playlists and their songs aren't affected.", "Cancel", "Remove") != 1) return;
            libraryHidden = true;
            SaveLibraryPlaylistPreferences();
            TogglePlaylistEditor(false);
            ShowPlaylists();
            Status.Text = $"Removed '{libraryDisplayName}' from your playlists.";
            return;
        }
        if (await AskAsync($"Delete '{deleting.Name}'?", "The playlist will be removed from GlassPlayer+, but its songs stay in My Library.", "Cancel", "Delete") != 1) return;
        savedPlaylists.Remove(deleting);
        SavePlaylists();
        TogglePlaylistEditor(false);
        ShowPlaylists();
        Status.Text = $"Deleted playlist '{deleting.Name}'. Songs remain in My Library.";
    }

    async void SoundCloudAction_Click(object? s, RoutedEventArgs e)
    {
        if (scAccount == null) return;
        if (scAccount.SignedIn)
        {
            var imported = savedPlaylists.Where(p => !string.IsNullOrWhiteSpace(p.SoundCloudId)).ToList();
            int answer = imported.Count == 0 ? 1 : await AskAsync("Sign out of SoundCloud",
                $"Also remove the {imported.Count} playlist{(imported.Count == 1 ? "" : "s")} imported from your SoundCloud account?", "Cancel", "Keep them", "Remove them");
            if (answer <= 0) return;
            scAccount.SignOut();
            if (answer == 2)
            {
                foreach (var p in imported) savedPlaylists.Remove(p);
                SavePlaylists();
                ShowPlaylists();
            }
            await RefreshAccountsAsync();
            return;
        }
        var token = await new SoundCloudLoginWindow().ShowDialog<string?>(this);
        if (string.IsNullOrWhiteSpace(token)) return;
        scAccount.SetToken(token);
        await RefreshAccountsAsync();
        await SyncSoundCloudAsync(showStatus: true);
    }

    // ---- files ----
    void ToggleImport(bool open)
    {
        importOpen = open;
        if (open)
        {
            ImportOverlay.IsVisible = true;
            ImportStatus.Text = "";
            Anim(ImportCard, OpacityProperty, 1, 300);
            Anim(ImportScale, ScaleTransform.ScaleXProperty, 1, 380);
            Anim(ImportScale, ScaleTransform.ScaleYProperty, 1, 380);
            ImportBox.Focus();
        }
        else
        {
            Anim(ImportCard, OpacityProperty, 0, 200);
            Anim(ImportScale, ScaleTransform.ScaleXProperty, .94, 220);
            Anim(ImportScale, ScaleTransform.ScaleYProperty, .94, 220, () => { if (!importOpen) ImportOverlay.IsVisible = false; });
        }
    }

    async void ImportFiles_Click(object? s, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose songs", AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType("Audio files") { Patterns = ["*.mp3", "*.m4a", "*.aac", "*.wav", "*.flac", "*.ogg", "*.opus", "*.wma", "*.aiff"], AppleUniformTypeIdentifiers = ["public.audio"] }, FilePickerFileTypes.All]
        });
        var tracks = files.Select(f => f.TryGetLocalPath()).OfType<string>().Select(LocalFiles.ToTrack).ToList();
        if (tracks.Count == 0) return;
        AddToLibrary(tracks);
        if (libraryHidden) { libraryHidden = false; SaveLibraryPlaylistPreferences(); }
        ShowPlaylists();
        Status.Text = $"Added {tracks.Count:N0} file{(tracks.Count == 1 ? "" : "s")} • My Library has {library.Count:N0} songs";
        ToggleImport(false);
    }

    void LoadPlaylistEditorPreview(SavedPlaylist playlist, string? customPath)
        => PlaylistEditorPreview.Url = customPath != null && File.Exists(customPath) ? customPath : playlist.Tracks.FirstOrDefault()?.Art;

    async void PlaylistEditorChooseCover_Click(object? sender, RoutedEventArgs e)
    {
        if (editingPlaylist == null) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Choose playlist cover", FileTypeFilter = [FilePickerFileTypes.ImageAll] });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path || editingPlaylist == null) return;
        editorArtworkPath = path;
        LoadPlaylistEditorPreview(editingPlaylist, path);
        PlaylistEditorCoverStatus.Text = Path.GetFileName(path);
        PlaylistEditorStatus.Text = "Cover selected. Save changes to apply it.";
    }

    static void OpenOutside(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); } catch { }
    }
    void OpenDataFolder_Click(object? sender, RoutedEventArgs e) { Directory.CreateDirectory(DataFolder); OpenOutside(DataFolder); }
    void OpenLink_Click(object? sender, RoutedEventArgs e) { if (sender is Button { Tag: string url } && url.StartsWith("https://")) OpenOutside(url); }

    void SetAvatar(string? url, string initial)
    {
        AvatarImage.Url = url;
        AvatarInitial.Text = initial;
        AvatarInitial.IsVisible = url == null;
    }

    // ---- settings sheet navigation ----
    DateTime settingsNavLockUntil;
    double SectionTop(string name) => this.FindControl<Control>(name) is { } c ? c.Bounds.Y + SettingsSections.Margin.Top : 0;

    void SettingsNav_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { CommandParameter: string name }) return;
        settingsNavLockUntil = DateTime.UtcNow.AddMilliseconds(700);
        double max = Math.Max(0, SettingsScroll.Extent.Height - SettingsScroll.Viewport.Height);
        settingsGlide.From = SettingsScroll.Offset.Y;
        settingsGlide.Changed = y => SettingsScroll.Offset = new Vector(0, y);
        settingsGlide.To(Math.Clamp(SectionTop(name) - 18, 0, max), 420);
    }

    readonly Glide settingsGlide = new(), lyricsGlide = new();

    /// <summary>A number that can be animated without belonging to a control (scroll positions).</summary>
    sealed class Glide : AvaloniaObject
    {
        static readonly StyledProperty<double> ValueProperty = AvaloniaProperty.Register<Glide, double>("Value");
        public double From;
        public Action<double>? Changed;
        public void To(double target, int ms) => Anim(this, ValueProperty, target, ms, from: From, ease: FadeEase);
        public void Stop() => Still(this, ValueProperty);
        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);
            if (change.Property == ValueProperty) { From = change.GetNewValue<double>(); Changed?.Invoke(From); }
        }
    }

    void SettingsScroll_ScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (DateTime.UtcNow < settingsNavLockUntil) return;
        var items = SettingsNav.Children.OfType<RadioButton>().ToList();
        double y = SettingsScroll.Offset.Y;
        bool bottom = y > 0 && y >= SettingsScroll.Extent.Height - SettingsScroll.Viewport.Height - 2;
        var here = bottom ? items[^1] : items.LastOrDefault(n => SectionTop((string)n.CommandParameter!) - 60 <= y);
        if (here != null) here.IsChecked = true;
    }

    // ---- window ----
    void DragStrip_Pressed(object? sender, PointerPressedEventArgs e)
    {
        if (fullscreen || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2) WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        else BeginMoveDrag(e);
    }

    void Shortcuts(object? sender, KeyEventArgs e)
    {
        heldKeys = e.KeyModifiers;
        if (e.Key == Key.Escape)
        {
            if (confirm != null) confirm.TrySetResult(-1);
            else if (playlistEditorOpen) TogglePlaylistEditor(false);
            else if (importOpen) ToggleImport(false);
            else if (settingsOpen) ToggleSettings(false);
            else if (lyricsOpen) ToggleLyrics(false);
            else if (fullscreen) SetFullscreen(false);
            else if (searchOpen) ToggleSearch(false);
            else return;
            e.Handled = true;
            return;
        }
        if (FocusManager?.GetFocusedElement() is TextBox) return; // don't steal typing
        bool cmd = e.KeyModifiers is KeyModifiers.Meta or KeyModifiers.Control, plain = e.KeyModifiers == KeyModifiers.None, open = PlayerPanel.IsVisible;
        Action? action = e.Key switch
        {
            Key.Space when plain && nowPlaying != null => () => PlayPause_Click(this, new RoutedEventArgs()),
            Key.Left when cmd => () => Step(-1),
            Key.Right when cmd => () => Step(1),
            Key.S when cmd => () => Shuffle_Click(this, new RoutedEventArgs()),
            Key.OemComma when cmd => () => ToggleSettings(!settingsOpen),
            Key.L when plain && open => () => ToggleLyrics(!lyricsOpen),
            Key.R when plain && open => () => Repeat_Click(this, new RoutedEventArgs()),
            Key.M when plain && open => EnterMiniPlayer,
            Key.F when plain && open => () => SetFullscreen(!fullscreen),
            Key.F11 when open => () => SetFullscreen(!fullscreen),
            _ => null
        };
        if (action == null) return;
        e.Handled = true;
        action();
    }

    // ---- mini player ----
    MiniPlayerWindow? mini;
    void Mini_Click(object? sender, RoutedEventArgs e) => EnterMiniPlayer();
    void EnterMiniPlayer()
    {
        if (mini != null) return;
        if (fullscreen) SetFullscreen(false);
        mini = new MiniPlayerWindow(this);
        mini.Closed += (_, _) => { mini = null; Show(); Activate(); };
        mini.Show();
        Hide();
    }
}
