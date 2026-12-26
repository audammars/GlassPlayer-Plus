using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Path = System.IO.Path;

namespace GlassPlayer;

/// <summary>
/// "GlassPlayer --selftest folder" drives the real window: plays generated tones, opens every
/// view, saves screenshots and writes report.txt. The build on GitHub runs it on a real Mac.
/// Set GLASSPLAYER_DATA first, so your own library isn't touched.
/// </summary>
sealed class SelfTest(MainWindow w, string folder)
{
    readonly StringBuilder report = new();
    int failures;

    void Say(string line)
    {
        Console.WriteLine(line);
        report.AppendLine(line);
        File.WriteAllText(Path.Combine(folder, "report.txt"), report.ToString());
    }

    /// <summary>A failed optional check (one that needs somebody else's website) doesn't fail the run.</summary>
    async Task Check(string name, Func<Task<string>> test, bool optional = false)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            var result = await test().WaitAsync(TimeSpan.FromSeconds(120));
            Say($"PASS  {name}: {result} ({watch.Elapsed.TotalSeconds:0.0} s)");
        }
        catch (Exception ex)
        {
            if (!optional) failures++;
            Say($"{(optional ? "WARN" : "FAIL")}  {name}: {ex.Message}");
        }
    }

    static void Need(bool ok, string otherwise) { if (!ok) throw new Exception(otherwise); }

    static async Task Until(Func<bool> ready, int seconds, string otherwise)
    {
        for (int i = 0; i < seconds * 20; i++) { if (ready()) return; await Task.Delay(50); }
        throw new Exception(otherwise);
    }

    void Shot(string name, Window? window = null)
    {
        window ??= w;
        using var bmp = new RenderTargetBitmap(new PixelSize((int)window.Bounds.Width, (int)window.Bounds.Height));
        bmp.Render(window);
        bmp.Save(Path.Combine(folder, name + ".png"), PngBitmapEncoderOptions.Default);
        // On the Mac also photograph the real screen, exactly as a person would see it.
        if (OperatingSystem.IsMacOS()) Process.Start("/usr/sbin/screencapture", ["-x", Path.Combine(folder, name + "-screen.png")])?.WaitForExit(8000);
    }

    public async Task RunAsync()
    {
        try
        {
            Directory.CreateDirectory(folder);
            Need(Environment.GetEnvironmentVariable("GLASSPLAYER_DATA") != null, "Set GLASSPLAYER_DATA to a test folder first.");
            Say($"{System.Runtime.InteropServices.RuntimeInformation.OSDescription} {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}");
            await Steps();
        }
        catch (Exception ex) { failures++; Say("FAIL  self-test stopped: " + ex); }
        Say(failures == 0 ? "ALL REQUIRED CHECKS PASSED" : $"{failures} CHECK(S) FAILED");
        Environment.Exit(failures == 0 ? 0 : 1);
    }

    async Task Steps()
    {
        await Task.Delay(1200);
        var demo = MakeDemo();
        Shot("1-empty");
        w.TestAddDemo(demo);
        await Task.Delay(900);
        Shot("2-library");

        await Check("window text", async () =>
        {
            await Task.Yield();
            var texts = w.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
            Need(texts.Contains("Late Night Drive"), "the playlist isn't in the list");
            return "playlists are listed";
        });
        await Check("audio engine", async () => { await Until(() => w.TestEngine.Ready, 30, "VLC didn't start"); return "VLC started"; });
        await Check("play a song", async () =>
        {
            w.TestOpenPlaylist();
            await w.TestPlay(demo[0]);
            await Until(() => w.TestEngine.TimeMs > 1500, 15, $"position stayed at {w.TestEngine.TimeMs} ms");
            Need(w.TestEngine.LengthMs > 10000, "length is unknown");
            return $"at {w.TestEngine.TimeMs} of {w.TestEngine.LengthMs} ms";
        });
        await Task.Delay(1000);
        Shot("3-playing");
        await Check("pause, seek, resume", async () =>
        {
            w.MiniTogglePlay();
            await Task.Delay(600);
            long at = w.TestEngine.TimeMs;
            await Task.Delay(800);
            Need(Math.Abs(w.TestEngine.TimeMs - at) < 200, "it kept playing while paused");
            Need(!w.MiniIsPlaying, "the button still shows playing");
            w.MiniTogglePlay();
            w.TestSeek(9);
            await Until(() => w.TestEngine.TimeMs > 9300, 8, $"seek went to {w.TestEngine.TimeMs} ms");
            return "paused, jumped to 0:09, resumed";
        });
        await Check("crossfade into the next song", async () =>
        {
            w.TestCrossfade(3);
            w.TestSeek(16);
            await Until(() => w.TestEngine.IsCrossfading, 12, "no crossfade started");
            await Until(() => w.MiniTrack == demo[1] && w.TestEngine.TimeMs > 1000, 10, "the next song didn't start");
            w.TestCrossfade(0);
            return "second song took over";
        });
        await Check("lyrics view", async () =>
        {
            w.TestLyrics();
            await Task.Delay(1500);
            Shot("4-lyrics");
            return "opened";
        });
        await Check("mini player", async () =>
        {
            w.TestMini(true);
            await Task.Delay(900);
            Need(w.TestMiniWindow is { IsVisible: true } && !w.IsVisible, "the mini player isn't showing");
            Shot("5-mini", w.TestMiniWindow);
            w.TestMini(false);
            await Task.Delay(500);
            Need(w.IsVisible && w.TestMiniWindow == null, "the full window didn't come back");
            return "opened and closed";
        });
        await Check("full screen", async () =>
        {
            w.TestFullscreen(true);
            await Until(() => w.WindowState == WindowState.FullScreen, 8, "the window didn't go full screen");
            await Task.Delay(2500);
            Need(w.TestIsFullscreen, "it dropped out of full screen");
            Shot("6-fullscreen");
            w.TestFullscreen(false);
            await Until(() => w.WindowState != WindowState.FullScreen, 8, "the window stayed full screen");
            await Task.Delay(2000);
            Need(!w.TestIsFullscreen, "it went back into full screen");
            return "entered and left";
        });
        await Check("settings", async () =>
        {
            w.TestSettings(true);
            await Task.Delay(900);
            Shot("7-settings");
            w.TestSettings(false);
            await Task.Delay(500);
            return "opened";
        });
        await Check("saving", async () =>
        {
            await Task.Yield();
            Need(File.Exists(Path.Combine(AppPaths.Local, "library.json")), "library.json is missing");
            return AppPaths.Local;
        });

        if (OperatingSystem.IsMacOS())
        {
            await Check("Keychain", async () =>
            {
                await Task.Yield();
                const string store = "/selftest/glassplayer-selftest.dat";
                foreach (var value in new[] { "first ✓", "second, longer value" })
                {
                    Secrets.Save(store, value);
                    Secrets.ForgetMemory();
                    Need(Secrets.Exists(store) && Secrets.Load(store) == value, "the saved value didn't come back");
                }
                Secrets.Delete(store);
                Need(!Secrets.Exists(store), "it wasn't deleted");
                return "saved, changed, read back, deleted";
            });
            await Check("media keys", async () =>
            {
                Need(w.TestMedia != null, "not available");
                bool before = w.MiniIsPlaying;
                w.TestMedia!.Simulate("toggle:");
                await Until(() => w.MiniIsPlaying != before, 3, "play/pause did nothing");
                w.TestMedia.Simulate("toggle:");
                await Until(() => w.MiniIsPlaying == before, 3, "play/pause did nothing the second time");
                return "play/pause works";
            });
        }
        await Check("music video decoding", async () =>
        {
            var target = new Image();
            var video = new VideoBackdrop(target);
            bool frame = false;
            video.FirstFrame += () => frame = true;
            var file = Path.Combine(folder, "demo", "clip.y4m");
            WriteClip(file);
            video.Open(file);
            await Until(() => frame, 10, "no picture arrived");
            video.Stop();
            return $"{((WriteableBitmap)target.Source!).PixelSize} frames";
        });

        // These depend on other companies' servers, which sometimes refuse computers in data centres.
        await Check("yt-dlp", async () => { await Dlp.EnsureAsync(); return "version " + (await Dlp.RunAsync("--version")).Trim(); });
        await Check("a refused YouTube stream is retried as a download", async () =>
        {
            var song = (await w.TestSearch("YouTube Music", "daft punk one more time"))[0];
            Need(await w.TestRefusedStream(song), "it gave up");
            await Until(() => w.TestEngine.TimeMs > 1000, 30, "the download didn't play");
            return "playing";
        }, optional: true);
        foreach (var name in new[] { "YouTube Music", "SoundCloud" })
        {
            List<Track> found = [];
            await Check("search " + name, async () => { found = await w.TestSearch(name, "daft punk one more time"); Need(found.Count > 0, "nothing found"); return $"{found.Count} songs"; }, optional: true);
            if (found.Count == 0) continue;
            await Check("stream from " + name, async () =>
            {
                await w.TestPlay(found[0]);
                try { await Until(() => w.MiniTrack == found[0] && w.TestEngine.TimeMs > 1500, 60, ""); }
                catch { throw new Exception("it didn't start: " + w.TestStatus); }
                return $"playing '{found[0].Title}'";
            }, optional: true);
        }
        await Check("online lyrics", async () =>
        {
            var l = await Lyrics.GetAsync("Get Lucky", "Daft Punk", 0, default);
            Need(l is { Lines.Count: > 0 }, "none found");
            return $"{l!.Lines.Count} lines";
        }, optional: true);
        if (OperatingSystem.IsMacOS()) await Check("SoundCloud sign-in page", async () =>
        {
            var login = new SoundCloudLoginWindow();
            login.Show();
            try { await Until(() => login.CanReadCookies, 20, "the built-in web page has no cookie access"); return "opened"; }
            finally { login.Close(); }
        });
    }

    // ---- made-up songs, so no real music is needed ----
    List<Track> MakeDemo()
    {
        var dir = Directory.CreateDirectory(Path.Combine(folder, "demo")).FullName;
        (string Title, string Artist, string A, string B)[] songs =
            [("Neon Harbor", "Glass Tides", "#FF5F6D", "#3A1C71"), ("Paper Moons", "Olive & June", "#43CEA2", "#185A9D"), ("Slow Orbit", "Night Cartel", "#F7971E", "#8E2DE2"), ("Velvet Static", "Glass Tides", "#36D1DC", "#5B2A86")];
        var tracks = new List<Track>();
        for (int i = 0; i < songs.Length; i++)
        {
            var s = songs[i];
            var wav = Path.Combine(dir, s.Title + ".wav");
            WriteTone(wav, 20, 220 * Math.Pow(1.26, i));
            var cover = new Border
            {
                Width = 400, Height = 400,
                Background = new LinearGradientBrush { EndPoint = RelativePoint.BottomRight, GradientStops = { new GradientStop(Color.Parse(s.A), 0), new GradientStop(Color.Parse(s.B), 1) } },
                Child = new Ellipse { Width = 190, Height = 190, Fill = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)), Margin = new Thickness(i * 40, 30, 0, 0) }
            };
            cover.Measure(new Size(400, 400));
            cover.Arrange(new Rect(0, 0, 400, 400));
            var art = Path.Combine(dir, s.Title + ".png");
            using (var bmp = new RenderTargetBitmap(new PixelSize(400, 400))) { bmp.Render(cover); bmp.Save(art, PngBitmapEncoderOptions.Default); }
            tracks.Add(LocalFiles.ToTrack(wav) with { Title = s.Title, Artist = s.Artist, Art = art, DurationMs = 20000 });
        }
        return tracks;
    }

    static void WriteTone(string path, int seconds, double hz)
    {
        const int rate = 44100;
        int bytes = rate * seconds * 2;
        using var o = new BinaryWriter(File.Create(path));
        o.Write("RIFF"u8); o.Write(36 + bytes); o.Write("WAVEfmt "u8); o.Write(16); o.Write((short)1); o.Write((short)1);
        o.Write(rate); o.Write(rate * 2); o.Write((short)2); o.Write((short)16); o.Write("data"u8); o.Write(bytes);
        for (int i = 0; i < rate * seconds; i++) o.Write((short)(Math.Sin(i * hz * 2 * Math.PI / rate) * 3000));
    }

    static void WriteClip(string path)
    {
        using var o = File.Create(path);
        o.Write("YUV4MPEG2 W320 H180 F25:1 Ip A1:1 C420jpeg\n"u8);
        var frame = new byte[320 * 180 * 3 / 2];
        for (int n = 0; n < 75; n++) { Array.Fill(frame, (byte)(40 + n * 2)); o.Write("FRAME\n"u8); o.Write(frame); }
    }
}

