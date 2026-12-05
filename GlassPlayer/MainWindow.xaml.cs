using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Linq;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;

namespace GlassPlayer;

public sealed class SavedPlaylist
{
    public string Name { get; set; } = "Imported playlist";
    public string SpotifyId { get; set; } = "";
    // Spotify's version stamp from the last sync: unchanged = nothing to download.
    public string SpotifySnapshot { get; set; } = "";
    // Brought in automatically from your Spotify library (removed again if you unfollow it there).
    // Playlists imported from a pasted link stay false and are never removed by sync.
    public bool SpotifyAuto { get; set; }
    // Set for playlists imported from your SoundCloud account ("likes" = your Likes).
    public string SoundCloudId { get; set; } = "";
    // Optional user-selected local image path. Empty means use the first track's art.
    public string Artwork { get; set; } = "";
    public List<Track> Tracks { get; set; } = new();
}

public sealed class LibraryRow
{
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string? Art { get; set; }
    public string DurationText { get; set; } = "";
    public Track? Track { get; set; }
    public SavedPlaylist? Playlist { get; set; }
    public bool IsEditablePlaylist { get; set; }
    public bool IsLibraryPlaylist { get; set; }
    public bool IsQueued { get; set; }
    public bool IsArtistsEntry { get; set; }   // the "Followed artists" row on the Spotify home
    public string? ArtistId { get; set; }      // a followed artist (opens their top songs)
}

public sealed record FollowedArtist(string Id, string Name, string? Image);

public sealed class LibraryPlaylistPreferences
{
    public string Name { get; set; } = "My Library";
    public string Artwork { get; set; } = "";
    // "Deleting" the built-in library only hides its row: the songs are still used by the
    // queue and re-added by every Spotify sync, so wiping them would just bring it back.
    public bool Hidden { get; set; }
}

public partial class MainWindow : Window
{
    static readonly HttpClient ArtHttp = new() { Timeout = TimeSpan.FromSeconds(8) };
    static readonly object ArtCacheLock = new();
    static readonly Dictionary<string, ImageSource> ArtCache = new(StringComparer.OrdinalIgnoreCase);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [StructLayout(LayoutKind.Sequential)] struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct MonitorInfo { public int Size; public NativeRect Monitor; public NativeRect Work; public uint Flags; }

    readonly AppSettings cfg = AppSettings.Load();
    AudioEngine? engine;
    long fallbackMs;
    bool importOpen;
    readonly DispatcherTimer timer = new(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(250) };
    readonly DispatcherTimer seekDebounce = new() { Interval = TimeSpan.FromMilliseconds(300) };
    readonly DispatcherTimer volDebounce = new() { Interval = TimeSpan.FromMilliseconds(300) };
    readonly DispatcherTimer queueToastTimer = new() { Interval = TimeSpan.FromMilliseconds(1800) };
    readonly DispatcherTimer listScrollFadeTimer = new() { Interval = TimeSpan.FromMilliseconds(750) };
    readonly SemaphoreSlim playbackGate = new(1, 1);
    int playbackRequestId;
    readonly Dictionary<string, IProvider> providers = new();
    readonly List<Track> library = new();
    readonly List<SavedPlaylist> savedPlaylists = new();
    readonly List<Track> queuedTracks = new();
    readonly Random shuffleRandom = new();
    // Shuffle navigation history: Previous retraces listening order instead of rerolling.
    readonly List<Track> shuffleBackHistory = new();
    readonly List<Track> shuffleForwardHistory = new();
    readonly List<string> recentShuffleKeys = new();
    bool shuffleEnabled;
    bool navigatingTracks;
    bool showingPlaylists = true;
    bool showingQueue;
    bool queueReturnShowingPlaylists = true;
    SavedPlaylist? currentPlaylist;
    SavedPlaylist? queueReturnPlaylist;
    static readonly string DataFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlassPlayer");
    static readonly string LibraryPath = Path.Combine(DataFolder, "library.json");
    static readonly string PlaylistsPath = Path.Combine(DataFolder, "playlists.json");
    static readonly string LibraryPlaylistUiPath = Path.Combine(DataFolder, "library-playlist-ui.json");
    string libraryDisplayName = "My Library";
    bool libraryHidden;
    string libraryArtwork = "";
    IProvider? provider;
    Spotify? spotify;
    bool updating, playing, advanced, polling, settingsOpen, searchOpen, playlistEditorOpen;
    SavedPlaylist? editingPlaylist;
    bool editingLibraryPlaylist;
    string? editorArtworkPath;
    bool suppressPlaylistOpenOnce;
    bool ignoreTrackPickUntilMouseUp;

    // Spotify remote state: non-null while a Spotify track is the one playing
    Spotify? activeSp;
    Track? nowPlaying;
    int rProgress, rDuration;
    DateTime rStamp, lastPoll, playStart;
    bool rPlaying;

