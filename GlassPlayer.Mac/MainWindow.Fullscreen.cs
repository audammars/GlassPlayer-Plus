using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace GlassPlayer;

/// <summary>Lyrics, full screen and the music-video backdrop.</summary>
public partial class MainWindow
{
    // ---- lyrics ----
    bool lyricsOpen, lyricsSynced;
    Track? lyricsTrack;
    CancellationTokenSource? lyricsCts;
    List<LyricLine> lyricLines = new();
    readonly List<TextBlock> lyricBlocks = new();
    int activeLyric = -1;
    DateTime lyricsManualScrollUntil;
    DispatcherTimer? lyricsTimer;
    Color lyricsAccent = Color.FromRgb(0x4A, 0x4A, 0x57);

    static IBrush Shade(byte a, byte v = 255) => new SolidColorBrush(Color.FromArgb(a, v, v, v));
    // On the tinted card upcoming lines are dark; over the full-screen backdrop they're dim white.
    IBrush LyricBrush(int state) => state == 0 ? Shade(255) : state < 0 ? Shade((byte)(fullscreen ? 0x6E : 0x80)) : fullscreen ? Shade(0x48) : Shade(0xB8, 0);

    void Lyrics_Click(object? sender, RoutedEventArgs e) => ToggleLyrics(!lyricsOpen);

