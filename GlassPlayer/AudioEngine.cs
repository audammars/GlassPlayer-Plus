using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;
using LibVLCSharp.Shared;

namespace GlassPlayer;

/// <summary>
/// Plays songs. Uses VLC when it is ready (plays any format) and falls back to Windows' built-in player
/// if VLC is still loading, fails to start, or doesn't produce sound. Problems are logged to %LocalAppData%\GlassPlayer\audio.log.
/// Two VLC players take turns so one song can fade out while the next fades in (crossfade).
/// </summary>
/// <remarks>
/// Volume and fades are kept apart on purpose. Both players live in one Windows audio session,
/// so VLC's volume is shared between them: it always holds the same value (your volume) on both.
/// Fades use each player's own gain stage instead (VLC's equalizer preamp and bands, down to
/// -40 dB), which is per player and applies from the very first sample, so there are no pops.
/// </remarks>
class AudioEngine
{
    readonly Dispatcher ui;
    LibVLC? lib;
    LibVLCSharp.Shared.MediaPlayer? vlc;       // the song you hear (and see on the seek bar)
    LibVLCSharp.Shared.MediaPlayer? spare;     // fades the previous song out, then waits for the next one
    readonly Dictionary<LibVLCSharp.Shared.MediaPlayer, (Equalizer Eq, double Gain)> gains = new();
    System.Windows.Media.MediaPlayer? wpf;
    bool vlcReady, usingVlc, paused;
    string? current;
    int openId;
    double volume;

    readonly DispatcherTimer fadeTimer;
    LibVLCSharp.Shared.MediaPlayer? fadingOut;
    DateTime fadeOutStart; double fadeOutMs; double fadeOutFrom;
    DateTime fadeInStart; double fadeInMs;
    DateTime enforceVolumeUntil; // keep re-applying your volume until VLC's output has taken it

    public event Action? Ended;
    public event Action<string>? Failed;

    /// <summary>Extra VLC options (the automated tests use a quieter output).</summary>
    internal static string[] ExtraOptions = Array.Empty<string>();

    public AudioEngine(Dispatcher ui, double volume)
    {
        this.ui = ui;
        this.volume = volume;
        fadeTimer = new DispatcherTimer(DispatcherPriority.Normal, ui) { Interval = TimeSpan.FromMilliseconds(30) };
        fadeTimer.Tick += (_, _) => FadeStep();
        Task.Run(() => // VLC can take a while to load the first time, so never block the window on it
        {
            try
            {
                Core.Initialize();
                var l = new LibVLC(new[] { "--no-video", "--quiet" }.Concat(ExtraOptions).ToArray());
                // "Cancellation" is VLC noting a song was stopped or skipped: normal, not an error.
                l.Log += (_, e) => { if (e.Level == LogLevel.Error && !e.Message.Contains("Cancellation")) Log(e.Message); };
                var a = MakePlayer(l);
                var b = MakePlayer(l);
                ui.InvokeAsync(() =>
                {
                    lib = l; vlc = a; spare = b;
                    vlcReady = true;
                });
            }
            catch (Exception ex) { Log("VLC failed to start: " + ex); }
        });
    }

    LibVLCSharp.Shared.MediaPlayer MakePlayer(LibVLC l)
    {
        var p = new LibVLCSharp.Shared.MediaPlayer(l);
        var eq = new Equalizer();
        gains[p] = (eq, 1);
        SetGain(p, 1);
        // Only the active player reports: a song that is fading out must not skip the queue.
        p.EndReached += (_, _) => ui.InvokeAsync(() => { if (usingVlc && ReferenceEquals(p, vlc)) Ended?.Invoke(); });
        p.EncounteredError += (_, _) => ui.InvokeAsync(() => { if (usingVlc && ReferenceEquals(p, vlc)) Fallback("VLC reported an error"); });
        // The output is (re)created when a song starts: give it your volume right away.
        p.Playing += (_, _) => ui.InvokeAsync(() => { ApplyVolume(); enforceVolumeUntil = DateTime.UtcNow.AddSeconds(2); fadeTimer.Start(); });
        return p;
    }