    public MainWindow()
    {
        InitializeComponent();
        SetLibraryWide(true); // nothing playing yet: the library uses the whole window
        // Switching playlist/search/queue swaps the list contents; don't keep gliding into it.
        ((System.Collections.Specialized.INotifyCollectionChanged)List.Items).CollectionChanged += (_, _) => StopSmoothScroll();
        listScrollFadeTimer.Tick += (_, _) =>
        {
            listScrollFadeTimer.Stop();
            if (overGlassScroll || draggingGlassScroll) return; // stay visible while in use
            var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(420)) { EasingFunction = FadeEase };
            ListGlassScrollTrack.BeginAnimation(OpacityProperty, fade);
        };
        InitGlassScrollBar();
        List.AddHandler(PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler((_, _) => ignoreTrackPickUntilMouseUp = false), true);
        List.AddHandler(PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler((_, _) =>
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => ignoreTrackPickUntilMouseUp = false))), true);
        queueToastTimer.Tick += (_, _) =>
        {
            queueToastTimer.Stop();
            var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(260)) { EasingFunction = FadeEase };
            fade.Completed += (_, _) => { if (QueueToast.Opacity == 0) QueueToast.Visibility = Visibility.Collapsed; };
            QueueToast.BeginAnimation(OpacityProperty, fade);
            ToastShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, TimeSpan.FromMilliseconds(300)) { EasingFunction = FadeEase });
        };

        LoadLibrary();
        LoadPlaylists();
        LoadFollowedArtists();
        LoadLibraryPlaylistPreferences();
        ShowPlaylists();
        UpdateQueueButton();

        _ = Task.Run(Cache.Cleanup);
        Spotify.AutoLaunch = cfg.LaunchSpotify;
        foreach (IProvider p in new IProvider[] { new YouTubeMusic(), new SoundCloud(), new Spotify(), new LocalFiles() })
            providers[p.Name] = p;
        spotify = (Spotify)providers["Spotify"];
        spotify.Web = new WebPlayer(Web, spotify);
        scAccount = new SoundCloudAccount((SoundCloud)providers["SoundCloud"]);
        preloader = new Preloader(providers);
        Loaded += (_, _) =>
        {
            // Keep startup light: only sync metadata here. The embedded WebView2 player
            // is started lazily when the user actually plays a Spotify track.
            if (!cfg.AutoSync) return;
            if (spotify is { SignedIn: true } && !SpotifyCoolingDown())
                _ = SyncPlaylistsAsync(false);
            if (scAccount is { SignedIn: true }) _ = SyncSoundCloudAsync(false);
        };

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
        settingsScroller = new SmoothScroller(SettingsScroll);
        var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
        AboutVersion.Text = SettingsVersion.Text = $"GlassPlayer+ v{version?.ToString(3)}";
        if (!cfg.AmbientGlow) Ambient.Opacity = 0;
        if (cfg.RememberVolume) Volume.Value = cfg.Volume;

        // Start on whichever service you used last (SoundCloud by default: needs no keys).
        (cfg.LastProvider == "Spotify" ? SpotifyBtn : SoundCloudBtn).IsChecked = true;

        StartEngine(); // VLC loads in the background so the window opens instantly

        // Keyboard media keys + the Windows media overlay.
        try
        {
            media = new MediaSession(Dispatcher);
            media.Play += () => { if (!playing) PlayPause_Click(this, new RoutedEventArgs()); };
            media.Pause += () => { if (playing) PlayPause_Click(this, new RoutedEventArgs()); };
            media.Next += () => Step(1);
            media.Previous += () => Step(-1);
            media.SeekRequested += at => { if (Seek.Maximum > 0) Seek.Value = Math.Min(Seek.Maximum, at.TotalSeconds); };
        }
        catch { media = null; }

        repeatMode = Enum.TryParse<RepeatMode>(cfg.Repeat, out var savedRepeat) ? savedRepeat : RepeatMode.Off;
        UpdateRepeatButton();
        if (cfg.ResumeSession) RestoreSession(); // last song (paused where you left it) + queue

        seekDebounce.Tick += async (_, _) => { seekDebounce.Stop(); await Safe(() => activeSp?.SeekAsync((int)(Seek.Value * 1000)) ?? Task.CompletedTask); };
        volDebounce.Tick += async (_, _) => { volDebounce.Stop(); await Safe(() => activeSp?.VolumeAsync((int)(Volume.Value * 100)) ?? Task.CompletedTask); };

        timer.Tick += async (_, _) =>
        {
            if (activeSp != null) { await RemoteTickAsync(activeSp); return; }
            if (engine == null || pendingResume != null) return; // restored song: keep showing its saved position
            long len = engine.LengthMs > 0 ? engine.LengthMs : fallbackMs;
            if (len <= 0) return;
            long pos = Math.Max(0, engine.TimeMs);
            media?.SetTimeline(pos, len);
            updating = true;
            Seek.Maximum = len / 1000.0;
            if (!Seek.IsMouseCaptureWithin) Seek.Value = pos / 1000.0;
            Cur.Text = Fmt(TimeSpan.FromMilliseconds(pos));
            Dur.Text = Fmt(TimeSpan.FromMilliseconds(len));
            updating = false;
            MaybeStartCrossfade(pos, len);
        };
        timer.Start();

        PreviewKeyDown += MainWindow_PreviewKeyDown;
        WarmUpServices(); // yt-dlp, SoundCloud and your Spotify plan ready before the first song
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(hwnd).CompositionTarget.BackgroundColor = Colors.Transparent;
        int dark = 1, round = 2, acrylic = 3;
        DwmSetWindowAttribute(hwnd, 20, ref dark, 4);    // immersive dark mode
        DwmSetWindowAttribute(hwnd, 33, ref round, 4);   // rounded window corners
        DwmSetWindowAttribute(hwnd, 38, ref acrylic, 4); // acrylic backdrop (Windows 11 22H2+)
    }

    bool closing;
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!closing)
        {
            e.Cancel = true; // play the exit animation first, then close for real
            closing = true;
            Anim(Root, OpacityProperty, 0, 240);
            Anim(Ambient, OpacityProperty, 0, 240);
            Anim(Overlay, OpacityProperty, 0, 240);
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(280) };
            t.Tick += (_, _) => { t.Stop(); Close(); };
            t.Start();
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        cfg.Volume = Volume.Value;
        cfg.Save();
        SaveLibrary();
        SaveSession();
        base.OnClosed(e);
        Environment.Exit(0); // make sure no background audio/web processes keep Glass alive
    }

    static string Fmt(TimeSpan t) => $"{(int)t.TotalMinutes}:{t.Seconds:00}";

    async Task Safe(Func<Task> action)
    {
        try { await action(); } catch (Exception ex) { Status.Text = ex.Message; }
    }

    void StartEngine()
    {
        var eng = new AudioEngine(Dispatcher, Volume.Value);
        eng.Ended += () =>
        {
            if (activeSp != null) return;
            if ((DateTime.UtcNow - playStart).TotalSeconds < 3) { Status.Text = "Couldn't play this track. Try another one."; SetPlaying(false); return; }
            OnTrackFinished();
        };
        eng.Failed += msg => { Status.Text = msg; SetPlaying(false); };
        engine = eng;
    }

    // ---- animation helpers ----
    // Opacity reads best with a gentle cubic curve; movement and scale feel smoother with a
    // quintic ease-out (quick start, long soft landing). Shared and frozen = no per-call allocs.
    static readonly IEasingFunction FadeEase = Frozen(new CubicEase { EasingMode = EasingMode.EaseOut });
    static readonly IEasingFunction MoveEase = Frozen(new QuinticEase { EasingMode = EasingMode.EaseOut });
    static IEasingFunction Frozen(EasingFunctionBase e) { e.Freeze(); return e; }

    static void Anim(IAnimatable target, DependencyProperty prop, double to, int ms = 350, Action? done = null)
    {
        var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = prop == OpacityProperty ? FadeEase : MoveEase
        };
        if (done != null) a.Completed += (_, _) => done();
        if (target is UIElement el && prop == OpacityProperty) CacheWhileAnimating(el, ms);
        target.BeginAnimation(prop, a);
    }

    static void Fade(UIElement el, double from, double to, int ms)
    {
        CacheWhileAnimating(el, ms);
        el.BeginAnimation(OpacityProperty, new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = FadeEase });
    }

    // While a panel fades/scales, render it once to a GPU bitmap so its drop shadows and
    // contents aren't re-rasterised every frame. Removed afterwards so text stays crisp.
    static readonly Dictionary<UIElement, DispatcherTimer> cacheTimers = new();
    static void CacheWhileAnimating(UIElement el, int ms)
    {
        if (el is TextBlock) return; // tiny, cheap, and caching would soften the text
        if (cacheTimers.TryGetValue(el, out var existing)) existing.Stop();
        else if (el.CacheMode == null) el.CacheMode = new BitmapCache { SnapsToDevicePixels = true };
        else return; // element manages its own cache (e.g. Ambient)
        var t = existing ?? new DispatcherTimer(DispatcherPriority.Background);
        t.Interval = TimeSpan.FromMilliseconds(ms + 160); // covers the slightly longer scale animations
        if (existing == null)
        {
            t.Tick += (_, _) => { t.Stop(); cacheTimers.Remove(el); el.CacheMode = null; };
            cacheTimers[el] = t;
        }
        t.Start();
    }

    // ---- restrained pixel scrolling + temporary glass scrollbar ----
    ScrollViewer? listScroll;
    bool syncingGlassScrollBar;

    static ScrollViewer? FindScroll(DependencyObject d)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
        {
            var c = VisualTreeHelper.GetChild(d, i);
            if (c is ScrollViewer sv) return sv;
            var r = FindScroll(c);
            if (r != null) return r;
        }
        return null;
    }

    void ListScrollHost_Loaded(object sender, RoutedEventArgs e)
    {
        listScroll ??= FindScroll(List);
        if (listScroll == null) return;
        listScroll.ScrollChanged -= ListScroll_ScrollChanged;
        listScroll.ScrollChanged += ListScroll_ScrollChanged;
        SyncGlassScrollBar();
    }

    void ListScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        SyncGlassScrollBar();
        if (e.VerticalChange != 0) RevealGlassScrollBar();
    }

    void SyncGlassScrollBar()
    {
        if (listScroll == null || ListGlassScrollBar == null) return;
        syncingGlassScrollBar = true;
        ListGlassScrollBar.Maximum = Math.Max(0, listScroll.ScrollableHeight);
        // Track sizes the thumb as viewport/(range+viewport) and ignores Thumb.MinHeight, so on
        // long playlists it shrank to a sliver. Inflate the viewport just enough for a 36px
        // thumb; value-to-position mapping is unaffected.
        double barLength = ListGlassScrollBar.ActualHeight, range = Math.Max(0, listScroll.ScrollableHeight), minThumb = 44;
        double viewport = Math.Max(1, listScroll.ViewportHeight);
        if (barLength > minThumb + 1) viewport = Math.Max(viewport, minThumb * range / (barLength - minThumb));
        ListGlassScrollBar.ViewportSize = viewport;
        ListGlassScrollBar.LargeChange = Math.Max(60, listScroll.ViewportHeight * .85); // rail click ≈ one page
        ListGlassScrollBar.Value = Math.Clamp(listScroll.VerticalOffset, 0, ListGlassScrollBar.Maximum);
        ListGlassScrollTrack.Visibility = listScroll.ScrollableHeight > 1 ? Visibility.Visible : Visibility.Collapsed;
        syncingGlassScrollBar = false;
    }

    void ListGlassScrollBar_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (syncingGlassScrollBar || listScroll == null) return;
        if (draggingGlassScroll)
        {
            // Dragging the thumb: follow the pointer 1:1 (any wheel glide gives way).
            StopSmoothScroll();
            listScroll.ScrollToVerticalOffset(e.NewValue);
        }
        else SmoothScrollTo(e.NewValue); // clicking the rail pages with a glide
        RevealGlassScrollBar();
    }

    // ---- glass scroll indicator: hover to reveal + widen, drag the thumb ----
    bool overGlassScroll, draggingGlassScroll, glassScrollExpanded;
    ScaleTransform? glassThumbScale;

    void InitGlassScrollBar()
    {
        ListGlassScrollBar.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, _) =>
        {
            draggingGlassScroll = true;
            StopSmoothScroll();
            SetGlassScrollExpanded(true);
            RevealGlassScrollBar();
        }), true);
        ListGlassScrollBar.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) =>
        {
            draggingGlassScroll = false;
            if (!overGlassScroll) SetGlassScrollExpanded(false);
            RevealGlassScrollBar();
        }), true);
    }

    ScaleTransform? GlassThumbScale()
    {
        if (glassThumbScale != null) return glassThumbScale;
        if (ListGlassScrollBar.Track?.Thumb is not Thumb thumb) return null;
        thumb.ApplyTemplate();
        if (thumb.Template.FindName("ThumbGlass", thumb) is not Border glass) return null;
        // Transforms declared inside a template are frozen (shared), so give this
        // instance its own animatable one.
        glassThumbScale = new ScaleTransform(.5, 1);
        glass.RenderTransform = glassThumbScale;
        return glassThumbScale;
    }

    void SetGlassScrollExpanded(bool on)
    {
        if (glassScrollExpanded == on) return;
        glassScrollExpanded = on;
        if (GlassThumbScale() is { } s) Anim(s, ScaleTransform.ScaleXProperty, on ? 1 : .5, on ? 160 : 260);
        // The rail only appears while you're over the scrollbar (or dragging it).
        Anim(ListGlassScrollRail, OpacityProperty, on ? 1 : 0, on ? 160 : 300);
    }

    void GlassScroll_MouseEnter(object sender, MouseEventArgs e)
    {
        overGlassScroll = true;
        SetGlassScrollExpanded(true);
        RevealGlassScrollBar();
    }

    void GlassScroll_MouseLeave(object sender, MouseEventArgs e)
    {
        overGlassScroll = false;
        if (draggingGlassScroll) return;
        SetGlassScrollExpanded(false);
        RevealGlassScrollBar(); // restart the fade-out countdown
    }

    void RevealGlassScrollBar()
    {
        if (ListGlassScrollTrack.Visibility != Visibility.Visible) return;
        listScrollFadeTimer.Stop();
        if (ListGlassScrollTrack.Opacity < 1 || ListGlassScrollTrack.HasAnimatedProperties)
        {
            // Fade in quickly rather than popping.
            ListGlassScrollTrack.BeginAnimation(OpacityProperty,
                new DoubleAnimation(1, TimeSpan.FromMilliseconds(120)) { EasingFunction = FadeEase });
        }
        listScrollFadeTimer.Start();
    }

    // Eased wheel scrolling. The list uses VirtualizingPanel.ScrollUnit="Pixel", so offsets
    // are pixels (before, they were whole items and one notch skipped 18-48 songs).
    // The render hook only runs while a scroll is in motion, then unhooks itself.
    double scrollTarget, scrollCurrent;
    bool scrollAnimating;
    TimeSpan lastScrollFrame;

    void List_PreviewMouseWheel(object s, MouseWheelEventArgs e)
    {
        listScroll ??= FindScroll(List);
        if (listScroll == null) return;
        e.Handled = true;
        if (draggingGlassScroll) return; // the dragged thumb owns the position
        // One standard notch (Delta 120) moves ~2 rows; touchpads send small deltas and
        // scale naturally. Retargeting mid-glide keeps fast flicks accumulating.
        double from = scrollAnimating ? scrollTarget : listScroll.VerticalOffset;
        SmoothScrollTo(from - e.Delta * 0.9);
        RevealGlassScrollBar();
    }

    void SmoothScrollTo(double target)
    {
        if (listScroll == null) return;
        if (!scrollAnimating) scrollCurrent = listScroll.VerticalOffset;
        scrollTarget = Math.Clamp(target, 0, listScroll.ScrollableHeight);
        if (scrollAnimating) return;
        scrollAnimating = true;
        lastScrollFrame = TimeSpan.Zero;
        CompositionTarget.Rendering += SmoothScroll_Rendering;
    }

    void SmoothScroll_Rendering(object? sender, EventArgs e)
    {
        if (listScroll == null) { StopSmoothScroll(); return; }
        var now = ((RenderingEventArgs)e).RenderingTime;
        if (now == lastScrollFrame) return; // Rendering can fire twice for one frame
        double dt = lastScrollFrame == TimeSpan.Zero ? 1 / 60.0 : Math.Min((now - lastScrollFrame).TotalSeconds, 0.05);
        lastScrollFrame = now;

        scrollTarget = Math.Clamp(scrollTarget, 0, listScroll.ScrollableHeight);
        double diff = scrollTarget - scrollCurrent;
        if (Math.Abs(diff) < 0.5)
        {
            listScroll.ScrollToVerticalOffset(scrollTarget);
            StopSmoothScroll();
            return;
        }
        // Frame-rate independent ease-out: covers ~90% of the distance in ~140 ms.
        scrollCurrent += diff * (1 - Math.Exp(-dt * 16));
        listScroll.ScrollToVerticalOffset(scrollCurrent);
    }

    void StopSmoothScroll()
    {
        if (!scrollAnimating) return;
        scrollAnimating = false;
        CompositionTarget.Rendering -= SmoothScroll_Rendering;
    }

    // ---- Spotify progress: poll the API about every 1.5s and interpolate in between ----
    async Task RemoteTickAsync(Spotify sp)
    {
        var now = DateTime.UtcNow;
        if (!polling && (now - lastPoll).TotalMilliseconds > 1500)
        {
            polling = true; lastPoll = now;
            try
            {
                if (await sp.StateAsync() is { } st && (st.Uri == nowPlaying?.OpenUri || (DateTime.UtcNow - playStart).TotalSeconds > 3))
                {
                    rPlaying = st.Playing; rProgress = st.Progress; rDuration = st.Duration; rStamp = DateTime.UtcNow;
                    SetPlaying(st.Playing);
                }
            }
            catch (Exception ex) { Status.Text = ex.Message; }
            polling = false;
        }
        if (rDuration <= 0) return;
        int pos = rPlaying ? Math.Min(rProgress + (int)(DateTime.UtcNow - rStamp).TotalMilliseconds, rDuration) : rProgress;
        updating = true;
        Seek.Maximum = rDuration / 1000.0;
        if (!Seek.IsMouseCaptureWithin) Seek.Value = pos / 1000.0;
        Cur.Text = Fmt(TimeSpan.FromMilliseconds(pos));
        Dur.Text = Fmt(TimeSpan.FromMilliseconds(rDuration));
        updating = false;
        media?.SetTimeline(pos, rDuration);
        if (rPlaying && pos >= rDuration - 1500 && !advanced) { advanced = true; OnTrackFinished(); }
    }

    // ---- search ----
    // ---- search source selector (SoundCloud / Spotify) ----
    // Checked = state only (provider + sliding highlight). It also fires when the selector
    // follows the playing track, so it must never start a search by itself.
    void Provider_Checked(object s, RoutedEventArgs e)
    {
        if (s is RadioButton { Tag: string name } && providers.TryGetValue(name, out var p))
        {
            provider = p;
            if (cfg.LastProvider != name) { cfg.LastProvider = name; cfg.Save(); }
        }
        MoveProviderIndicator(IsLoaded);
        if (currentPlaylist == null && !showingQueue) SearchBox.Tag = ProviderSearchHint;
        // On the playlists home, switch to that service's playlists (unless a search is
        // being typed there, which Provider_Click re-runs on the new service instead).
        if (showingPlaylists && currentPlaylist == null && !showingQueue && !(searchOpen && SearchBox.Text.Trim().Length > 0))
            RenderPlaylistRows();
    }

    // Click = the user picked a service: if there's a search, run it on that service.
    void Provider_Click(object s, RoutedEventArgs e)
    {
        if (showingQueue || currentPlaylist != null) return;
        SearchBox.Tag = ProviderSearchHint;
        if (SearchBox.Text.Trim().Length > 0) _ = SearchAsync();
    }

    string ProviderSearchHint => $"Search {provider?.Name ?? "songs"}";

    void ProviderPills_SizeChanged(object sender, SizeChangedEventArgs e) => MoveProviderIndicator(false);

    void MoveProviderIndicator(bool animate)
    {
        RadioButton? btn = SpotifyBtn.IsChecked == true ? SpotifyBtn : SoundCloudBtn.IsChecked == true ? SoundCloudBtn : null;
        if (btn == null || btn.ActualWidth <= 0) return;
        double x = btn.TranslatePoint(new Point(0, 0), ProviderPills).X;
        if (!animate)
        {
            ProviderIndicatorShift.BeginAnimation(TranslateTransform.XProperty, null);
            ProviderIndicator.BeginAnimation(WidthProperty, null);
            ProviderIndicatorShift.X = x;
            ProviderIndicator.Width = btn.ActualWidth;
            return;
        }
        Anim(ProviderIndicatorShift, TranslateTransform.XProperty, x, 420);
        Anim(ProviderIndicator, WidthProperty, btn.ActualWidth, 420);
    }

    // Keep the selector showing the service of the song that's actually playing.
    void SyncProviderToTrack(Track t)
    {
        RadioButton? btn = t.Source switch { "Spotify" => SpotifyBtn, "SoundCloud" => SoundCloudBtn, _ => null };
        if (btn != null && btn.IsChecked != true) btn.IsChecked = true;
    }

    bool providerSelectorShown = true;
    void UpdateProviderSelector()
    {
        bool show = !showingQueue && currentPlaylist == null;
        if (show == providerSelectorShown) return;
        providerSelectorShown = show;
        // Hidden = not hit-testable, so that part of the title bar drags the window again.
        ProviderSelector.IsHitTestVisible = show;
        Anim(ProviderSelector, OpacityProperty, show ? 1 : 0, show ? 240 : 180);
        Anim(ProviderSelectorScale, ScaleTransform.ScaleXProperty, show ? 1 : .92, 320);
        Anim(ProviderSelectorScale, ScaleTransform.ScaleYProperty, show ? 1 : .92, 320);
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
        string query = SearchBox.Text.Trim();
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

    void MainWindow_PreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (playlistEditorOpen) TogglePlaylistEditor(false);
            else if (importOpen) ToggleImport(false);
            else if (settingsOpen) ToggleSettings(false);
            else if (lyricsOpen) ToggleLyrics(false);
            else if (fullscreen) SetFullscreen(false);
            else if (searchOpen) ToggleSearch(false);
            else if (currentPlaylist != null && SearchBox.Text.Length > 0) SearchBox.Clear();
            return;
        }

        // Don't steal normal typing/navigation from text inputs or other editable controls.
        if (Keyboard.FocusedElement is TextBoxBase || Keyboard.FocusedElement is PasswordBox) return;
        if (e.Key == Key.Space)
        {
            if (nowPlaying != null) { PlayPause_Click(this, new RoutedEventArgs()); e.Handled = true; }
        }
        else if (e.Key == Key.Left && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            Step(-1); e.Handled = true;
        }
        else if (e.Key == Key.Right && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            Step(1); e.Handled = true;
        }
        else if (e.Key == Key.S && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            Shuffle_Click(this, new RoutedEventArgs()); e.Handled = true;
        }
        else if (e.Key == Key.L && Keyboard.Modifiers == ModifierKeys.None && PlayerPanel.Visibility == Visibility.Visible)
        {
            ToggleLyrics(!lyricsOpen); e.Handled = true;
        }
        else if (e.Key == Key.R && Keyboard.Modifiers == ModifierKeys.None && PlayerPanel.Visibility == Visibility.Visible)
        {
            Repeat_Click(this, new RoutedEventArgs()); e.Handled = true;
        }
        else if (e.Key == Key.M && Keyboard.Modifiers == ModifierKeys.None && PlayerPanel.Visibility == Visibility.Visible)
        {
            EnterMiniPlayer(); e.Handled = true;
        }
        else if ((e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.None || e.Key == Key.F11) && PlayerPanel.Visibility == Visibility.Visible)
        {
            SetFullscreen(!fullscreen); e.Handled = true;
        }
    }

    async Task SearchAsync()
    {
        if (provider == null || string.IsNullOrWhiteSpace(SearchBox.Text)) return;
        Status.Text = provider is Spotify { SignedIn: false } ? "Approve Glass in your browser to connect Spotify…" : "Searching…";
        try
        {
            var results = await provider.SearchAsync(SearchBox.Text.Trim());
            showingPlaylists = false;
            currentPlaylist = null;
            BackBtn.Visibility = Visibility.Visible;
            List.ItemsSource = results.Select(ToRow).ToList();
            listScroll?.ScrollToTop();
            AnimateListIn();
            UpdateProviderSelector();
            Status.Text = results.Count == 0 ? "No results. Try different words." : $"{provider.Name} results";
            }
        catch (Exception ex) { Status.Text = "Search failed: " + ex.Message; }
    }

    void List_SelectionChanged(object s, SelectionChangedEventArgs e)
    {
        if (suppressPlaylistOpenOnce) { suppressPlaylistOpenOnce = false; return; }
        if (navigatingTracks) return;
        if (List.SelectedItem is not LibraryRow row) return;
        if (ignoreTrackPickUntilMouseUp && row.Track != null)
        {
            // The click that opened a playlist is still held: ListBox drag-select would
            // otherwise pick (and play) whichever song slid in under the pointer.
            navigatingTracks = true;
            List.SelectedItem = null;
            navigatingTracks = false;
            return;
        }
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

    // Album art is loaded asynchronously for only the visible/recycled rows.
    // Frozen, size-limited bitmaps are cached to avoid blocking the UI thread or
    // repeatedly downloading/decoding the same cover while scrolling.
    async void TrackArt_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Image image) return;
        var url = image.Tag as string;
        image.Source = null;
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp && !uri.IsFile)) return;

        lock (ArtCacheLock)
        {
            if (ArtCache.TryGetValue(url, out var cached))
            {
                image.Source = cached;
                return;
            }
        }

        try
        {
            // Fast scrolling/dragging recycles rows many times a second. Only download for
            // rows that are still showing this cover after a moment, so the covers you stop
            // on aren't queued behind hundreds of downloads for rows already scrolled past.
            await Task.Delay(90);
            if (!image.IsLoaded || !Equals(image.Tag as string, url)) return;
            lock (ArtCacheLock)
            {
                if (ArtCache.TryGetValue(url, out var cachedLate)) { image.Source = cachedLate; return; }
            }

            byte[] bytes;
            if (uri.IsFile) bytes = await File.ReadAllBytesAsync(uri.LocalPath);
            else bytes = await ArtHttp.GetByteArrayAsync(uri);

            var bitmap = await Task.Run(() =>
            {
                using var stream = new MemoryStream(bytes);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 128;
                bmp.StreamSource = stream;
                bmp.EndInit();
                bmp.Freeze();
                return (ImageSource)bmp;
            });

            lock (ArtCacheLock)
            {
                if (ArtCache.Count >= 240) ArtCache.Clear();
                ArtCache[url] = bitmap;
            }
            if (Equals(image.Tag as string, url)) image.Source = bitmap;
        }
        catch { /* Missing/blocked artwork should never stall playlist navigation. */ }
    }

    void TrackArt_Unloaded(object sender, RoutedEventArgs e)
    {
        // Do not retain recycled row visuals or their old bitmap references.
        if (sender is Image image) image.Source = null;
    }


    async Task LoadPlayerArtworkAsync(Track track, int requestId)
    {
        string? rawUrl = track.Art?.Trim();
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            LogArtworkIssue($"No artwork URL for track: {track.Title} | source={track.Source}");
            return;
        }

        rawUrl = rawUrl.Replace("&amp;", "&", StringComparison.OrdinalIgnoreCase);
        if (rawUrl.StartsWith("//", StringComparison.Ordinal)) rawUrl = "https:" + rawUrl;
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp && !uri.IsFile))
        {
            LogArtworkIssue($"Invalid artwork URL for '{track.Title}': {rawUrl}");
            return;
        }

        try
        {
            byte[] bytes;
            if (uri.IsFile)
            {
                bytes = await File.ReadAllBytesAsync(uri.LocalPath);
            }
            else
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/130.0.0.0 Safari/537.36");
                request.Headers.Accept.ParseAdd("image/avif,image/webp,image/apng,image/*,*/*;q=0.8");
                using var response = await ArtHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                if (!response.IsSuccessStatusCode)
                {
                    LogArtworkIssue($"HTTP {(int)response.StatusCode} ({response.ReasonPhrase}) for '{track.Title}' from {track.Source}: {uri}");
                    return;
                }
                bytes = await response.Content.ReadAsByteArrayAsync();
            }

            if (bytes.Length == 0)
            {
                LogArtworkIssue($"Empty image response for '{track.Title}' from {track.Source}: {uri}");
                return;
            }

            var bitmap = await Task.Run(() =>
            {
                using var stream = new MemoryStream(bytes);
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.DecodePixelWidth = 384;
                image.StreamSource = stream;
                image.EndInit();
                image.Freeze();
                return (ImageSource)image;
            });

            // Rapid skips must never let an older request paint over the current track.
            if (requestId != Volatile.Read(ref playbackRequestId) || !ReferenceEquals(nowPlaying, track)) return;
            ArtBrush.ImageSource = bitmap;
            Fade(ArtBox, 0, 1, 280); // cover fades in instead of popping
            // Reuse the same decoded bitmap for the ambient background. This keeps
            // the glow in sync with the selected track without downloading twice.
            AmbientArtwork.Source = bitmap;
            FsArt.Source = bitmap;
            AmbientArtwork.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, .28, TimeSpan.FromMilliseconds(600)) { EasingFunction = FadeEase });
            // Tint the lyrics card from the cover, like Spotify.
            if (bitmap is BitmapSource source)
            {
                var accent = await Task.Run(() => AccentFrom(source));
                if (ReferenceEquals(nowPlaying, track)) SetLyricsAccent(accent, animate: lyricsOpen);
            }
        }
        catch (Exception ex)
        {
            LogArtworkIssue($"Load/decode failed for '{track.Title}' from {track.Source}: {uri} | {ex.GetType().Name}: {ex.Message}");
        }
    }

    static void LogArtworkIssue(string message)
    {
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlassPlayer");
            Directory.CreateDirectory(folder);
            File.AppendAllText(Path.Combine(folder, "artwork-diagnostics.log"), $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
        }
        catch { /* Diagnostics must never interrupt playback. */ }
    }

    // ---- playback ----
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
        if (PlayerPanel.Visibility != Visibility.Visible) RevealPlayer();
        // Gentle "settle" on the cover for each new track (was an instant .96 -> 1 snap).
        var settle = new DoubleAnimation(.95, 1, TimeSpan.FromMilliseconds(420)) { EasingFunction = MoveEase };
        ArtScale.BeginAnimation(ScaleTransform.ScaleXProperty, settle);
        ArtScale.BeginAnimation(ScaleTransform.ScaleYProperty, settle);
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
        // Load the large player cover through the same HTTP+byte-array path as
        // playlist thumbnails. BitmapImage(UriSource=remote URL) can fail on some
        // provider/CDN URLs, and the previous catch hid that failure silently.
        ArtBrush.ImageSource = null;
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
        engine!.Open(song.Url, crossfade ? CrossfadeMs : 0);
        Preloader.KeepForReplay(song);
        playStart = DateTime.UtcNow;
        SetPlaying(true);
        if (startAtMs > 0) _ = SeekEngineWhenReadyAsync(startAtMs, requestId);
        Status.Text = freePlan ? $"Playing from {song.Played.Source} (Spotify free plan)"
                               : $"Playing from {song.Played.Source} (not playable on Spotify here)";
        PrepareUpcoming();
    }

    // ---- library fills the window until the first song plays ----
    void SetLibraryWide(bool wide)
    {
        foreach (var el in new FrameworkElement[] { LibraryGlass, LibraryPanel })
        {
            el.BeginAnimation(WidthProperty, null);
            el.Width = double.NaN;
            el.HorizontalAlignment = HorizontalAlignment.Stretch;
            Grid.SetColumnSpan(el, wide ? 3 : 1);
        }
    }

    /// <summary>First song: the library glides back to its column and the player slides in.</summary>
    void RevealPlayer()
    {
        double from = LibraryPanel.ActualWidth, to = LibraryColumn.ActualWidth > 0 ? LibraryColumn.ActualWidth : 350;
        PlayerPanel.Visibility = Visibility.Visible;
        PlayerPanel.Opacity = 0;
        var panelShift = new TranslateTransform(48, 0);
        PlayerPanel.RenderTransform = panelShift;
        if (Grid.GetColumnSpan(LibraryPanel) > 1 && from > to + 1 && IsLoaded)
        {
            var glide = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(560)) { EasingFunction = MoveEase };
            glide.Completed += (_, _) => SetLibraryWide(false);
            foreach (var el in new FrameworkElement[] { LibraryGlass, LibraryPanel })
            {
                el.HorizontalAlignment = HorizontalAlignment.Left;
                el.Width = from;
                el.BeginAnimation(WidthProperty, glide);
            }
        }
        else SetLibraryWide(false);
        Fade(PlayerPanel, 0, 1, 460);
        Anim(panelShift, TranslateTransform.XProperty, 0, 620);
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

    // Hovering a song for a moment gets it ready, so clicking it starts instantly.
    readonly DispatcherTimer hoverWarmTimer = new() { Interval = TimeSpan.FromMilliseconds(220) };
    Track? hoverTrack;

    void List_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        var row = (e.OriginalSource as FrameworkElement)?.DataContext as LibraryRow;
        var t = row?.Track;
        if (ReferenceEquals(t, hoverTrack)) return;
        hoverTrack = t;
        hoverWarmTimer.Stop();
        if (t != null) hoverWarmTimer.Start();
    }

    void WarmUpServices()
    {
        hoverWarmTimer.Tick += (_, _) => { hoverWarmTimer.Stop(); Warm(hoverTrack, keep: false); };
        // Testing aid: behave like a free Spotify account (songs play from SoundCloud / YouTube).
        if (spotify != null && Environment.GetEnvironmentVariable("GLASSPLAYER_TEST_FREE_SPOTIFY") == "1") spotify.Premium = false;
        _ = Task.Run(async () =>
        {
            try { await Dlp.EnsureAsync(); } catch { }               // first YouTube song: no install wait
            try { await ((SoundCloud)providers["SoundCloud"]).ClientIdAsync(); } catch { }
        });
        if (spotify is { SignedIn: true })
            _ = Dispatcher.InvokeAsync(async () =>
            {
                try { await spotify.CheckPremiumAsync(); } catch { }  // free plan known before the first play
                Warm(pendingResume, keep: true);
            });
        else Warm(pendingResume, keep: true);
    }

    void SetPlaying(bool on)
    {
        playing = on;
        PlayBtn.Content = on ? "\uE769" : "\uE768";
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
    MediaSession? media;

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

    void UpdateRepeatButton()
    {
        RepeatBtn.Content = repeatMode == RepeatMode.One ? "\uE8ED" : "\uE8EE"; // repeat-one shows a "1"
        RepeatBtn.Tag = repeatMode == RepeatMode.Off ? null : "on";
        RepeatBtn.ToolTip = repeatMode switch
        {
            RepeatMode.All => "Repeat all (R)",
            RepeatMode.One => "Repeat this song (R)",
            _ => "Repeat is off (R)"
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
            // Your play key or the Windows media controls pick this song up where it stopped.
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

    // ---- mini player ----
    MiniPlayerWindow? mini;

    void Mini_Click(object sender, RoutedEventArgs e) => EnterMiniPlayer();

    void EnterMiniPlayer()
    {
        if (mini != null) return;
        if (fullscreen) { ApplyWindowBounds(false); ApplyFullscreenLayout(false); fullscreen = false; StopVideo(); FullscreenBackdrop.Visibility = Visibility.Collapsed; }
        mini = new MiniPlayerWindow(this);
        mini.Closed += (_, _) =>
        {
            mini = null;
            Show();
            Activate();
        };
        mini.Show();
        Hide();
    }

    internal Track? MiniTrack => nowPlaying;
    internal bool MiniIsPlaying => playing;
    internal ImageSource? MiniCover => ArtBrush.ImageSource;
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
            current = rows.FindIndex(row => TrackKey(row.Track) == TrackKey(selected.Track));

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

    void QueueAdd_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is Button button && button.DataContext is LibraryRow { Track: not null } row)
        {
            e.Handled = true;
            if (showingQueue)
            {
                queuedTracks.Remove(row.Track);
                        RefreshQueueView();
                Status.Text = "Removed from queue.";
            }
            else QueueTrack(row.Track, Keyboard.Modifiers.HasFlag(ModifierKeys.Control));
        }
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

    void ShowQueueToast(string message)
    {
        QueueToastText.Text = message;
        queueToastTimer.Stop();
        QueueToast.BeginAnimation(OpacityProperty, null);
        QueueToast.Opacity = 0;
        QueueToast.Visibility = Visibility.Visible;
        QueueToast.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)) { EasingFunction = FadeEase });
        // Rise in with a gentle spring.
        var spring = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = .35 };
        ToastShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(18, 0, TimeSpan.FromMilliseconds(460)) { EasingFunction = spring });
        var grow = new DoubleAnimation(.9, 1, TimeSpan.FromMilliseconds(460)) { EasingFunction = spring };
        ToastScale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        ToastScale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
        queueToastTimer.Start();
    }

    void UpdateQueueButton()
    {
        // Count shows as a small badge, only when something is queued.
        QueueCount.Text = queuedTracks.Count.ToString("N0");
        QueueBadge.Visibility = queuedTracks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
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
        SearchBox.Tag = "Search disabled in queue";
        ClearQueueBtn.Visibility = Visibility.Visible;
        BackLabel.Text = "Back";
        BackBtn.Visibility = Visibility.Visible;
        SearchPill.Visibility = Visibility.Collapsed;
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
        Status.Text = queuedTracks.Count == 0 ? "Your queue is empty. Use + beside a song to add it." : $"Up next • {queuedTracks.Count} song{(queuedTracks.Count == 1 ? "" : "s")} • Ctrl-click + to play a song next";
        ClearQueueBtn.Visibility = Visibility.Visible;
        UpdateQueueButton();
        UpdateProviderSelector();
        listScroll?.ScrollToTop();
    }

    void CloseQueueView()
    {
        showingQueue = false;
        ClearQueueBtn.Visibility = Visibility.Collapsed;
        SearchBox.Tag = ProviderSearchHint;
        if (queueReturnPlaylist != null && !queueReturnShowingPlaylists)
            OpenPlaylist(queueReturnPlaylist);
        else
            ShowPlaylists();
        SearchPill.Visibility = showingQueue ? Visibility.Collapsed : Visibility.Visible;
        UpdateQueueButton();
    }

    void SearchClose_Click(object sender, RoutedEventArgs e) => ToggleSearch(false);

    // Keep the open field filling the space when the window is resized.
    void SearchHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!searchOpen) return;
        SearchPill.BeginAnimation(WidthProperty, null);
        SearchPill.Width = Math.Max(32, SearchHost.ActualWidth);
    }

    void SearchPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (showingQueue) return;
        if (searchOpen)
        {
            ToggleSearch(false);
            return;
        }
        SearchBox.Tag = currentPlaylist != null ? "Search in this playlist" : ProviderSearchHint;
        ToggleSearch(true);
    }

    void TrackArt_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is Image image)
            image.Dispatcher.BeginInvoke(new Action(() => TrackArt_Loaded(image, new RoutedEventArgs())), DispatcherPriority.Loaded);
    }

    void ToggleSearch(bool open)
    {
        searchOpen = open;
        // The search button itself grows into the field (no row popping in above and pushing
        // the toolbar down), then the text and close button fade in a beat later.
        double full = Math.Max(32, SearchHost.ActualWidth);
        SearchPill.BeginAnimation(WidthProperty, new DoubleAnimation(open ? full : 32,
            TimeSpan.FromMilliseconds(open ? 440 : 320)) { EasingFunction = MoveEase });
        if (open)
        {
            foreach (var el in new UIElement[] { SearchBox, SearchCloseBtn })
            {
                el.Visibility = Visibility.Visible;
                el.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(240))
                {
                    BeginTime = TimeSpan.FromMilliseconds(110),
                    EasingFunction = FadeEase
                });
            }
            SearchBox.Dispatcher.BeginInvoke(new Action(() =>
            {
                SearchBox.Focus();
                SearchBox.SelectAll();
            }), DispatcherPriority.Input);
        }
        else
        {
            foreach (var el in new UIElement[] { SearchBox, SearchCloseBtn })
            {
                el.BeginAnimation(OpacityProperty, null);
                el.Opacity = 0;
                el.Visibility = Visibility.Collapsed;
            }
            if (SearchBox.Text.Length > 0)
            {
                SearchBox.Clear();
                if (currentPlaylist != null && !showingQueue) FilterCurrentPlaylist();
            }
        }
    }

    void Seek_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e)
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

    void Volume_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e)
    {
        if (engine != null) engine.Volume = e.NewValue;
        if (activeSp != null) { volDebounce.Stop(); volDebounce.Start(); }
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
            MessageBox.Show(this, "Couldn't save My Library customization: " + ex.Message, "GlassPlayer", MessageBoxButton.OK, MessageBoxImage.Warning);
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
        listScroll?.ScrollToTop();
        AnimateListIn();
    }

    bool quietListRefresh;

    // New list contents rise in slightly and fade up instead of popping.
    void AnimateListIn()
    {
        if (!IsLoaded) return;
        if (List.RenderTransform is not TranslateTransform shift || shift.IsFrozen)
        {
            shift = new TranslateTransform();
            List.RenderTransform = shift;
        }
        Fade(List, 0, 1, 240);
        shift.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(380)) { EasingFunction = MoveEase });
    }

    void ShowPlaylists()
    {
        showingQueue = false;
        SearchBox.Tag = ProviderSearchHint;
        SearchBox.Text = "";
        showingPlaylists = true;
        currentPlaylist = null;
        BackLabel.Text = "Playlists";
        BackBtn.Visibility = Visibility.Collapsed;
        SearchPill.Visibility = Visibility.Visible;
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

    void PlaylistEdit_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Avoid opening the playlist when the small pencil action is clicked.
        suppressPlaylistOpenOnce = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => suppressPlaylistOpenOnce = false));
    }

    void PlaylistEdit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: LibraryRow { Playlist: not null, IsEditablePlaylist: true } row })
            TogglePlaylistEditor(true, row.Playlist, row.IsLibraryPlaylist);
        e.Handled = true;
    }

    void PlaylistEditorDim_Click(object sender, MouseButtonEventArgs e) => TogglePlaylistEditor(false);
    void PlaylistEditorClose_Click(object sender, RoutedEventArgs e) => TogglePlaylistEditor(false);

    void TogglePlaylistEditor(bool open, SavedPlaylist? playlist = null, bool isLibraryPlaylist = false)
    {
        playlistEditorOpen = open;
        if (open)
        {
            if (playlist == null) return;
            editingPlaylist = playlist;
            editingLibraryPlaylist = isLibraryPlaylist;
            PlaylistEditorDeleteButton.Visibility = Visibility.Visible; // the library can be removed (hidden) too
            PlaylistEditorName.IsEnabled = true;
            editorArtworkPath = !string.IsNullOrWhiteSpace(playlist.Artwork) && File.Exists(playlist.Artwork) ? playlist.Artwork : null;
            PlaylistEditorName.Text = playlist.Name;
            PlaylistEditorStatus.Text = "";
            PlaylistEditorCoverStatus.Text = editorArtworkPath == null ? "Using the first song's cover." : Path.GetFileName(editorArtworkPath);
            LoadPlaylistEditorPreview(playlist, editorArtworkPath);
            PlaylistEditorOverlay.Visibility = Visibility.Visible;
            Anim(PlaylistEditorCard, OpacityProperty, 1, 220);
            Anim(PlaylistEditorScale, ScaleTransform.ScaleXProperty, 1, 280);
            Anim(PlaylistEditorScale, ScaleTransform.ScaleYProperty, 1, 280);
            Dispatcher.BeginInvoke(new Action(() => PlaylistEditorName.Focus()), DispatcherPriority.Input);
        }
        else
        {
            Anim(PlaylistEditorCard, OpacityProperty, 0, 160);
            Anim(PlaylistEditorScale, ScaleTransform.ScaleXProperty, .96, 180, () =>
            {
                if (!playlistEditorOpen) PlaylistEditorOverlay.Visibility = Visibility.Collapsed;
            });
            editingPlaylist = null;
            editingLibraryPlaylist = false;
        }
    }

    void LoadPlaylistEditorPreview(SavedPlaylist playlist, string? customPath)
    {
        string? source = customPath;
        if (string.IsNullOrWhiteSpace(source) || !File.Exists(source)) source = playlist.Tracks.FirstOrDefault()?.Art;
        try
        {
            if (!string.IsNullOrWhiteSpace(source) && Uri.TryCreate(source, UriKind.Absolute, out var uri))
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.UriSource = uri;
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.DecodePixelWidth = 220;
                bitmap.EndInit();
                bitmap.Freeze();
                PlaylistEditorPreview.Source = bitmap;
                return;
            }
        }
        catch { /* Preview failure should not prevent editing playlist metadata. */ }
        PlaylistEditorPreview.Source = null;
    }

    void PlaylistEditorChooseCover_Click(object sender, RoutedEventArgs e)
    {
        if (editingPlaylist == null) return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose playlist cover",
            Filter = "Image files|*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif|All files|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true) return;
        editorArtworkPath = dialog.FileName;
        LoadPlaylistEditorPreview(editingPlaylist, editorArtworkPath);
        PlaylistEditorCoverStatus.Text = Path.GetFileName(editorArtworkPath);
        PlaylistEditorStatus.Text = "Cover selected. Save changes to apply it.";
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
        string name = PlaylistEditorName.Text.Trim();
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

    void PlaylistEditorDelete_Click(object sender, RoutedEventArgs e)
    {
        if (editingPlaylist == null) return;
        if (editingLibraryPlaylist)
        {
            var removeLibrary = MessageBox.Show(this,
                $"Remove '{libraryDisplayName}' from your playlists?\n\nThis is the built-in list of every saved song. Your other playlists and their songs aren't affected.",
                "Remove playlist", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (removeLibrary != MessageBoxResult.Yes) return;
            libraryHidden = true;
            SaveLibraryPlaylistPreferences();
            TogglePlaylistEditor(false);
            ShowPlaylists();
            Status.Text = $"Removed '{libraryDisplayName}' from your playlists.";
            return;
        }
        var answer = MessageBox.Show(this,
            $"Delete '{editingPlaylist.Name}' from GlassPlayer? The playlist will be removed, but its songs will remain in My Library.",
            "Delete playlist", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;
        var deleting = editingPlaylist;
        savedPlaylists.Remove(deleting);
        SavePlaylists();
        if (ReferenceEquals(currentPlaylist, deleting)) currentPlaylist = null;
        TogglePlaylistEditor(false);
        ShowPlaylists();
        Status.Text = $"Deleted playlist '{deleting.Name}'. Songs remain in My Library.";
    }

    void OpenPlaylist(SavedPlaylist playlist)
    {
        showingQueue = false;
        SearchBox.Tag = "Search in this playlist";
        SearchBox.Text = "";
        showingPlaylists = false;
        currentPlaylist = playlist;
        BackLabel.Text = "Playlists";
        BackBtn.Visibility = Visibility.Visible;
        SearchPill.Visibility = Visibility.Visible;
        var rows = playlist.Tracks.Select(ToRow).ToList();
        if (Mouse.LeftButton == MouseButtonState.Pressed) ignoreTrackPickUntilMouseUp = true;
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
        BackBtn.Visibility = Visibility.Visible;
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

    void MyLibrary_Click(object s, RoutedEventArgs e) => ShowPlaylists();

    void Shuffle_Click(object s, RoutedEventArgs e)
    {
        shuffleEnabled = !shuffleEnabled;
        ShuffleBtn.ToolTip = shuffleEnabled ? "Shuffle is on (Ctrl+S)" : "Shuffle is off (Ctrl+S)";
        ShuffleBtn.Tag = shuffleEnabled ? "on" : null; // active style: white pill
        Status.Text = shuffleEnabled ? "Shuffle is on." : "Shuffle is off.";
    }

    // ---- lyrics (Spotify-style card) ----
    static readonly Color LyricActive = Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF);
    static readonly Color LyricPast = Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF);
    static readonly Color LyricUpcoming = Color.FromArgb(0xB8, 0x00, 0x00, 0x00);
    static readonly Color LyricPlain = Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF);
    // Full screen shows the lyrics without a card, straight over the (darkened) backdrop,
    // so upcoming lines are dim white instead of dark.
    // Dimmer than before so the current line stands out clearly even over a bright video.
    Color LyricPastColor => fullscreen ? Color.FromArgb(0x6E, 0xFF, 0xFF, 0xFF) : LyricPast;
    Color LyricUpcomingColor => fullscreen ? Color.FromArgb(0x48, 0xFF, 0xFF, 0xFF) : LyricUpcoming;
    double LyricFontSize => fullscreen ? 30 : 23;
    double LyricLineHeight => fullscreen ? 40 : 30;

    bool lyricsOpen;
    Track? lyricsTrack;
    CancellationTokenSource? lyricsCts;
    List<LyricLine> lyricLines = new();
    readonly List<TextBlock> lyricBlocks = new();
    readonly List<int> lyricStates = new(); // -1 past, 0 active, 1 upcoming
    bool lyricsSynced;
    int activeLyric = -1;
    DateTime lyricsManualScrollUntil;
    // Normal priority, not the default Background: busy full-screen rendering (blurred
    // backdrop, video) could starve a Background timer on slower PCs, so the highlight froze.
    readonly DispatcherTimer lyricsTimer = new(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(80) };
    Color lyricsAccent = Color.FromRgb(0x4A, 0x4A, 0x57);

    void Lyrics_Click(object sender, RoutedEventArgs e) => ToggleLyrics(!lyricsOpen);

    void NowPlayingStack_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!fullscreen) LyricsView.Height = Math.Max(0, NowPlayingStack.ActualHeight - 12); // keep the 12px gap above the seek bar
    }

    void Stage_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        PositionFullscreenLyrics();
        UpdateCoverShift(animate: false);
    }

    // Window: lyrics are a tinted card in the cover's place. Full screen: no card, lines sit
    // in the right half over the backdrop, and the cover slides into the left half.
    void ApplyLyricsMode()
    {
        bool bare = fullscreen;
        LyricsView.Background = bare ? Brushes.Transparent : LyricsBg;
        LyricsView.CornerRadius = new CornerRadius(bare ? 0 : 24);
        LyricsView.VerticalAlignment = bare ? VerticalAlignment.Stretch : VerticalAlignment.Top;
        LyricsView.Height = bare ? double.NaN : Math.Max(0, NowPlayingStack.ActualHeight - 12);
        LyricsMessage.FontSize = bare ? 22 : 17;
        PositionFullscreenLyrics();
        foreach (var block in lyricBlocks)
        {
            block.FontSize = LyricFontSize;
            block.LineHeight = LyricLineHeight;
            if (!lyricsSynced) continue;
            var brush = (SolidColorBrush)block.Foreground;
            brush.BeginAnimation(SolidColorBrush.ColorProperty, null);
            brush.Color = LyricUpcomingColor;
        }
        for (int i = 0; i < lyricStates.Count; i++) lyricStates[i] = 1;
        activeLyric = -1;
        if (lyricsOpen) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => UpdateLyricHighlight(jump: true)));
    }

    void PositionFullscreenLyrics()
        => LyricsView.Margin = fullscreen ? new Thickness(Stage.ActualWidth * .5, 0, 0, 0) : new Thickness(0);

    void UpdateCoverShift(bool animate)
    {
        double target = fullscreen && lyricsOpen ? -Stage.ActualWidth * .25 : 0;
        if (animate) Anim(NowPlayingShift, TranslateTransform.XProperty, target, 560);
        else { NowPlayingShift.BeginAnimation(TranslateTransform.XProperty, null); NowPlayingShift.X = target; }
    }

    void ToggleLyrics(bool open)
    {
        if (open == lyricsOpen) return;
        lyricsOpen = open;
        LyricsBtn.Tag = open ? "on" : null;
        LyricsBtn.ToolTip = open ? "Hide lyrics (L)" : "Show lyrics (L)";
        if (lyricsTimer.Tag == null)
        {
            lyricsTimer.Tag = true;
            lyricsTimer.Tick += (_, _) => UpdateLyricHighlight();
        }

        if (open)
        {
            LyricsBg.BeginAnimation(SolidColorBrush.ColorProperty, null);
            LyricsBg.Color = lyricsAccent;
            ApplyLyricsMode();
            LyricsView.Visibility = Visibility.Visible;
            Anim(LyricsView, OpacityProperty, 1, fullscreen ? 420 : 240);
            // "Pop out": quick overshoot into place.
            var pop = new DoubleAnimation(.92, 1, TimeSpan.FromMilliseconds(460)) { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = .35 } };
            LyricsScale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
            LyricsScale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
            if (fullscreen)
            {
                UpdateCoverShift(animate: true); // cover glides into the left half
                Anim(FsLyricsShade, OpacityProperty, 1, 500);
            }
            else Anim(NowPlayingStack, OpacityProperty, 0, 180);
            if (!ReferenceEquals(lyricsTrack, nowPlaying) || lyricBlocks.Count == 0 && LyricsMessage.Visibility != Visibility.Visible)
                _ = LoadLyricsAsync(nowPlaying);
            else
            {
                activeLyric = -1;
                UpdateLyricHighlight(jump: true);
            }
            lyricsTimer.Start();
        }
        else
        {
            lyricsTimer.Stop();
            StopLyricsScroll();
            Anim(LyricsView, OpacityProperty, 0, 180, () => { if (!lyricsOpen) LyricsView.Visibility = Visibility.Collapsed; });
            Anim(LyricsScale, ScaleTransform.ScaleXProperty, .95, 220);
            Anim(LyricsScale, ScaleTransform.ScaleYProperty, .95, 220);
            if (fullscreen)
            {
                UpdateCoverShift(animate: true); // back to the centre
                Anim(FsLyricsShade, OpacityProperty, 0, 400);
            }
            else Anim(NowPlayingStack, OpacityProperty, 1, 280);
        }
    }

    void ShowLyricsMessage(string? message)
    {
        LyricsMessage.Text = message ?? "";
        LyricsMessage.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    async Task LoadLyricsAsync(Track? track)
    {
        lyricsCts?.Cancel();
        var cts = lyricsCts = new CancellationTokenSource();
        lyricsTrack = track;
        lyricLines = new();
        lyricBlocks.Clear();
        lyricStates.Clear();
        LyricsLines.Children.Clear();
        activeLyric = -1;
        lyricsSynced = false;
        StopLyricsScroll();
        LyricsScroll.ScrollToTop();

        if (track == null) { ShowLyricsMessage("Play a song to see its lyrics."); return; }
        ShowLyricsMessage("Loading lyrics…");

        LyricsResult? result;
        try
        {
            result = await Lyrics.GetAsync(track.Title, track.Artist, track.DurationMs, cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { return; }
        catch
        {
            if (ReferenceEquals(lyricsTrack, track)) ShowLyricsMessage("Couldn't load lyrics. Check your internet connection.");
            return;
        }
        if (cts.IsCancellationRequested || !ReferenceEquals(lyricsTrack, track)) return;

        if (result == null) { ShowLyricsMessage("Lyrics aren't available for this song."); return; }
        if (result.Instrumental || result.Lines.Count == 0) { ShowLyricsMessage("♪  Instrumental"); return; }

        ShowLyricsMessage(null);
        lyricLines = result.Lines;
        lyricsSynced = result.Synced;
        if (!lyricsSynced)
        {
            LyricsLines.Children.Add(new TextBlock
            {
                Text = "These lyrics aren't synced to the song yet.",
                FontSize = 12, Opacity = .75, Margin = new Thickness(0, 0, 0, 16), TextWrapping = TextWrapping.Wrap
            });
        }
        for (int i = 0; i < lyricLines.Count; i++)
        {
            var line = lyricLines[i];
            var block = new TextBlock
            {
                Text = line.Text,
                FontSize = LyricFontSize,
                FontWeight = FontWeights.Bold,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = LyricLineHeight,
                Margin = new Thickness(0, 0, 0, line.Text.Length == 0 ? 6 : 16),
                Foreground = new SolidColorBrush(lyricsSynced ? LyricUpcomingColor : LyricPlain),
                Tag = i
            };
            if (lyricsSynced)
            {
                block.Cursor = Cursors.Hand;
                block.MouseLeftButtonUp += LyricLine_Click;
            }
            lyricBlocks.Add(block);
            lyricStates.Add(1);
            LyricsLines.Children.Add(block);
        }
        // Lay out first so the active line can be scrolled into place immediately.
        await Dispatcher.InvokeAsync(() => UpdateLyricHighlight(jump: true), DispatcherPriority.Loaded);
    }

    void LyricLine_Click(object sender, MouseButtonEventArgs e)
    {
        if (!lyricsSynced || sender is not TextBlock { Tag: int i } || i >= lyricLines.Count) return;
        if (Seek.Maximum > 0) Seek.Value = Math.Min(Seek.Maximum, lyricLines[i].TimeMs / 1000.0); // reuses the normal seek path
        lyricsManualScrollUntil = DateTime.MinValue;
        e.Handled = true;
    }

    long CurrentPositionMs()
    {
        if (activeSp != null)
            return rPlaying ? Math.Min(rProgress + (long)(DateTime.UtcNow - rStamp).TotalMilliseconds, rDuration > 0 ? rDuration : long.MaxValue) : rProgress;
        return engine != null ? Math.Max(0, engine.TimeMs) : 0;
    }

    void UpdateLyricHighlight(bool jump = false)
    {
        if (!lyricsOpen || !lyricsSynced || lyricBlocks.Count == 0) return;
        long pos = CurrentPositionMs() + 150; // light up a hair early, like Spotify
        int idx = -1;
        int lo = 0, hi = lyricLines.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (lyricLines[mid].TimeMs <= pos) { idx = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        if (idx == activeLyric && !jump) return;
        activeLyric = idx;

        for (int i = 0; i < lyricBlocks.Count; i++)
        {
            int state = i == idx ? 0 : i < idx ? -1 : 1;
            if (lyricStates[i] == state && !jump) continue;
            lyricStates[i] = state;
            var to = state == 0 ? LyricActive : state < 0 ? LyricPastColor : LyricUpcomingColor;
            var brush = (SolidColorBrush)lyricBlocks[i].Foreground;
            if (jump) { brush.BeginAnimation(SolidColorBrush.ColorProperty, null); brush.Color = to; }
            else brush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(to, TimeSpan.FromMilliseconds(state == 0 ? 220 : 400)));
        }

        if (DateTime.UtcNow >= lyricsManualScrollUntil)
            ScrollLyricsTo(Math.Max(0, idx), jump);
    }

    void ScrollLyricsTo(int index, bool jump)
    {
        if (index >= lyricBlocks.Count) return;
        var block = lyricBlocks[index];
        double y = block.TranslatePoint(new Point(0, 0), LyricsLines).Y + LyricsLines.Margin.Top;
        double target = Math.Clamp(y - LyricsScroll.ViewportHeight * .3, 0, LyricsScroll.ScrollableHeight);
        if (jump)
        {
            StopLyricsScroll();
            LyricsScroll.ScrollToVerticalOffset(target);
            return;
        }
        LyricsScrollTo(target);
    }

    void LyricsScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        lyricsManualScrollUntil = DateTime.UtcNow.AddSeconds(4); // let the user read ahead, then resume following
        double from = lyricsScrollAnimating ? lyricsScrollTarget : LyricsScroll.VerticalOffset;
        LyricsScrollTo(from - e.Delta * .8);
    }

    // Same frame-rate independent glide as the song list, a little softer.
    double lyricsScrollTarget, lyricsScrollCurrent;
    bool lyricsScrollAnimating;
    TimeSpan lastLyricsFrame;

    void LyricsScrollTo(double target)
    {
        if (!lyricsScrollAnimating) lyricsScrollCurrent = LyricsScroll.VerticalOffset;
        lyricsScrollTarget = Math.Clamp(target, 0, LyricsScroll.ScrollableHeight);
        if (lyricsScrollAnimating) return;
        lyricsScrollAnimating = true;
        lastLyricsFrame = TimeSpan.Zero;
        CompositionTarget.Rendering += LyricsScroll_Rendering;
    }

    void LyricsScroll_Rendering(object? sender, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        if (now == lastLyricsFrame) return;
        double dt = lastLyricsFrame == TimeSpan.Zero ? 1 / 60.0 : Math.Min((now - lastLyricsFrame).TotalSeconds, 0.05);
        lastLyricsFrame = now;
        double diff = lyricsScrollTarget - lyricsScrollCurrent;
        if (Math.Abs(diff) < 0.5) { LyricsScroll.ScrollToVerticalOffset(lyricsScrollTarget); StopLyricsScroll(); return; }
        lyricsScrollCurrent += diff * (1 - Math.Exp(-dt * 9));
        LyricsScroll.ScrollToVerticalOffset(lyricsScrollCurrent);
    }

    void StopLyricsScroll()
    {
        if (!lyricsScrollAnimating) return;
        lyricsScrollAnimating = false;
        CompositionTarget.Rendering -= LyricsScroll_Rendering;
    }

    void SetLyricsAccent(Color accent, bool animate)
    {
        lyricsAccent = accent;
        if (animate) LyricsBg.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(accent, TimeSpan.FromMilliseconds(700)) { EasingFunction = FadeEase });
        else { LyricsBg.BeginAnimation(SolidColorBrush.ColorProperty, null); LyricsBg.Color = accent; }
    }

    // Picks the cover's most prominent saturated colour and settles it into a mid tone that
    // white and dark lyric text both read well on (what Spotify's lyrics view does).
    static Color AccentFrom(BitmapSource source)
    {
        try
        {
            double scale = 24.0 / Math.Max(source.PixelWidth, source.PixelHeight);
            BitmapSource small = new TransformedBitmap(source, new ScaleTransform(scale, scale));
            var bgra = new FormatConvertedBitmap(small, PixelFormats.Bgra32, null, 0);
            int w = bgra.PixelWidth, h = bgra.PixelHeight, stride = w * 4;
            var px = new byte[stride * h];
            bgra.CopyPixels(px, stride, 0);

            var weight = new double[12]; var rs = new double[12]; var gs = new double[12]; var bs = new double[12];
            double totalR = 0, totalG = 0, totalB = 0; int n = 0;
            for (int i = 0; i < px.Length; i += 4)
            {
                double b = px[i] / 255.0, g = px[i + 1] / 255.0, r = px[i + 2] / 255.0;
                totalR += r; totalG += g; totalB += b; n++;
                RgbToHsl(r, g, b, out double hue, out double sat, out double light);
                double wgt = sat * (1 - Math.Abs(light - .5) * 1.6);
                if (wgt <= 0.05) continue;
                int bin = (int)(hue / 30) % 12;
                weight[bin] += wgt; rs[bin] += r * wgt; gs[bin] += g * wgt; bs[bin] += b * wgt;
            }
            int best = Array.IndexOf(weight, weight.Max());
            double cr, cg, cb;
            if (weight[best] > n * .04) { cr = rs[best] / weight[best]; cg = gs[best] / weight[best]; cb = bs[best] / weight[best]; }
            else { cr = totalR / n; cg = totalG / n; cb = totalB / n; } // greyscale cover
            RgbToHsl(cr, cg, cb, out double hh, out double ss, out double ll);
            ss = ss < .12 ? ss : Math.Clamp(ss * 1.15, .35, .72);
            ll = Math.Clamp(ll, .34, .46);
            HslToRgb(hh, ss, ll, out cr, out cg, out cb);
            return Color.FromRgb((byte)(cr * 255), (byte)(cg * 255), (byte)(cb * 255));
        }
        catch { return Color.FromRgb(0x4A, 0x4A, 0x57); }
    }

    static void RgbToHsl(double r, double g, double b, out double h, out double s, out double l)
    {
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        l = (max + min) / 2;
        if (max - min < 1e-6) { h = 0; s = 0; return; }
        double d = max - min;
        s = l > .5 ? d / (2 - max - min) : d / (max + min);
        if (max == r) h = ((g - b) / d + (g < b ? 6 : 0)) * 60;
        else if (max == g) h = ((b - r) / d + 2) * 60;
        else h = ((r - g) / d + 4) * 60;
    }

    static void HslToRgb(double h, double s, double l, out double r, out double g, out double b)
    {
        if (s < 1e-6) { r = g = b = l; return; }
        double q = l < .5 ? l * (1 + s) : l + s - l * s, p = 2 * l - q, hk = h / 360;
        static double Hue(double p, double q, double t)
        {
            if (t < 0) t += 1; if (t > 1) t -= 1;
            if (t < 1 / 6.0) return p + (q - p) * 6 * t;
            if (t < .5) return q;
            if (t < 2 / 3.0) return p + (q - p) * (2 / 3.0 - t) * 6;
            return p;
        }
        r = Hue(p, q, hk + 1 / 3.0); g = Hue(p, q, hk); b = Hue(p, q, hk - 1 / 3.0);
    }

    // ---- full screen: cover centred, controls along the bottom, blurred cover / music video behind ----
    bool fullscreen, fullscreenSwitching;
    Rect windowedBounds;
    WindowState windowedState;
    readonly DispatcherTimer fsIdleTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    bool fsControlsHidden;
    Point lastFsMouse = new(double.NaN, double.NaN);

    void Fullscreen_Click(object sender, RoutedEventArgs e) => SetFullscreen(!fullscreen);

    void SetFullscreen(bool on)
    {
        if (on == fullscreen || fullscreenSwitching) return;
        fullscreenSwitching = true;
        // Quick dip to black-ish while the window resizes and the layout swaps, then fade in.
        Anim(Root, OpacityProperty, 0, 140, () =>
        {
            fullscreen = on;
            ApplyWindowBounds(on);
            ApplyFullscreenLayout(on);
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                Anim(Root, OpacityProperty, 1, 320);
                fullscreenSwitching = false;
            }));
        });
        if (on)
        {
            FullscreenBackdrop.Visibility = Visibility.Visible;
            FsArt.Source ??= ArtBrush.ImageSource;
            Anim(FullscreenBackdrop, OpacityProperty, 1, 420);
            if (cfg.FullscreenVideos && (!ReferenceEquals(videoTrack, nowPlaying) || !videoReady)) _ = LoadVideoAsync(nowPlaying);
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(PrepareUpcoming)); // next song's video too
        }
        else
        {
            StopVideo();
            videoTrack = null;
            Anim(FullscreenBackdrop, OpacityProperty, 0, 260, () => { if (!fullscreen) FullscreenBackdrop.Visibility = Visibility.Collapsed; });
        }
    }

    void ApplyWindowBounds(bool on)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var chrome = WindowChrome.GetWindowChrome(this);
        if (on)
        {
            windowedState = WindowState;
            if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;
            windowedBounds = new Rect(Left, Top, Width, Height);
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            GetMonitorInfo(MonitorFromWindow(hwnd, 2 /* nearest */), ref info);
            var dpi = VisualTreeHelper.GetDpi(this);
            ResizeMode = ResizeMode.NoResize;
            if (chrome != null) chrome.CaptionHeight = 0; // nothing to drag in full screen
            Left = info.Monitor.Left / dpi.DpiScaleX;
            Top = info.Monitor.Top / dpi.DpiScaleY;
            Width = (info.Monitor.Right - info.Monitor.Left) / dpi.DpiScaleX;
            Height = (info.Monitor.Bottom - info.Monitor.Top) / dpi.DpiScaleY;
            int square = 1;
            DwmSetWindowAttribute(hwnd, 33, ref square, 4); // no rounded corners edge-to-edge
        }
        else
        {
            ResizeMode = ResizeMode.CanResize;
            if (chrome != null) chrome.CaptionHeight = 48;
            Left = windowedBounds.Left; Top = windowedBounds.Top;
            Width = windowedBounds.Width; Height = windowedBounds.Height;
            int round = 2;
            DwmSetWindowAttribute(hwnd, 33, ref round, 4);
            if (windowedState == WindowState.Maximized) WindowState = WindowState.Maximized;
        }
    }

    void ApplyFullscreenLayout(bool on)
    {
        var chrome = on ? Visibility.Collapsed : Visibility.Visible;
        WindowLights.Visibility = chrome;
        SettingsBtn.Visibility = chrome;
        ProviderSelector.Visibility = chrome;
        LibraryGlass.Visibility = chrome;
        LibraryPanel.Visibility = chrome;
        PlayerGlass.Visibility = chrome;
        Ambient.Visibility = chrome;

        Grid.SetRow(MainGrid, on ? 0 : 1);
        Grid.SetRowSpan(MainGrid, on ? 2 : 1);
        MainGrid.Margin = on ? new Thickness(0) : new Thickness(16, 0, 16, 16);
        Grid.SetColumn(PlayerPanel, on ? 0 : 2);
        Grid.SetColumnSpan(PlayerPanel, on ? 3 : 1);

        PlayerContentHost.Padding = on ? new Thickness(48, 40, 48, 32) : new Thickness(28, 14, 28, 14);
        PlayerLayout.VerticalAlignment = on ? VerticalAlignment.Stretch : VerticalAlignment.Center;
        PlayerLayout.MaxWidth = on ? double.PositiveInfinity : 420;
        StageRow.Height = on ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        PlayerControls.MaxWidth = on ? 760 : double.PositiveInfinity;
        PlayerControls.Margin = on ? new Thickness(0, 12, 0, 0) : new Thickness(0);
        TitleText.FontSize = on ? 34 : 24;
        ArtistText.FontSize = on ? 19 : 15;
        Stage.VerticalAlignment = on ? VerticalAlignment.Stretch : VerticalAlignment.Center;
        ApplyLyricsMode();
        // Lyrics stay open across the switch: full screen keeps the cover visible beside them,
        // the window shows the card in the cover's place.
        NowPlayingStack.BeginAnimation(OpacityProperty, null);
        NowPlayingStack.Opacity = lyricsOpen && !on ? 0 : 1;
        FsLyricsShade.BeginAnimation(OpacityProperty, null);
        FsLyricsShade.Opacity = lyricsOpen && on ? 1 : 0;
        UpdateCoverShift(animate: false);
        StageLift.BeginAnimation(TranslateTransform.YProperty, null);
        StageLift.Y = 0;

        FullscreenBtn.Content = on ? "\uE73F" : "\uE740"; // exit / enter full screen
        FullscreenBtn.ToolTip = on ? "Exit full screen (F / Esc)" : "Full screen (F)";
        FullscreenBtn.Tag = on ? "on" : null;
        SizeFullscreenArt();

        if (on)
        {
            lastFsMouse = new Point(double.NaN, double.NaN);
            PreviewMouseMove += Fullscreen_PreviewMouseMove;
            fsIdleTimer.Tick -= FsIdle_Tick;
            fsIdleTimer.Tick += FsIdle_Tick;
            fsIdleTimer.Start();
        }
        else
        {
            PreviewMouseMove -= Fullscreen_PreviewMouseMove;
            fsIdleTimer.Stop();
            ShowFullscreenControls();
        }
    }

    void PlayerPanel_SizeChanged(object sender, SizeChangedEventArgs e) => SizeFullscreenArt();

    // Big centred cover in full screen; the usual 244px in the window.
    void SizeFullscreenArt()
    {
        double size = 244;
        if (fullscreen)
        {
            double h = PlayerPanel.ActualHeight, w = PlayerPanel.ActualWidth;
            size = Math.Clamp(Math.Min(h * .46, w * .42), 244, 560);
        }
        ArtBox.Width = ArtBox.Height = size;
        ArtBox.CornerRadius = new CornerRadius(fullscreen ? 32 : 28);
    }

    // After a few still seconds the controls and cursor fade away (like a video player);
    // any mouse movement brings them back.
    void Fullscreen_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        // WPF also raises MouseMove when content moves under a still pointer; ignore that.
        if (!double.IsNaN(lastFsMouse.X) && Math.Abs(p.X - lastFsMouse.X) < 2 && Math.Abs(p.Y - lastFsMouse.Y) < 2) return;
        lastFsMouse = p;
        ShowFullscreenControls();
        fsIdleTimer.Stop();
        fsIdleTimer.Start();
    }

    void FsIdle_Tick(object? sender, EventArgs e)
    {
        fsIdleTimer.Stop();
        if (!fullscreen || !playing || !cfg.FullscreenAutoHide || PlayerControls.IsMouseOver || Seek.IsMouseCaptureWithin) return;
        fsControlsHidden = true;
        Anim(PlayerControls, OpacityProperty, 0, 500);
        // With the controls gone, ease the cover (and lyrics) down into the screen's real centre.
        Anim(StageLift, TranslateTransform.YProperty, (PlayerControls.ActualHeight + PlayerControls.Margin.Top) / 2, 900);
        Mouse.OverrideCursor = Cursors.None;
    }

    void ShowFullscreenControls()
    {
        Mouse.OverrideCursor = null;
        if (!fsControlsHidden) return;
        fsControlsHidden = false;
        Anim(PlayerControls, OpacityProperty, 1, 220);
        Anim(StageLift, TranslateTransform.YProperty, 0, 450);
    }

    // ---- music video backdrop (full screen only) ----
    Track? videoTrack;
    CancellationTokenSource? videoCts;
    string? videoId;
    bool videoReady, videoPlaying, videoFallbackTried, videoFinished;
    readonly DispatcherTimer videoSyncTimer = new(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(400) };

    async Task LoadVideoAsync(Track? track)
    {
        videoCts?.Cancel();
        var cts = videoCts = new CancellationTokenSource();
        StopVideo();
        videoTrack = track;
        if (track == null) return;
        try
        {
            var id = await MusicVideo.FindIdAsync(track);
            if (cts.IsCancellationRequested || !fullscreen || !ReferenceEquals(videoTrack, track) || id == null) return;
            var path = await MusicVideo.DownloadAsync(id);
            if (cts.IsCancellationRequested || !fullscreen || !ReferenceEquals(videoTrack, track) || path == null) return;
            videoId = id;
            videoFallbackTried = false;
            OpenVideo(path);
        }
        catch { /* no video: the blurred cover stays as the backdrop */ }
    }

    void OpenVideo(string path)
    {
        videoReady = false;
        videoFinished = false;
        FsVideo.Source = new Uri(path);
        FsVideo.Play();  // opening only starts once Play/Pause is called with LoadedBehavior=Manual
        FsVideo.Pause();
        videoPlaying = false;
    }

    void StopVideo()
    {
        videoSyncTimer.Stop();
        videoReady = false;
        videoPlaying = false;
        FsVideo.BeginAnimation(OpacityProperty, null);
        FsVideo.Opacity = 0;
        FsArtLayer.BeginAnimation(OpacityProperty, null);
        FsArtLayer.Opacity = 1;
        FsVideo.Stop();
        FsVideo.Source = null;
    }

    void FsVideo_MediaOpened(object sender, RoutedEventArgs e)
    {
        if (!fullscreen) { StopVideo(); return; }
        videoReady = true;
        if (videoSyncTimer.Tag == null)
        {
            videoSyncTimer.Tag = true;
            videoSyncTimer.Tick += (_, _) => SyncVideo();
        }
        SyncVideo(force: true);
        videoSyncTimer.Start();
        ShowVideoLayer(true);
    }

    // While a video plays it fully replaces the blurred cover (no faint cover showing through).
    void ShowVideoLayer(bool show)
    {
        Anim(FsVideo, OpacityProperty, show ? 1 : 0, 900);
        Anim(FsArtLayer, OpacityProperty, show ? 0 : 1, 900);
    }

    async void FsVideo_MediaFailed(object? sender, ExceptionRoutedEventArgs e)
    {
        StopVideo();
        // The 720p stream didn't open here: retry once with the classic 360p MP4.
        if (videoFallbackTried || videoId == null || !fullscreen) return;
        videoFallbackTried = true;
        var track = videoTrack;
        var path = await MusicVideo.DownloadAsync(videoId, fallbackFormat: true);
        if (path != null && fullscreen && ReferenceEquals(track, videoTrack)) OpenVideo(path);
    }

    void FsVideo_MediaEnded(object sender, RoutedEventArgs e)
    {
        // Video shorter than the song: let the blurred cover take over again.
        videoFinished = true;
        videoPlaying = false;
        ShowVideoLayer(false);
    }

    // Keeps the silent video in step with the song: same position, play/pause together.
    void SyncVideo(bool force = false)
    {
        if (!videoReady || !fullscreen) return;
        long pos = CurrentPositionMs();
        double length = FsVideo.NaturalDuration.HasTimeSpan ? FsVideo.NaturalDuration.TimeSpan.TotalMilliseconds : double.MaxValue;
        if (pos >= length - 250)
        {
            if (!videoFinished) FsVideo_MediaEnded(FsVideo, new RoutedEventArgs());
            return;
        }
        if (videoFinished)
        {
            // Seeked back into the video's range.
            videoFinished = false;
            ShowVideoLayer(true);
            force = true;
        }
        if (force || Math.Abs(FsVideo.Position.TotalMilliseconds - pos) > 900)
            FsVideo.Position = TimeSpan.FromMilliseconds(pos);
        if (playing && !videoPlaying) { FsVideo.Play(); videoPlaying = true; }
        else if (!playing && videoPlaying) { FsVideo.Pause(); videoPlaying = false; }
    }

    // A background sync must not yank the user around: refresh the list they're looking at
    // in place (same scroll position, same search filter, no entry animation), and leave
    // search results and the queue alone entirely.
    void RefreshViewAfterSync()
    {
        if (showingQueue) return;
        double offset = listScroll?.VerticalOffset ?? 0;
        if (currentPlaylist != null)
        {
            // Syncs update playlists in place; only look it up again if it was replaced.
            if (!savedPlaylists.Contains(currentPlaylist))
                currentPlaylist = savedPlaylists.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.SpotifyId) && p.SpotifyId == currentPlaylist.SpotifyId) ?? currentPlaylist;
            FilterCurrentPlaylist();
        }
        else if (showingPlaylists && !(searchOpen && SearchBox.Text.Length > 0))
        {
            quietListRefresh = true;
            try { ShowPlaylists(); } finally { quietListRefresh = false; }
        }
        else return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => listScroll?.ScrollToVerticalOffset(offset)));
    }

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

    async void SoundCloudAction_Click(object s, RoutedEventArgs e)
    {
        if (scAccount == null) return;
        if (scAccount.SignedIn)
        {
            var imported = savedPlaylists.Where(p => !string.IsNullOrWhiteSpace(p.SoundCloudId)).ToList();
            var answer = imported.Count == 0 ? MessageBoxResult.No : MessageBox.Show(this,
                $"Sign out of SoundCloud.\n\nAlso remove the {imported.Count} playlist{(imported.Count == 1 ? "" : "s")} imported from your SoundCloud account? Choose No to keep them.",
                "SoundCloud", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.No);
            if (answer == MessageBoxResult.Cancel) return;
            scAccount.SignOut();
            if (answer == MessageBoxResult.Yes)
            {
                foreach (var p in imported) savedPlaylists.Remove(p);
                if (currentPlaylist != null && imported.Contains(currentPlaylist)) currentPlaylist = null;
                SavePlaylists();
                ShowPlaylists();
            }
            await RefreshAccountsAsync();
            return;
        }

        var login = new SoundCloudLoginWindow { Owner = this };
        if (login.ShowDialog() != true || string.IsNullOrWhiteSpace(login.Token)) return;
        scAccount.SetToken(login.Token);
        await RefreshAccountsAsync();
        await SyncSoundCloudAsync(showStatus: true);
    }

    // ---- import ----
    void ShowTracks(List<Track> tracks, string message)
    {
        List.ItemsSource = tracks;
        Status.Text = message;
        listScroll?.ScrollToTop();
    }

    void SettingsImport_Click(object s, RoutedEventArgs e)
    {
        ToggleSettings(false);
        ToggleImport(true);
    }

    void Import_Click(object s, RoutedEventArgs e) => ToggleImport(true);
    void ImportDim_Click(object s, MouseButtonEventArgs e) => ToggleImport(false);
    void Import_KeyDown(object s, KeyEventArgs e) { if (e.Key == Key.Enter) ImportGo_Click(s, e); }

    void ToggleImport(bool open)
    {
        importOpen = open;
        if (open)
        {
            ImportOverlay.Visibility = Visibility.Visible;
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
            Anim(ImportScale, ScaleTransform.ScaleYProperty, .94, 220, () => { if (!importOpen) ImportOverlay.Visibility = Visibility.Collapsed; });
        }
    }

    void ImportFiles_Click(object s, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Filter = "Audio files|*.mp3;*.m4a;*.aac;*.wav;*.flac;*.ogg;*.opus;*.wma|All files|*.*" };
        if (dlg.ShowDialog() != true) return;
        var tracks = dlg.FileNames.Select(LocalFiles.ToTrack).ToList();
        AddToLibrary(tracks);
        // Imported files only live in the library, so bring its row back if it was removed.
        if (libraryHidden) { libraryHidden = false; SaveLibraryPlaylistPreferences(); }
        ShowPlaylists();
        Status.Text = $"Added {tracks.Count:N0} file{(tracks.Count == 1 ? "" : "s")} • My Library has {library.Count:N0} songs";
        ToggleImport(false);
    }

    async void ImportGo_Click(object s, RoutedEventArgs e)
    {
        var link = ImportBox.Text.Trim();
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
    void Dim_Click(object s, MouseButtonEventArgs e) => ToggleSettings(false);

    async void ToggleSettings(bool open)
    {
        settingsOpen = open;
        if (open)
        {
            Overlay.Visibility = Visibility.Visible;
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
            Anim(SheetScale, ScaleTransform.ScaleYProperty, .94, 280, () => { if (!settingsOpen) Overlay.Visibility = Visibility.Collapsed; });
        }
    }

    // ---- Settings sheet: sidebar navigation + scroll-follow ----
    SmoothScroller? settingsScroller;
    DateTime settingsNavLockUntil;

    void SettingsNav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { CommandParameter: string name } || FindName(name) is not FrameworkElement section) return;
        double y = section.TranslatePoint(new Point(0, 0), SettingsSections).Y + SettingsSections.Margin.Top - 18;
        settingsNavLockUntil = DateTime.UtcNow.AddMilliseconds(700); // don't let scroll-follow flicker during the glide
        settingsScroller?.ScrollTo(y);
    }

    // Highlights the section you're reading in the sidebar.
    void SettingsScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (DateTime.UtcNow < settingsNavLockUntil) return;
        RadioButton? current = null;
        bool atBottom = SettingsScroll.VerticalOffset >= SettingsScroll.ScrollableHeight - 2;
        foreach (var nav in SettingsNav.Children.OfType<RadioButton>())
        {
            if (nav.CommandParameter is not string name || FindName(name) is not FrameworkElement section) continue;
            double top = section.TranslatePoint(new Point(0, 0), SettingsSections).Y + SettingsSections.Margin.Top;
            if (top - 60 <= SettingsScroll.VerticalOffset || atBottom && ReferenceEquals(nav, SettingsNav.Children[^1])) current = nav;
        }
        if (current != null && current.IsChecked != true) current.IsChecked = true;
    }

    void Quality_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string tag } || !int.TryParse(tag, out int height)) return;
        MusicVideo.MaxHeight = height;
        if (cfg.VideoQuality != height) { cfg.VideoQuality = height; cfg.Save(); }
    }

    void Crossfade_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string tag } || !int.TryParse(tag, out int seconds)) return;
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

    void OpenDataFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(DataFolder);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{DataFolder}\"") { UseShellExecute = true });
        }
        catch { }
    }

    void OpenLink_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string url } || !url.StartsWith("https://")) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    void SetAvatar(string? url, string initial)
    {
        AvatarInitial.Text = initial;
        if (url != null)
        {
            try { AvatarBrush.ImageSource = new BitmapImage(new Uri(url)); AvatarInitial.Visibility = Visibility.Collapsed; return; }
            catch { }
        }
        AvatarBrush.ImageSource = null;
        AvatarInitial.Visibility = Visibility.Visible;
    }

    async Task RefreshAccountsAsync()
    {
        SoundCloudDetail.Text = "Works out of the box. No sign-in needed.";
        await RefreshSoundCloudCardAsync();

        if (spotify == null || !spotify.Enabled)
        {
            SpotifyName.Text = "Spotify";
            SpotifyDetail.Text = @"Add your free Spotify Client ID to %AppData%\GlassPlayer\config.json to turn it on (see the README).";
            SpotifyAction.Visibility = Visibility.Collapsed;
            SetAvatar(null, "S");
            return;
        }
        SpotifyAction.Visibility = Visibility.Visible;
        if (!spotify.SignedIn)
        {
            SpotifyName.Text = "Not connected";
            SpotifyDetail.Text = "Connect to bring in your playlists. With Premium, songs play straight from Spotify.";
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
            ScAvatarBrush.ImageSource = null;
            ScAvatarInitial.Text = initial;
            ScAvatarInitial.Visibility = Visibility.Visible;
            if (url == null) return;
            try { ScAvatarBrush.ImageSource = new BitmapImage(new Uri(url)); ScAvatarInitial.Visibility = Visibility.Collapsed; } catch { }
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

    void Close_Click(object s, RoutedEventArgs e) => Close();
    void Min_Click(object s, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    void Max_Click(object s, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        // Maximize turns into Restore (two overlapping squares) while maximized.
        bool max = WindowState == WindowState.Maximized;
        MaxBtn.Content = max ? "" : "";
        MaxBtn.ToolTip = max ? "Restore" : "Maximize";
    }
}