    void NowPlayingStack_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (!fullscreen) LyricsView.Height = Math.Max(0, NowPlayingStack.Bounds.Height - 12);
    }

    void Stage_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        PositionLyrics();
        UpdateCoverShift(false);
    }

    void PositionLyrics() => LyricsView.Margin = fullscreen ? new Thickness(Stage.Bounds.Width * .5, 0, 0, 0) : default;

    void ApplyLyricsMode()
    {
        LyricsView.Background = fullscreen ? Brushes.Transparent : new SolidColorBrush(lyricsAccent);
        LyricsView.CornerRadius = new CornerRadius(fullscreen ? 0 : 24);
        LyricsView.VerticalAlignment = fullscreen ? VerticalAlignment.Stretch : VerticalAlignment.Top;
        LyricsView.Height = fullscreen ? double.NaN : Math.Max(0, NowPlayingStack.Bounds.Height - 12);
        LyricsMessage.FontSize = fullscreen ? 22 : 17;
        PositionLyrics();
        foreach (var b in lyricBlocks) { b.FontSize = fullscreen ? 30 : 23; b.LineHeight = fullscreen ? 40 : 30; }
        if (lyricsOpen) Dispatcher.UIThread.Post(() => UpdateLyricHighlight(jump: true), DispatcherPriority.Loaded);
    }

    void UpdateCoverShift(bool animate)
        => Anim(NowPlayingShift, TranslateTransform.XProperty, fullscreen && lyricsOpen ? -Stage.Bounds.Width * .25 : 0, animate ? 560 : 1);

    void ToggleLyrics(bool open)
    {
        if (open == lyricsOpen) return;
        lyricsOpen = open;
        SetOn(LyricsBtn, open);
        ToolTip.SetTip(LyricsBtn, open ? "Hide lyrics (L)" : "Show lyrics (L)");
        if (lyricsTimer == null)
        {
            lyricsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
            lyricsTimer.Tick += (_, _) => UpdateLyricHighlight();
            lyricsGlide.Changed = y => LyricsScroll.Offset = new Vector(0, y);
        }
        if (open)
        {
            ApplyLyricsMode();
            LyricsView.IsVisible = true;
            Anim(LyricsView, OpacityProperty, 1, 240);
            Anim(LyricsScale, ScaleTransform.ScaleXProperty, 1, 460, from: .92, ease: Spring);
            Anim(LyricsScale, ScaleTransform.ScaleYProperty, 1, 460, from: .92, ease: Spring);
            if (!ReferenceEquals(lyricsTrack, nowPlaying)) _ = LoadLyricsAsync(nowPlaying);
            else UpdateLyricHighlight(jump: true);
            lyricsTimer.Start();
        }
        else
        {
            lyricsTimer.Stop();
            lyricsGlide.Stop();
            Anim(LyricsView, OpacityProperty, 0, 180, () => LyricsView.IsVisible = false);
        }
        if (fullscreen)
        {
            UpdateCoverShift(true);
            Anim(FsLyricsShade, OpacityProperty, open ? 1 : 0, 450);
        }
        else Anim(NowPlayingStack, OpacityProperty, open ? 0 : 1, open ? 180 : 280);
    }

    void ShowLyricsMessage(string? message)
    {
        LyricsMessage.Text = message;
        LyricsMessage.IsVisible = message != null;
    }

    async Task LoadLyricsAsync(Track? track)
    {
        lyricsCts?.Cancel();
        var cts = lyricsCts = new CancellationTokenSource();
        lyricsTrack = track;
        lyricLines = new();
        lyricBlocks.Clear();
        LyricsLines.Children.Clear();
        activeLyric = -1;
        lyricsSynced = false;
        lyricsGlide.Stop();
        LyricsScroll.Offset = default;
        if (track == null) { ShowLyricsMessage("Play a song to see its lyrics."); return; }
        ShowLyricsMessage("Loading lyrics…");
        LyricsResult? result;
        try { result = await Lyrics.GetAsync(track.Title, track.Artist, track.DurationMs, cts.Token); }
        catch
        {
            if (!cts.IsCancellationRequested) ShowLyricsMessage("Couldn't load lyrics. Check your internet connection.");
            return;
        }
        if (cts.IsCancellationRequested) return;
        if (result == null) ShowLyricsMessage("Lyrics aren't available for this song.");
        else if (result.Instrumental || result.Lines.Count == 0) ShowLyricsMessage("♪  Instrumental");
        else ShowLyricLines(result.Lines, result.Synced);
    }

    void ShowLyricLines(List<LyricLine> lines, bool synced)
    {
        ShowLyricsMessage(null);
        lyricLines = lines;
        lyricsSynced = synced;
        if (!synced) LyricsLines.Children.Add(new TextBlock { Text = "These lyrics aren't synced to the song yet.", FontSize = 12, Opacity = .75, Margin = new Thickness(0, 0, 0, 16) });
        for (int i = 0; i < lines.Count; i++)
        {
            int index = i;
            var block = new TextBlock
            {
                Text = lines[i].Text, FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap,
                FontSize = fullscreen ? 30 : 23, LineHeight = fullscreen ? 40 : 30,
                Margin = new Thickness(0, 0, 0, lines[i].Text.Length == 0 ? 6 : 16),
                Foreground = synced ? LyricBrush(1) : Shade(0xF2)
            };
            if (synced)
            {
                block.Transitions = [new Avalonia.Animation.BrushTransition { Property = TextBlock.ForegroundProperty, Duration = TimeSpan.FromMilliseconds(260) }];
                block.Cursor = new Cursor(StandardCursorType.Hand);
                block.PointerPressed += (_, e) =>
                {
                    if (Seek.Maximum > 0) Seek.Value = Math.Min(Seek.Maximum, lyricLines[index].TimeMs / 1000.0);
                    lyricsManualScrollUntil = DateTime.MinValue;
                    e.Handled = true;
                };
            }
            lyricBlocks.Add(block);
            LyricsLines.Children.Add(block);
        }
        Dispatcher.UIThread.Post(() => UpdateLyricHighlight(jump: true), DispatcherPriority.Loaded);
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
        long pos = CurrentPositionMs() + 150; // light up a hair early
        int now = lyricLines.FindLastIndex(l => l.TimeMs <= pos);
        if (now == activeLyric && !jump) return;
        activeLyric = now;
        for (int i = 0; i < lyricBlocks.Count; i++) lyricBlocks[i].Foreground = LyricBrush(i == now ? 0 : i < now ? -1 : 1);
        if (DateTime.UtcNow < lyricsManualScrollUntil) return;
        double y = lyricBlocks[Math.Max(0, now)].Bounds.Y + LyricsLines.Margin.Top - LyricsScroll.Viewport.Height * .3;
        lyricsGlide.From = LyricsScroll.Offset.Y;
        lyricsGlide.To(Math.Clamp(y, 0, Math.Max(0, LyricsScroll.Extent.Height - LyricsScroll.Viewport.Height)), jump ? 1 : 520);
    }

    void LyricsScroll_Wheel(object? sender, PointerWheelEventArgs e)
    {
        lyricsManualScrollUntil = DateTime.UtcNow.AddSeconds(4); // let you read ahead, then follow again
        lyricsGlide.Stop();
    }

    /// <summary>The cover's most prominent colour, settled into a mid tone that lyrics read well on.</summary>
    static Color AccentFrom(byte[] image)
    {
        try
        {
            using var small = Bitmap.DecodeToWidth(new MemoryStream(image), 24);
            int w = small.PixelSize.Width, h = small.PixelSize.Height;
            var px = new byte[w * h * 4];
            var pin = GCHandle.Alloc(px, GCHandleType.Pinned);
            try { small.CopyPixels(new PixelRect(0, 0, w, h), pin.AddrOfPinnedObject(), px.Length, w * 4); } finally { pin.Free(); }
            bool rgba = small.Format == Avalonia.Platform.PixelFormats.Rgba8888;
            var bins = new (double W, double R, double G, double B)[12];
            double ar = 0, ag = 0, ab = 0;
            for (int i = 0; i < px.Length; i += 4)
            {
                double r = px[i + (rgba ? 0 : 2)], g = px[i + 1], b = px[i + (rgba ? 2 : 0)];
                ar += r; ag += g; ab += b;
                var c = Color.FromRgb((byte)r, (byte)g, (byte)b).ToHsl();
                double weight = c.S * (1 - Math.Abs(c.L - .5) * 1.6);
                if (weight <= .05) continue;
                ref var bin = ref bins[(int)(c.H / 30) % 12];
                bin = (bin.W + weight, bin.R + r * weight, bin.G + g * weight, bin.B + b * weight);
            }
            int n = w * h;
            var best = bins.MaxBy(x => x.W);
            var pick = (best.W > n * .04 ? Color.FromRgb((byte)(best.R / best.W), (byte)(best.G / best.W), (byte)(best.B / best.W)) : Color.FromRgb((byte)(ar / n), (byte)(ag / n), (byte)(ab / n))).ToHsl();
            return new HslColor(1, pick.H, pick.S < .12 ? pick.S : Math.Clamp(pick.S * 1.15, .35, .72), Math.Clamp(pick.L, .34, .46)).ToRgb();
        }
        catch { return Color.FromRgb(0x4A, 0x4A, 0x57); }
    }

    // ---- full screen ----
    bool fullscreen, fsControlsHidden;
    WindowState windowedState;
    readonly DispatcherTimer fsIdleTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    Point lastFsMouse;

    void Fullscreen_Click(object? sender, RoutedEventArgs e) => SetFullscreen(!fullscreen);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        // The green window button (or macOS itself) can enter or leave full screen too.
        if (change.Property == WindowStateProperty && loaded)
        {
            bool on = WindowState == WindowState.FullScreen;
            if (on != fullscreen && (!on || PlayerPanel.IsVisible)) SetFullscreen(on);
        }
    }

    void SetFullscreen(bool on)
    {
        if (on == fullscreen) return;
        fullscreen = on;
        if (on && WindowState != WindowState.FullScreen) { windowedState = WindowState; WindowState = WindowState.FullScreen; }
        else if (!on && WindowState == WindowState.FullScreen) WindowState = windowedState == WindowState.FullScreen ? WindowState.Normal : windowedState;
        ApplyFullscreenLayout(on);
        Fade(Root, 0, 1, 320);
        if (on)
        {
            FullscreenBackdrop.IsVisible = true;
            Anim(FullscreenBackdrop, OpacityProperty, 1, 420);
            if (cfg.FullscreenVideos) _ = LoadVideoAsync(nowPlaying);
            Dispatcher.UIThread.Post(PrepareUpcoming, DispatcherPriority.Background);
        }
        else
        {
            StopVideo();
            Anim(FullscreenBackdrop, OpacityProperty, 0, 260, () => FullscreenBackdrop.IsVisible = false);
        }
    }

    void ApplyFullscreenLayout(bool on)
    {
        foreach (var c in new Control[] { DragStrip, SettingsBtn, ProviderSelector, LibraryGlass, LibraryPanel, PlayerGlass, Ambient }) c.IsVisible = !on;
        Grid.SetRow(MainGrid, on ? 0 : 1);
        Grid.SetRowSpan(MainGrid, on ? 2 : 1);
        MainGrid.Margin = on ? default : new Thickness(16, 0, 16, 16);
        Grid.SetColumn(PlayerPanel, on ? 0 : 2);
        Grid.SetColumnSpan(PlayerPanel, on ? 3 : 1);
        PlayerContentHost.Padding = on ? new Thickness(48, 40, 48, 32) : new Thickness(28, 14);
        PlayerLayout.VerticalAlignment = on ? VerticalAlignment.Stretch : VerticalAlignment.Center;
        PlayerLayout.MaxWidth = on ? double.PositiveInfinity : 420;
        PlayerLayout.RowDefinitions[0].Height = on ? GridLength.Star : GridLength.Auto;
        PlayerControls.MaxWidth = on ? 760 : double.PositiveInfinity;
        PlayerControls.Margin = on ? new Thickness(0, 12, 0, 0) : default;
        TitleText.FontSize = on ? 34 : 24;
        ArtistText.FontSize = on ? 19 : 15;
        Stage.VerticalAlignment = on ? VerticalAlignment.Stretch : VerticalAlignment.Center;
        ApplyLyricsMode();
        Still(NowPlayingStack, OpacityProperty);
        NowPlayingStack.Opacity = lyricsOpen && !on ? 0 : 1;
        Still(FsLyricsShade, OpacityProperty);
        FsLyricsShade.Opacity = lyricsOpen && on ? 1 : 0;
        FullscreenBtn.Content = Ic(on ? "IcExitFullscreen" : "IcFullscreen");
        ToolTip.SetTip(FullscreenBtn, on ? "Exit full screen (F / Esc)" : "Full screen (F)");
        SetOn(FullscreenBtn, on);
        SizeFullscreenArt();
        PointerMoved -= Fullscreen_PointerMoved;
        fsIdleTimer.Tick -= FsIdle_Tick;
        fsIdleTimer.Stop();
        ShowFullscreenControls();
        if (!on) return;
        PointerMoved += Fullscreen_PointerMoved;
        fsIdleTimer.Tick += FsIdle_Tick;
        fsIdleTimer.Start();
    }

    void PlayerPanel_SizeChanged(object? sender, SizeChangedEventArgs e) => SizeFullscreenArt();

    void SizeFullscreenArt()
    {
        double size = fullscreen ? Math.Clamp(Math.Min(PlayerPanel.Bounds.Height * .46, PlayerPanel.Bounds.Width * .42), 244, 560) : 244;
        ArtBox.Width = ArtBox.Height = size;
        ArtBox.CornerRadius = new CornerRadius(fullscreen ? 32 : 28);
    }

    void Fullscreen_PointerMoved(object? sender, PointerEventArgs e)
    {
        var p = e.GetPosition(this);
        if (Math.Abs(p.X - lastFsMouse.X) < 2 && Math.Abs(p.Y - lastFsMouse.Y) < 2) return;
        lastFsMouse = p;
        ShowFullscreenControls();
        fsIdleTimer.Stop();
        fsIdleTimer.Start();
    }

    void FsIdle_Tick(object? sender, EventArgs e)
    {
        if (!fullscreen || !playing || !cfg.FullscreenAutoHide || PlayerControls.IsPointerOver || seekDragging) return;
        fsIdleTimer.Stop();
        fsControlsHidden = true;
        Anim(PlayerControls, OpacityProperty, 0, 500);
        // With the controls gone, ease the cover down into the screen's real centre.
        Anim(StageLift, TranslateTransform.YProperty, (PlayerControls.Bounds.Height + PlayerControls.Margin.Top) / 2, 900);
        Cursor = new Cursor(StandardCursorType.None);
    }

    void ShowFullscreenControls()
    {
        Cursor = Cursor.Default;
        if (!fsControlsHidden) return;
        fsControlsHidden = false;
        Anim(PlayerControls, OpacityProperty, 1, 220);
        Anim(StageLift, TranslateTransform.YProperty, 0, 450);
    }

    // ---- music video backdrop ----
    VideoBackdrop? video;
    Track? videoTrack;
    string? videoId;
    int videoRequest;
    bool videoReady, videoPaused, videoFallbackTried;
    DispatcherTimer? videoSyncTimer;

    async Task LoadVideoAsync(Track? track)
    {
        StopVideo();
        int request = ++videoRequest;
        videoTrack = track;
        if (track == null) return;
        try
        {
            if (await MusicVideo.FindIdAsync(track) is not { } id || request != videoRequest) return;
            if (await MusicVideo.DownloadAsync(id) is not { } path || request != videoRequest || !fullscreen) return;
            videoId = id;
            videoFallbackTried = false;
            OpenVideo(path);
        }
        catch (Exception ex) { AudioEngine.Log("Music video failed: " + ex.Message); } // the blurred cover stays
    }

    void OpenVideo(string path)
    {
        if (video == null)
        {
            video = new VideoBackdrop(FsVideo);
            video.FirstFrame += () =>
            {
                if (!fullscreen) { StopVideo(); return; }
                videoReady = true;
                videoPaused = false;
                SyncVideo(force: true);
                ShowVideoLayer(true);
            };
            // Shorter than the song: the blurred cover takes over again.
            video.Ended += () => { videoReady = false; ShowVideoLayer(false); };
            video.Failed += async () =>
            {
                StopVideo();
                if (videoFallbackTried || videoId == null || !fullscreen) return;
                videoFallbackTried = true;
                int request = videoRequest;
                if (await MusicVideo.DownloadAsync(videoId, fallbackFormat: true) is { } other && request == videoRequest && fullscreen) OpenVideo(other);
            };
            videoSyncTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            videoSyncTimer.Tick += (_, _) => SyncVideo();
        }
        videoReady = false;
        video.Open(path);
        videoSyncTimer!.Start();
    }

    void StopVideo()
    {
        videoRequest++;
        videoTrack = null;
        videoReady = false;
        videoSyncTimer?.Stop();
        video?.Stop();
        Still(FsVideo, OpacityProperty);
        Still(FsArtLayer, OpacityProperty);
        FsVideo.Opacity = 0;
        FsArtLayer.Opacity = 1;
    }

    void ShowVideoLayer(bool show)
    {
        Anim(FsVideo, OpacityProperty, show ? 1 : 0, 900);
        Anim(FsArtLayer, OpacityProperty, show ? 0 : 1, 900);
    }

    // Keeps the silent video in step with the song: same position, play/pause together.
    void SyncVideo(bool force = false)
    {
        if (!videoReady || !fullscreen || video == null) return;
        long pos = CurrentPositionMs();
        if (video.LengthMs > 0 && pos < video.LengthMs - 250 && (force || Math.Abs(video.TimeMs - pos) > 900)) video.TimeMs = pos;
        if (videoPaused == playing) { videoPaused = !playing; video.SetPaused(videoPaused); }
    }
}