    /// <summary>The player's own loudness, 0..1 (1 = untouched). Works before and during playback.</summary>
    void SetGain(LibVLCSharp.Shared.MediaPlayer p, double factor)
    {
        if (!gains.TryGetValue(p, out var g)) return;
        factor = Math.Clamp(factor, 0, 1);
        if (Math.Abs(g.Gain - factor) < 0.002 && factor is not (0 or 1)) return;
        // Preamp covers 0 to -20 dB; the bands take it the rest of the way to -40 dB.
        double db = 20 * Math.Log10(Math.Max(factor, 0.01));
        float pre = (float)Math.Max(db, -20), band = (float)Math.Min(0, db - pre);
        try
        {
            g.Eq.SetPreamp(pre);
            for (uint i = 0; i < g.Eq.BandCount; i++) g.Eq.SetAmp(band, i);
            p.SetEqualizer(g.Eq);
        }
        catch { }
        gains[p] = (g.Eq, factor);
    }

    double GainOf(LibVLCSharp.Shared.MediaPlayer p) => gains.TryGetValue(p, out var g) ? g.Gain : 1;

    int Vol() => (int)Math.Round(Math.Clamp(volume, 0, 1) * 100);

    // Same volume on both players (they share it anyway), so neither can drag the other down.
    void ApplyVolume()
    {
        int v = Vol();
        foreach (var p in new[] { vlc, spare })
            if (p != null && p.Volume != v) { try { p.Volume = v; } catch { } }
    }