public partial class MainWindow
{
    // The few private parts the self-test needs.
    internal AudioEngine TestEngine => engine!;
    internal MacMedia? TestMedia => media;
    internal MiniPlayerWindow? TestMiniWindow => mini;
    internal bool TestIsFullscreen => fullscreen;
    internal string? TestStatus => Status.Text;
    internal void TestCrossfade(int seconds) => cfg.CrossfadeSeconds = seconds;
    internal void TestSeek(double seconds) => Seek.Value = seconds;
    internal void TestFullscreen(bool on) => SetFullscreen(on);
    internal void TestSettings(bool on) => ToggleSettings(on);
    internal void TestMini(bool on) { if (on) EnterMiniPlayer(); else mini?.Close(); }
    internal Task<List<Track>> TestSearch(string service, string q) => providers[service].SearchAsync(q);
    internal async Task<bool> TestRefusedStream(Track t)
    {
        engine!.Release(0);
        streaming = (t, "http://127.0.0.1:9/refused");
        return await RetryAsDownloadAsync();
    }
    internal Task TestPlay(Track t) => PlayAsync(t);
    internal void TestAddDemo(List<Track> tracks)
    {
        AddToLibrary(tracks);
        savedPlaylists.Add(new SavedPlaylist { Name = "Late Night Drive", Tracks = tracks.ToList() });
        savedPlaylists.Add(new SavedPlaylist { Name = "Sunday Slow", Tracks = tracks.Skip(1).ToList() });
        savedPlaylists.Add(new SavedPlaylist { Name = "Focus", Tracks = tracks.Skip(2).ToList() });
        ShowPlaylists();
    }
    internal void TestOpenPlaylist() => OpenPlaylist(savedPlaylists[^3]);
    internal void TestLyrics()
    {
        lyricsTrack = nowPlaying;
        ToggleLyrics(true);
        ShowLyricLines(Enumerable.Range(0, 14).Select(i => new LyricLine(i * 1500, $"Made-up lyric line number {i + 1}")).ToList(), synced: true);
    }
}
