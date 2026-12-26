using System.Runtime.InteropServices;
using Avalonia.Threading;
using LibVLCSharp.Shared;

namespace GlassPlayer;

/// <summary>Finds the copy of VLC inside the Mac app, so nothing has to be installed.</summary>
static class Vlc
{
    [DllImport("libc")] static extern int setenv(string name, string value, int overwrite);
    static readonly object Gate = new();
    static bool ready;

    public static void Initialize()
    {
        lock (Gate)
        {
            if (ready) return;
            if (OperatingSystem.IsMacOS())
            {
                // GlassPlayer+.app/Contents/Resources/vlc (put there by build-mac.sh); else an installed VLC.
                string root = new[] { Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../Resources/vlc")), "/Applications/VLC.app/Contents/MacOS" }
                    .First(p => File.Exists(Path.Combine(p, "lib", "libvlc.dylib")));
                string lib = Path.Combine(root, "lib");
                // VLC reads the real process environment, which .NET's own setter doesn't touch on a Mac.
                setenv("VLC_PLUGIN_PATH", Path.Combine(root, "plugins"), 1);
                NativeLibrary.Load(Path.Combine(lib, "libvlccore.dylib"));
                IntPtr vlc = NativeLibrary.Load(Path.Combine(lib, "libvlc.dylib"));
                try { NativeLibrary.SetDllImportResolver(typeof(LibVLC).Assembly, (name, _, _) => name.Contains("vlc") && !name.Contains("core") ? vlc : IntPtr.Zero); }
                catch (InvalidOperationException) { } // LibVLCSharp already has one
                Core.Initialize(lib);
            }
            else Core.Initialize();
            ready = true;
        }
    }
}

/// <summary>
/// Plays songs with VLC. Two players take turns so one song can fade out while the next fades
/// in. Fades use each player's own equalizer gain, separate from your volume (as on Windows).
/// </summary>
class AudioEngine
{
    LibVLC? lib;
    MediaPlayer? vlc, spare;   // the song you hear; the one fading out or waiting
    readonly Dictionary<MediaPlayer, (Equalizer Eq, double Gain)> gains = new();
    bool paused;
    int openId;
    double volume;
    (string Url, int FadeIn)? waiting; // a song asked for while VLC was still loading

    readonly DispatcherTimer fadeTimer = new() { Interval = TimeSpan.FromMilliseconds(30) };
    MediaPlayer? fadingOut;
    DateTime fadeOutStart, fadeInStart, enforceVolumeUntil;
    double fadeOutMs, fadeOutFrom, fadeInMs;

    public event Action? Ended;
    public event Action<string>? Failed;

    /// <summary>Extra VLC options (the self-test uses a silent output).</summary>
    static readonly string[] ExtraOptions = Environment.GetEnvironmentVariable("GLASSPLAYER_TEST_SILENT") == "1" ? ["--aout=adummy"] : [];

    public AudioEngine(double volume)
    {
        this.volume = volume;
        fadeTimer.Tick += (_, _) => FadeStep();
        Task.Run(() => // loading VLC can take a moment; never block the window on it
        {
            try
            {
                Vlc.Initialize();
                var l = new LibVLC(new[] { "--no-video", "--quiet" }.Concat(ExtraOptions).ToArray());
                l.Log += (_, e) => { if (e.Level == LogLevel.Error && !e.Message.Contains("Cancellation")) Log(e.Message); };
                Dispatcher.UIThread.Post(() =>
                {
                    vlc = MakePlayer(l); spare = MakePlayer(l); lib = l;
                    if (waiting is { } w) { waiting = null; Open(w.Url, w.FadeIn); }
                });
            }
            catch (Exception ex)
            {
                Log("VLC failed to start: " + ex);
                Dispatcher.UIThread.Post(() => Failed?.Invoke("The audio player couldn't start. Try reinstalling GlassPlayer+."));
            }
        });
    }

    MediaPlayer MakePlayer(LibVLC l)
    {
        var p = new MediaPlayer(l);
        gains[p] = (new Equalizer(), 1);
        SetGain(p, 1);
        // Only the active player reports: a song that is fading out must not skip the queue.
        p.EndReached += (_, _) => Dispatcher.UIThread.Post(() => { if (ReferenceEquals(p, vlc)) Ended?.Invoke(); });
        p.EncounteredError += (_, _) => Dispatcher.UIThread.Post(() => { if (ReferenceEquals(p, vlc)) Failed?.Invoke("Couldn't play this track. Try another one."); });
        p.Playing += (_, _) => Dispatcher.UIThread.Post(() => { ApplyVolume(); enforceVolumeUntil = DateTime.UtcNow.AddSeconds(2); fadeTimer.Start(); });
        return p;
    }