    static void Log(string msg)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlassPlayer");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "audio.log"), $"{DateTime.Now:HH:mm:ss} {msg}\n");
        }
        catch { }
    }

    /// <summary>
    /// Lets the current song fade out over <paramref name="ms"/> while the next one loads.
    /// Call before <see cref="Open"/>; 0 stops it at once.
    /// </summary>
    public void Release(int ms)
    {
        openId++;
        if (!usingVlc || vlc == null || spare == null || ms <= 0 || paused || !vlc.IsPlaying)
        {
            StopCurrent();
            return;
        }
        wpf?.Stop();
        StopFadeOut(); // a still-fading older song goes silent now
        fadingOut = vlc;
        fadeOutFrom = GainOf(vlc);
        fadeOutStart = DateTime.UtcNow;
        fadeOutMs = ms;
        (vlc, spare) = (spare, vlc); // the spare becomes the player for the next song
        fadeTimer.Start();
    }

    /// <param name="fadeInMs">Rise from silence over this long (crossfade); 0 = full volume at once.</param>
    public void Open(string pathOrUrl, int fadeInMs = 0)
    {
        current = pathOrUrl;
        paused = false;
        int id = ++openId;
        if (vlcReady && vlc != null && lib != null)
        {
            try { vlc.Stop(); } catch { }
            wpf?.Stop();
            usingVlc = true;
            fadeInMs = Math.Max(0, fadeInMs);
            fadeInStart = DateTime.UtcNow;
            this.fadeInMs = fadeInMs;
            SetGain(vlc, fadeInMs > 0 ? 0 : 1); // set before playing: the first sample already obeys it
            ApplyVolume();
            enforceVolumeUntil = DateTime.UtcNow.AddSeconds(10);
            fadeTimer.Start();
            var type = pathOrUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? FromType.FromLocation : FromType.FromPath;
            using var media = new Media(lib, pathOrUrl, type);
            if (!vlc.Play(media)) { Fallback("VLC refused to play"); return; }
            var t = new DispatcherTimer(DispatcherPriority.Normal, ui) { Interval = TimeSpan.FromSeconds(6) };
            t.Tick += (_, _) =>
            {
                t.Stop();
                if (id == openId && usingVlc && !paused && vlc != null && !vlc.IsPlaying && vlc.Time <= 0) Fallback("VLC did not start playing");
            };
            t.Start();
        }
        else { StopCurrent(); PlayWpf(pathOrUrl); }
    }

    void FadeStep()
    {
        var now = DateTime.UtcNow;
        bool busy = false;
        if (fadingOut != null)
        {
            double k = (now - fadeOutStart).TotalMilliseconds / fadeOutMs;
            if (k >= 1) StopFadeOut();
            else
            {
                // Equal-power curve: the sum of both songs stays about as loud as one.
                SetGain(fadingOut, fadeOutFrom * Math.Cos(k * Math.PI / 2));
                busy = true;
            }
        }
        if (fadeInMs > 0 && usingVlc && vlc != null)
        {
            // Hold the ramp until audio is actually playing, so a slow-loading stream still fades in.
            if (!vlc.IsPlaying || vlc.Time <= 0) { fadeInStart = now; busy = true; }
            else
            {
                double k = (now - fadeInStart).TotalMilliseconds / fadeInMs;
                if (k >= 1) { SetGain(vlc, 1); fadeInMs = 0; }
                else { SetGain(vlc, Math.Sin(k * Math.PI / 2)); busy = true; }
            }
        }
        if (now < enforceVolumeUntil)
        {
            // VLC only accepts a volume once its output exists (a moment after a song starts).
            if (usingVlc) ApplyVolume();
            busy = true;
        }
        if (!busy) fadeTimer.Stop();
    }

    void StopFadeOut()
    {
        var p = fadingOut;
        fadingOut = null;
        if (p == null) return;
        // Stopping VLC can block briefly; keep the UI thread free.
        Task.Run(() => { try { p.Stop(); } catch { } });
    }

    /// <summary>True while a previous song is still fading out.</summary>
    public bool IsCrossfading => fadingOut != null;

    void Fallback(string why)
    {
        Log("Using Windows player instead: " + why);
        try { vlc?.Stop(); } catch { }
        if (current != null) PlayWpf(current);
    }

    void PlayWpf(string path)
    {
        usingVlc = false;
        if (wpf == null)
        {
            wpf = new System.Windows.Media.MediaPlayer();
            wpf.MediaEnded += (_, _) => { if (!usingVlc) Ended?.Invoke(); };
            wpf.MediaFailed += (_, e) => { Log("Windows player failed: " + e.ErrorException.Message); Failed?.Invoke("Couldn't play this track: " + e.ErrorException.Message); };
        }
        wpf.Volume = volume;
        wpf.Open(new Uri(path));
        wpf.Play();
    }

    void StopCurrent()
    {
        StopFadeOut();
        fadeInMs = 0;
        try { vlc?.Stop(); } catch { }
        wpf?.Stop();
    }

    public void SetPaused(bool p)
    {
        paused = p;
        if (p) StopFadeOut(); // pausing mid-crossfade: the old song ends now
        if (usingVlc)
        {
            vlc?.SetPause(p);
            if (!p) { enforceVolumeUntil = DateTime.UtcNow.AddSeconds(1); fadeTimer.Start(); }
        }
        else if (p) wpf?.Pause();
        else wpf?.Play();
    }

    public void Stop() { openId++; paused = false; StopCurrent(); }

    /// <summary>True when the built-in player is the one making sound (so it can crossfade).</summary>
    public bool CanCrossfade => vlcReady && usingVlc;

    /// <summary>The active song's own loudness during a fade (0..1); for diagnostics and tests.</summary>
    internal double ActiveGain => vlc != null ? GainOf(vlc) : 1;
    internal double FadingGain => fadingOut != null ? GainOf(fadingOut) : 0;

    public long TimeMs
    {
        get => usingVlc ? (vlc?.Time ?? 0) : (long)(wpf?.Position.TotalMilliseconds ?? 0);
        set
        {
            if (usingVlc) { if (vlc != null) vlc.Time = value; }
            else if (wpf != null) wpf.Position = TimeSpan.FromMilliseconds(value);
        }
    }

    public long LengthMs => usingVlc
        ? (vlc?.Length ?? 0)
        : (wpf != null && wpf.NaturalDuration.HasTimeSpan ? (long)wpf.NaturalDuration.TimeSpan.TotalMilliseconds : 0);

    public double Volume
    {
        set
        {
            volume = value;
            ApplyVolume();
            enforceVolumeUntil = DateTime.UtcNow.AddMilliseconds(600);
            fadeTimer.Start();
            if (wpf != null) wpf.Volume = value;
        }
    }
}