    void SetGain(MediaPlayer p, double factor)
    {
        var g = gains[p];
        factor = Math.Clamp(factor, 0, 1);
        if (Math.Abs(g.Gain - factor) < 0.002 && factor is not (0 or 1)) return;
        // Preamp covers 0 to -20 dB; the bands take it the rest of the way to -40 dB.
        double db = 20 * Math.Log10(Math.Max(factor, 0.01));
        float pre = (float)Math.Max(db, -20), band = (float)Math.Min(0, db - pre);
        g.Eq.SetPreamp(pre);
        for (uint i = 0; i < g.Eq.BandCount; i++) g.Eq.SetAmp(band, i);
        p.SetEqualizer(g.Eq);
        gains[p] = (g.Eq, factor);
    }

    void ApplyVolume()
    {
        int v = (int)Math.Round(Math.Clamp(volume, 0, 1) * 100);
        foreach (var p in new[] { vlc, spare })
            if (p != null && p.Volume != v) p.Volume = v;
    }

    internal static void Log(string msg)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.Local);
            File.AppendAllText(Path.Combine(AppPaths.Local, "audio.log"), $"{DateTime.Now:HH:mm:ss} {msg}\n");
        }
        catch { }
    }

    /// <summary>Lets the current song fade out while the next one loads. 0 stops it at once.</summary>
    public void Release(int ms)
    {
        openId++;
        waiting = null;
        if (vlc == null || spare == null || ms <= 0 || paused || !vlc.IsPlaying) { StopCurrent(); return; }
        StopFadeOut();
        fadingOut = vlc;
        fadeOutFrom = gains[vlc].Gain;
        fadeOutStart = DateTime.UtcNow;
        fadeOutMs = ms;
        (vlc, spare) = (spare, vlc);
        fadeTimer.Start();
    }

    public void Open(string pathOrUrl, int fadeIn = 0)
    {
        paused = false;
        int id = ++openId;
        if (vlc == null || lib == null) { waiting = (pathOrUrl, fadeIn); return; }
        vlc.Stop();
        fadeInMs = Math.Max(0, fadeIn);
        fadeInStart = DateTime.UtcNow;
        SetGain(vlc, fadeInMs > 0 ? 0 : 1); // before playing: the first sample already obeys it
        ApplyVolume();
        enforceVolumeUntil = DateTime.UtcNow.AddSeconds(10);
        fadeTimer.Start();
        bool web = pathOrUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase);
        using var media = new Media(lib, pathOrUrl, web ? FromType.FromLocation : FromType.FromPath);
        if (!vlc.Play(media)) { Failed?.Invoke("Couldn't play this track. Try another one."); return; }
        DispatcherTimer.RunOnce(() =>
        {
            if (id == openId && !paused && vlc is { IsPlaying: false, Time: <= 0 }) Failed?.Invoke("This track didn't start. Try another one.");
        }, TimeSpan.FromSeconds(12));
    }

    void FadeStep()
    {
        var now = DateTime.UtcNow;
        bool busy = false;
        if (fadingOut != null)
        {
            double k = (now - fadeOutStart).TotalMilliseconds / fadeOutMs;
            if (k >= 1) StopFadeOut();
            else { SetGain(fadingOut, fadeOutFrom * Math.Cos(k * Math.PI / 2)); busy = true; } // equal-power curve
        }
        if (fadeInMs > 0 && vlc != null)
        {
            busy = true;
            // Hold the ramp until audio is actually playing, so a slow stream still fades in.
            if (!vlc.IsPlaying || vlc.Time <= 0) fadeInStart = now;
            else
            {
                double k = (now - fadeInStart).TotalMilliseconds / fadeInMs;
                SetGain(vlc, k >= 1 ? 1 : Math.Sin(k * Math.PI / 2));
                if (k >= 1) fadeInMs = 0;
            }
        }
        if (now < enforceVolumeUntil) { ApplyVolume(); busy = true; } // VLC takes a volume only once its output exists
        if (!busy) fadeTimer.Stop();
    }

    void StopFadeOut()
    {
        var p = fadingOut;
        fadingOut = null;
        if (p != null) Task.Run(p.Stop); // stopping can block briefly
    }

    void StopCurrent()
    {
        StopFadeOut();
        fadeInMs = 0;
        vlc?.Stop();
    }

    public void SetPaused(bool p)
    {
        paused = p;
        if (p) StopFadeOut();
        vlc?.SetPause(p);
        if (!p) { enforceVolumeUntil = DateTime.UtcNow.AddSeconds(1); fadeTimer.Start(); }
    }

    public bool IsCrossfading => fadingOut != null;
    public bool CanCrossfade => vlc != null;
    internal bool Ready => lib != null;
    public long TimeMs { get => vlc?.Time ?? 0; set { if (vlc != null) vlc.Time = value; } }
    public long LengthMs => vlc?.Length ?? 0;

    public double Volume
    {
        set { volume = value; ApplyVolume(); enforceVolumeUntil = DateTime.UtcNow.AddMilliseconds(600); fadeTimer.Start(); }
    }
}
