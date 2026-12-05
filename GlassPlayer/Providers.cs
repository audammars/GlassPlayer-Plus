using System.Text.RegularExpressions;
using System.Globalization;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Net.Http;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace GlassPlayer;

public record Track(string Id, string Title, string Artist, string? Art, string? Preview, string Source, string? OpenUri, int DurationMs = 0)
{
    public string DurationText => DurationMs > 0 ? $"{DurationMs / 60000}:{DurationMs / 1000 % 60:00}" : "";
}

public interface IProvider
{
    string Name { get; }
    bool Enabled { get; }
    Task<List<Track>> SearchAsync(string query);
    /// <summary>Returns a URL the built-in player can stream, or null if the track must be opened elsewhere.</summary>
    Task<string?> ResolveAsync(Track t);
}

/// <summary>
/// Settings like SPOTIFY_CLIENT_ID. Looked up in order: environment variable, your personal
/// %AppData%\GlassPlayer\config.json, the config.json next to the app, then the built-in default.
/// </summary>
static class Config
{
    // GlassPlayer+'s own Spotify app, so people just sign in with their Spotify account. A Client ID
    // identifies the app (it's not a secret; sign-in uses PKCE). While the Spotify app is in
    // development mode, only accounts added under User Management in its dashboard can sign in.
    static readonly Dictionary<string, string> builtIn = new() { ["SPOTIFY_CLIENT_ID"] = "767e2eb033c2432eb73d10fe722a1959" };

    public static readonly string UserFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GlassPlayer", "config.json");
    static readonly Dictionary<string, string> user = Load(UserFile);
    static readonly Dictionary<string, string> app = Load(Path.Combine(AppContext.BaseDirectory, "config.json"));

    static Dictionary<string, string> Load(string path)
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? new(); }
        catch { return new(); }
    }

    public static string? Get(string key)
    {
        var env = Environment.GetEnvironmentVariable(key);
        if (!string.IsNullOrWhiteSpace(env)) return env;
        if (user.TryGetValue(key, out var u) && !string.IsNullOrWhiteSpace(u)) return u;
        if (app.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v)) return v;
        return builtIn.TryGetValue(key, out var b) && !string.IsNullOrWhiteSpace(b) ? b : null;
    }
}

/// <summary>Downloaded songs are kept here briefly so replays are instant.</summary>
static class Cache
{
    public static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlassPlayer", "cache");

    public static string? Find(string key)
    {
        if (!Directory.Exists(Dir)) return null;
        return Directory.GetFiles(Dir, key + ".*").FirstOrDefault(f => !f.EndsWith(".part") && !f.EndsWith(".tmp") && !f.EndsWith(".ytdl"));
    }

    public static string PathFor(string key, string ext)
    {
        Directory.CreateDirectory(Dir);
        return Path.Combine(Dir, key + "." + ext);
    }

    public static void Cleanup()
    {
        try
        {
            if (!Directory.Exists(Dir)) return;
            foreach (var f in Directory.GetFiles(Dir))
                if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(f)).TotalDays > 3) File.Delete(f);
        }
        catch { }
    }
}

/// <summary>yt-dlp helper: downloaded once into %LocalAppData%\GlassPlayer\tools and refreshed every few days.</summary>
static class Dlp
{
    static readonly HttpClient Http = new();
    static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlassPlayer", "tools");
    // The unpacked build (yt-dlp_win.zip) starts in ~0.7 s; the single-file yt-dlp.exe unpacks
    // itself on every run (~1.6 s), which every song lookup paid for.
    static readonly string FastDir = Path.Combine(Dir, "yt-dlp");
    static readonly string FastExe = Path.Combine(FastDir, "yt-dlp.exe");
    static readonly string SingleExe = Path.Combine(Dir, "yt-dlp.exe");
    static string Exe => File.Exists(FastExe) ? FastExe : SingleExe;
    static Task? ensuring;

    /// <summary>Makes sure yt-dlp is installed (and refreshed every few days). Safe to call often.</summary>
    public static Task EnsureAsync()
    {
        lock (Http) return ensuring ??= EnsureCoreAsync().ContinueWith(t =>
        {
            if (t.IsFaulted) lock (Http) ensuring = null; // retry next time
            return t;
        }).Unwrap();
    }

    static async Task EnsureCoreAsync()
    {
        if (!File.Exists(FastExe))
        {
            try { await InstallFastAsync(); } catch { }
        }
        if (!File.Exists(Exe))
        {
            Directory.CreateDirectory(Dir);
            var bytes = await Http.GetByteArrayAsync("https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe");
            await File.WriteAllBytesAsync(SingleExe, bytes);
        }
        else if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(Exe)).TotalDays > 5)
        {
            try { await RunAsync("-U"); } catch { }
            try { File.SetLastWriteTimeUtc(Exe, DateTime.UtcNow); } catch { }
        }
    }

    static async Task InstallFastAsync()
    {
        Directory.CreateDirectory(Dir);
        string zip = Path.Combine(Dir, "yt-dlp_win.zip.part");
        string temp = Path.Combine(Dir, "yt-dlp.new");
        try
        {
            using (var s = await Http.GetStreamAsync("https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp_win.zip"))
            using (var f = File.Create(zip))
                await s.CopyToAsync(f);
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
            System.IO.Compression.ZipFile.ExtractToDirectory(zip, temp);
            if (!File.Exists(Path.Combine(temp, "yt-dlp.exe"))) throw new Exception("unexpected zip layout");
            if (Directory.Exists(FastDir)) Directory.Delete(FastDir, true);
            Directory.Move(temp, FastDir);
            try { File.Delete(SingleExe); } catch { } // replaced by the faster build
        }
        finally
        {
            try { File.Delete(zip); } catch { }
            try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch { }
        }
    }

    public static async Task<string> RunAsync(string args, bool allowPartial = false)
    {
        var psi = new ProcessStartInfo(Exe, args)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8
        };
        using var proc = Process.Start(psi)!;
        var err = proc.StandardError.ReadToEndAsync();
        var output = await proc.StandardOutput.ReadToEndAsync();
        await proc.WaitForExitAsync();
        if (proc.ExitCode != 0 && !(allowPartial && output.Length > 0))
        {
            var line = ((await err).Split('\n').LastOrDefault(l => l.Contains("ERROR")) ?? "").Trim();
            if (line.Length > 160) line = line[..160];
            throw new Exception(line.Length > 0 ? line : "Couldn't load this track. Try another one.");
        }
        return output;
    }

    /// <summary>Asks yt-dlp for a direct audio stream URL (no download). Null if none.</summary>
    public static async Task<string?> StreamUrlAsync(string url)
    {
        await EnsureAsync();
        var output = await RunAsync($"-g -f \"bestaudio[protocol^=http]/bestaudio\" --no-playlist --no-warnings \"{url}\"");
        var first = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
        return first != null && first.StartsWith("http") ? first : null;
    }

    /// <summary>Downloads the audio of a page to the cache and returns the local file path.</summary>
    static readonly Dictionary<string, Task<string>> downloads = new();

    public static Task<string> DownloadAsync(string url, string key)
    {
        if (Cache.Find(key) is { } hit) return Task.FromResult(hit);
        lock (downloads)
        {
            // One download per song at a time (playback and background caching share it).
            if (downloads.TryGetValue(key, out var running)) return running;
            var task = DownloadCoreAsync(url, key);
            downloads[key] = task;
            _ = task.ContinueWith(_ => { lock (downloads) downloads.Remove(key); });
            return task;
        }
    }

    static async Task<string> DownloadCoreAsync(string url, string key)
    {
        await EnsureAsync();
        Directory.CreateDirectory(Cache.Dir);
        await RunAsync($"-f \"bestaudio[ext=m4a]/bestaudio/18/best\" --no-playlist --no-warnings -q --no-progress -o \"{Path.Combine(Cache.Dir, key)}.%(ext)s\" \"{url}\"");
        return Cache.Find(key) ?? throw new Exception("Couldn't download this track.");
    }
}

/// <summary>SoundCloud without any API key: reads the public web client id, like the website itself does.</summary>
class SoundCloud : IProvider
{
    static readonly HttpClient Http = Make();
    static HttpClient Make()
    {
        var h = new HttpClient();
        h.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36");
        return h;
    }

    string? clientId;
    public string Name => "SoundCloud";
    public bool Enabled => true;

    /// <summary>Set while signed in to SoundCloud: lets streams use your account (e.g. Go+ tracks).</summary>
    public static string? OAuthToken { get; set; }

    Task<string>? clientIdTask;

    // Shared, so searches and song lookups running at the same time read the site only once.
    public Task<string> ClientIdAsync(bool refresh = false)
    {
        lock (Http)
        {
            if (refresh || clientIdTask == null || clientIdTask.IsFaulted || clientIdTask.IsCanceled)
                clientIdTask = FetchClientIdAsync(refresh);
            return clientIdTask;
        }
    }

    async Task<string> FetchClientIdAsync(bool refresh)
    {
        if (clientId != null && !refresh) return clientId;
        var html = await Http.GetStringAsync("https://soundcloud.com");
        var scripts = Regex.Matches(html, "<script[^>]+src=\"(https://[^\"]+\\.js)\"").Select(m => m.Groups[1].Value).Reverse().ToList();
        foreach (var url in scripts)
        {
            try
            {
                var js = await Http.GetStringAsync(url);
                var m = Regex.Match(js, "client_id\\s*[:=]\\s*\"([A-Za-z0-9]{32})\"");
                if (m.Success) return clientId = m.Groups[1].Value;
            }
            catch { }
        }
        throw new Exception("Couldn't reach SoundCloud.");
    }

    public async Task<List<Track>> SearchAsync(string q)
    {
        List<Track> list = new();
        try { list = await ApiSearchAsync(q); } catch { }
        if (list.Count == 0) list = await DlpSearchAsync(q); // fallback if the web API changes
        return list;
    }

    async Task<List<Track>> ApiSearchAsync(string q)
    {
        for (int attempt = 0; ; attempt++)
        {
            var cid = await ClientIdAsync(attempt > 0);
            var res = await Http.GetAsync($"https://api-v2.soundcloud.com/search/tracks?q={Uri.EscapeDataString(q)}&client_id={cid}&limit=30");
            if (attempt == 0 && !res.IsSuccessStatusCode) continue;
            res.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var list = new List<Track>();
            foreach (var t in doc.RootElement.GetProperty("collection").EnumerateArray())
                if (ParseTrack(t) is { } track) list.Add(track);
            return list;
        }
    }

    /// <summary>Turns a SoundCloud api-v2 track object into a Track. Null for previews/blocked/stubs.</summary>
    internal static Track? ParseTrack(JsonElement t)
    {
        try
        {
            if (!t.TryGetProperty("title", out var titleEl)) return null; // id-only stub
            if (t.TryGetProperty("policy", out var pol) && pol.GetString() is "SNIP" or "BLOCK") return null; // 30s previews / blocked
            // Prefer the plain MP3 stream; many newer tracks only offer HLS, which VLC also
            // streams. Encrypted (DRM) HLS variants are skipped.
            string? progressive = null, hls = null;
            int transcodings = 0;
            if (t.TryGetProperty("media", out var media) && media.TryGetProperty("transcodings", out var tr))
                foreach (var x in tr.EnumerateArray())
                {
                    transcodings++;
                    string? protocol = x.GetProperty("format").GetProperty("protocol").GetString();
                    if (protocol == "progressive") progressive ??= x.GetProperty("url").GetString();
                    else if (protocol == "hls") hls ??= x.GetProperty("url").GetString();
                }
            progressive ??= hls;
            // Only encrypted (DRM) streams: it can never play here, so don't offer it at all.
            if (progressive == null && transcodings > 0) return null;
            string auth = t.TryGetProperty("track_authorization", out var ta) ? ta.GetString() ?? "" : "";
            string? art = t.TryGetProperty("artwork_url", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
            if (art == null && t.GetProperty("user").TryGetProperty("avatar_url", out var av) && av.ValueKind == JsonValueKind.String) art = av.GetString();
            art = art?.Replace("-large", "-t500x500");
            string? page = t.TryGetProperty("permalink_url", out var pu) ? pu.GetString() : null;
            return new Track(t.GetProperty("id").GetRawText(), titleEl.GetString() ?? "",
                t.GetProperty("user").GetProperty("username").GetString() ?? "", art,
                progressive != null ? progressive + "|" + auth : "", "SoundCloud", page,
                t.TryGetProperty("duration", out var du) && du.TryGetInt32(out var dms) ? dms : 0);
        }
        catch { return null; }
    }

    async Task<List<Track>> DlpSearchAsync(string q)
    {
        await Dlp.EnsureAsync();
        var output = await Dlp.RunAsync($"-j --no-warnings \"scsearch10:{q.Replace("\"", "")}\"");
        var list = new List<Track>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                using var d = JsonDocument.Parse(line);
                var e = d.RootElement;
                string? S(string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                list.Add(new Track(e.GetProperty("id").ToString(), S("title") ?? "", S("uploader") ?? "", S("thumbnail"), "", Name, S("webpage_url"),
                    e.TryGetProperty("duration", out var du) && du.ValueKind == JsonValueKind.Number ? (int)(du.GetDouble() * 1000) : 0));
            }
            catch { }
        }
        return list;
    }

    // Streams instead of downloading first, so songs start almost immediately. Previously
    // played songs still come from the local cache; MP3 streams are also saved in the
    // background so replays work offline-fast.
    public async Task<string?> ResolveAsync(Track t)
    {
        var key = "sc" + t.Id;
        var hit = Cache.Find(key);
        if (hit != null) return hit;
        if (!string.IsNullOrEmpty(t.Preview) && t.Preview.Contains('|'))
        {
            try
            {
                var parts = t.Preview.Split('|');
                var cid = await ClientIdAsync();
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{parts[0]}?client_id={cid}&track_authorization={parts[1]}");
                if (OAuthToken != null) req.Headers.TryAddWithoutValidation("Authorization", "OAuth " + OAuthToken);
                using var res = await Http.SendAsync(req);
                res.EnsureSuccessStatusCode();
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                var media = doc.RootElement.GetProperty("url").GetString()!;
                return media; // VLC streams this URL directly; Preloader.KeepForReplay saves it
            }
            catch { }
        }
        // No usable stream info (e.g. results from the yt-dlp search fallback): ask yt-dlp for
        // a direct stream URL first, and only download the file if that fails.
        if (t.OpenUri != null)
        {
            try { if (await Dlp.StreamUrlAsync(t.OpenUri) is { } direct) return direct; } catch { }
            return await Dlp.DownloadAsync(t.OpenUri, key);
        }
        return null;
    }

    static readonly HashSet<string> saving = new();

    /// <summary>Saves a progressive (MP3) stream to the cache. HLS playlists are skipped.</summary>
    internal static async Task SaveToCacheAsync(string media, string key)
    {
        if (media.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) || media.Contains("/playlist/", StringComparison.OrdinalIgnoreCase)) return;
        if (Cache.Find(key) != null) return;
        lock (saving) if (!saving.Add(key)) return;
        try
        {
            var path = Cache.PathFor(key, "mp3");
            using (var s = await Http.GetStreamAsync(media))
            using (var f = File.Create(path + ".tmp"))
                await s.CopyToAsync(f);
            File.Move(path + ".tmp", path, true);
        }
        catch { try { File.Delete(Cache.PathFor(key, "mp3") + ".tmp"); } catch { } }
        finally { lock (saving) saving.Remove(key); }
    }
}

/// <summary>YouTube Music without any API key: public web search, yt-dlp for the audio.</summary>
class YouTubeMusic : IProvider
{
    static readonly HttpClient Http = new();
    public string Name => "YouTube Music";
    public bool Enabled => true;

    public async Task<List<Track>> SearchAsync(string q)
    {
        var list = new List<Track>();
        try { list = await InnerTubeSearchAsync(q); } catch { }
        if (list.Count == 0) list = await DlpSearchAsync(q);
        return list;
    }

    /// <summary>
    /// YouTube Music search limited to videos (used for the full-screen backdrop). Each result
    /// carries YouTube Music's own classification: "OMV" = official music video from the
    /// artist/label, "UGC" = anyone's upload (lyric videos, covers, edits), "ATV" = audio track.
    /// </summary>
    public static async Task<List<(Track Track, string VideoType)>> SearchVideosAsync(string q)
    {
        using var doc = await InnerTubeQueryAsync(q, "EgWKAQIQAWoMEA4QChADEAQQCRAF");
        var list = new List<(Track, string)>();
        WalkVideos(doc.RootElement, list);
        return list;
    }

    static void WalkVideos(JsonElement e, List<(Track, string)> list)
    {
        if (e.ValueKind == JsonValueKind.Object)
        {
            if (e.TryGetProperty("musicResponsiveListItemRenderer", out var r))
            {
                var t = ParseItem(r);
                if (t != null)
                {
                    var type = Regex.Match(r.GetRawText(), "MUSIC_VIDEO_TYPE_(\\w+)");
                    list.Add((t, type.Success ? type.Groups[1].Value : ""));
                }
                return;
            }
            foreach (var p in e.EnumerateObject()) WalkVideos(p.Value, list);
        }
        else if (e.ValueKind == JsonValueKind.Array)
            foreach (var x in e.EnumerateArray()) WalkVideos(x, list);
    }

    static async Task<List<Track>> InnerTubeSearchAsync(string q)
    {
        using var doc = await InnerTubeQueryAsync(q, "EgWKAQIIAWoMEA4QChADEAQQCRAF" /* songs only */);
        var list = new List<Track>();
        Walk(doc.RootElement, list);
        return list;
    }

    static async Task<JsonDocument> InnerTubeQueryAsync(string q, string filter)
    {
        var body = JsonSerializer.Serialize(new
        {
            context = new { client = new { clientName = "WEB_REMIX", clientVersion = $"1.{DateTime.UtcNow.AddDays(-1):yyyyMMdd}.01.00", hl = "en", gl = "US" } },
            query = q,
            @params = filter
        });
        var req = new HttpRequestMessage(HttpMethod.Post, "https://music.youtube.com/youtubei/v1/search?prettyPrint=false")
        { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:128.0) Gecko/20100101 Firefox/128.0");
        req.Headers.Add("Origin", "https://music.youtube.com");
        req.Headers.Add("Referer", "https://music.youtube.com/");
        var res = await Http.SendAsync(req);
        res.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await res.Content.ReadAsStringAsync());
    }

    static void Walk(JsonElement e, List<Track> list)
    {
        if (e.ValueKind == JsonValueKind.Object)
        {
            if (e.TryGetProperty("musicResponsiveListItemRenderer", out var r))
            {
                var t = ParseItem(r);
                if (t != null) list.Add(t);
                return;
            }
            foreach (var p in e.EnumerateObject()) Walk(p.Value, list);
        }
        else if (e.ValueKind == JsonValueKind.Array)
            foreach (var x in e.EnumerateArray()) Walk(x, list);
    }

    static Track? ParseItem(JsonElement r)
    {
        try
        {
            string? id = r.TryGetProperty("playlistItemData", out var pd) ? pd.GetProperty("videoId").GetString() : null;
            if (id == null) return null;
            var cols = r.GetProperty("flexColumns");
            var title = cols[0].GetProperty("musicResponsiveListItemFlexColumnRenderer").GetProperty("text").GetProperty("runs")[0].GetProperty("text").GetString() ?? "";
            var texts = cols[1].GetProperty("musicResponsiveListItemFlexColumnRenderer").GetProperty("text").GetProperty("runs").EnumerateArray()
                .Select(x => x.GetProperty("text").GetString() ?? "").Where(s => s.Trim() != "•" && s != "Song" && s != "Video").ToList();
            string? art = null;
            if (r.TryGetProperty("thumbnail", out var th))
            {
                var arr = th.GetProperty("musicThumbnailRenderer").GetProperty("thumbnail").GetProperty("thumbnails");
                art = arr[arr.GetArrayLength() - 1].GetProperty("url").GetString();
                if (art != null) art = Regex.Replace(art, "=w\\d+-h\\d+", "=w512-h512");
            }
            static bool IsDur(string s) => Regex.IsMatch(s.Trim(), "^\\d+(:\\d{2}){1,2}$");
            var dur = texts.LastOrDefault(IsDur);
            int ms = dur == null ? 0 : dur.Trim().Split(':').Select(int.Parse).Aggregate(0, (acc, s) => acc * 60 + s) * 1000;
            var artist = texts.FirstOrDefault(s => !IsDur(s)) ?? "";
            return new Track(id, title, artist, art, null, "YouTube Music", null, ms);
        }
        catch { return null; }
    }

    static async Task<List<Track>> DlpSearchAsync(string q)
    {
        await Dlp.EnsureAsync();
        var output = await Dlp.RunAsync($"--flat-playlist -j --no-warnings \"ytsearch12:{q.Replace("\"", "")}\"");
        var list = new List<Track>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                using var d = JsonDocument.Parse(line);
                var e = d.RootElement;
                string? art = null;
                if (e.TryGetProperty("thumbnails", out var th) && th.ValueKind == JsonValueKind.Array && th.GetArrayLength() > 0)
                    art = th[th.GetArrayLength() - 1].GetProperty("url").GetString();
                string artist = (e.TryGetProperty("channel", out var c) && c.ValueKind == JsonValueKind.String) ? c.GetString()!
                              : (e.TryGetProperty("uploader", out var u) && u.ValueKind == JsonValueKind.String) ? u.GetString()! : "";
                list.Add(new Track(e.GetProperty("id").GetString()!, e.GetProperty("title").GetString() ?? "", artist.Replace(" - Topic", ""), art, null, "YouTube Music", null,
                    e.TryGetProperty("duration", out var du) && du.ValueKind == JsonValueKind.Number ? (int)(du.GetDouble() * 1000) : 0));
            }
            catch { }
        }
        return list;
    }

    // Streams right away (direct audio URL from yt-dlp); Preloader.KeepForReplay saves the file
    // for instant replays. Previously the whole file was downloaded before playing.
    public async Task<string?> ResolveAsync(Track t)
    {
        string page = $"https://music.youtube.com/watch?v={t.Id}", key = "yt" + t.Id;
        if (Cache.Find(key) is { } hit) return hit;
        try { if (await Dlp.StreamUrlAsync(page) is { } direct) return direct; } catch { }
        return await Dlp.DownloadAsync(page, key);
    }
}

/// <summary>
/// Spotify Premium: signs in once with PKCE (no secret needed), then controls the Spotify app on this PC through the Web API.
/// </summary>
class Spotify : IProvider
{
    static readonly HttpClient Http = new();
    const string Redirect = "http://127.0.0.1:5543/callback";
    const string Scopes = "streaming user-read-email user-read-private user-read-playback-state user-modify-playback-state playlist-read-private playlist-read-collaborative user-library-read user-follow-read";

    /// <summary>Permissions this sign-in actually granted (from Spotify's token response).</summary>
    public string GrantedScopes { get; private set; } = "";

    /// <summary>
    /// True once we know this sign-in may read Liked Songs and followed artists. Sign-ins from
    /// older versions didn't ask for that, so they need to reconnect once.
    /// </summary>
    public async Task<bool> HasLibraryAccessAsync()
    {
        await TokenAsync();
        return GrantedScopes.Contains("user-library-read") && GrantedScopes.Contains("user-follow-read");
    }
    static readonly string Store = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GlassPlayer", "spotify-v3.bin");

    readonly string? id = Config.Get("SPOTIFY_CLIENT_ID");
    string? access, refresh; DateTime expires;

    public string Name => "Spotify";
    public bool Enabled => id != null;
    public static bool AutoLaunch = true;
    public WebPlayer? Web;   // built-in "Glass" Spotify device
    /// <summary>true = Premium, false = free plan (songs play from SoundCloud / YouTube Music), null = not known yet.</summary>
    public bool? Premium;
    bool UseWeb;
    public Task<string> GetTokenAsync() => TokenAsync();
    public bool SignedIn => refresh != null || File.Exists(Store);

    // ---- sign-in ----
    static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    string? LoadRefresh()
    {
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(Store), null, DataProtectionScope.CurrentUser)); }
        catch { return null; }
    }

    async Task<string> TokenAsync()
    {
        if (access != null && DateTime.UtcNow < expires) return access;
        refresh ??= LoadRefresh();
        if (refresh != null)
        {
            try { await ExchangeAsync(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh, ["client_id"] = id! }); return access!; }
            catch { refresh = null; }
        }
        await LoginAsync();
        return access!;
    }

    async Task ExchangeAsync(Dictionary<string, string> form)
    {
        var res = await Http.PostAsync("https://accounts.spotify.com/api/token", new FormUrlEncodedContent(form));
        if (!res.IsSuccessStatusCode) throw new Exception("Spotify sign-in failed.");
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var r = doc.RootElement;
        access = r.GetProperty("access_token").GetString();
        expires = DateTime.UtcNow.AddSeconds(r.GetProperty("expires_in").GetInt32() - 60);
        if (r.TryGetProperty("scope", out var sc) && sc.ValueKind == JsonValueKind.String) GrantedScopes = sc.GetString() ?? "";
        if (r.TryGetProperty("refresh_token", out var rt))
        {
            refresh = rt.GetString();
            Directory.CreateDirectory(Path.GetDirectoryName(Store)!);
            File.WriteAllBytes(Store, ProtectedData.Protect(Encoding.UTF8.GetBytes(refresh!), null, DataProtectionScope.CurrentUser));
        }
    }

    async Task LoginAsync()
    {
        var verifier = B64(RandomNumberGenerator.GetBytes(64));
        var challenge = B64(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = B64(RandomNumberGenerator.GetBytes(16));
        using var listener = new HttpListener();
        listener.Prefixes.Add("http://127.0.0.1:5543/");
        listener.Start();
        Process.Start(new ProcessStartInfo("https://accounts.spotify.com/authorize" +
            $"?client_id={id}&response_type=code&redirect_uri={Uri.EscapeDataString(Redirect)}" +
            $"&scope={Uri.EscapeDataString(Scopes)}&code_challenge_method=S256&code_challenge={challenge}&state={state}") { UseShellExecute = true });
        var ctx = await listener.GetContextAsync().WaitAsync(TimeSpan.FromMinutes(3));
        var q = ctx.Request.QueryString;
        var page = Encoding.UTF8.GetBytes("<body style='font-family:Segoe UI;background:#111;color:#fff;text-align:center;padding-top:20vh'><h2>Spotify connected</h2><p>You can close this tab and return to Glass.</p>");
        ctx.Response.ContentType = "text/html";
        await ctx.Response.OutputStream.WriteAsync(page);
        ctx.Response.Close();
        if (q["state"] != state || q["code"] == null) throw new Exception("Spotify sign-in was cancelled.");
        await ExchangeAsync(new() { ["grant_type"] = "authorization_code", ["code"] = q["code"]!, ["redirect_uri"] = Redirect, ["client_id"] = id!, ["code_verifier"] = verifier });
    }

    // ---- API ----
    /// <summary>When Spotify last said "too many requests", the time it said to wait until.</summary>
    public DateTime RateLimitedUntil { get; private set; }

    async Task<HttpResponseMessage> SendAsync(HttpMethod m, string url, object? body = null)
    {
        for (int attempt = 0; ; attempt++)
        {
            var req = new HttpRequestMessage(m, "https://api.spotify.com/v1" + url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync());
            if (m != HttpMethod.Get)
                req.Content = body != null ? new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") : new StringContent("");
            var res = await Http.SendAsync(req);
            if (res.StatusCode != HttpStatusCode.TooManyRequests) return res;

            // 429: Spotify says how long to wait. Short pauses are waited out quietly (twice at
            // most); long ones are reported so nothing keeps hammering the API.
            var wait = res.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(5);
            if (wait <= TimeSpan.FromSeconds(20) && attempt < 2)
            {
                await Task.Delay(wait + TimeSpan.FromMilliseconds(250));
                continue;
            }
            RateLimitedUntil = DateTime.UtcNow + wait;
            throw new SpotifyRateLimitedException(wait);
        }
    }

    /// <summary>
    /// The playlist's current version stamp (changes whenever songs are added, removed or
    /// moved). One cheap request; lets sync skip playlists that haven't changed.
    /// </summary>
    public async Task<string?> PlaylistSnapshotAsync(string id)
    {
        var res = await SendAsync(HttpMethod.Get, $"/playlists/{id}?fields=snapshot_id");
        if (!res.IsSuccessStatusCode) return null;
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return doc.RootElement.TryGetProperty("snapshot_id", out var s) ? s.GetString() : null;
    }

    public async Task<List<Track>> SearchAsync(string q)
    {
        if (!Enabled) throw new Exception("Spotify needs a free Client ID. Add SPOTIFY_CLIENT_ID to config.json (see Settings).");
        var res = await SendAsync(HttpMethod.Get, $"/search?type=track&limit=10&q={Uri.EscapeDataString(q)}");
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var list = new List<Track>();
        foreach (var t in doc.RootElement.GetProperty("tracks").GetProperty("items").EnumerateArray())
            list.Add(ToTrack(t));
        return list;
    }

    static Track ToTrack(JsonElement t)
    {
        var images = t.GetProperty("album").GetProperty("images");
        return new Track(t.GetProperty("id").GetString()!, t.GetProperty("name").GetString() ?? "",
            t.GetProperty("artists")[0].GetProperty("name").GetString() ?? "",
            images.GetArrayLength() > 0 ? images[0].GetProperty("url").GetString() : null,
            null, "Spotify", t.GetProperty("uri").GetString(), t.TryGetProperty("duration_ms", out var dm) ? dm.GetInt32() : 0);
    }


    public async Task<List<Track>> PlaylistAsync(string id)
    {
        var list = new List<Track>();
        string? next = $"/playlists/{id}/items?limit=50";

        while (next != null)
        {
            var res = await SendAsync(HttpMethod.Get, next);

            if (!res.IsSuccessStatusCode)
            {
                var body = await res.Content.ReadAsStringAsync();
                throw new Exception(
                    $"Spotify playlist request failed: {(int)res.StatusCode} {res.ReasonPhrase}. {body}");
            }

            using var doc = JsonDocument.Parse(
                await res.Content.ReadAsStringAsync());

            foreach (var it in doc.RootElement.GetProperty("items").EnumerateArray())
            {
                try
                {
                    JsonElement t;

                    if (it.TryGetProperty("item", out var current)
                        && current.ValueKind == JsonValueKind.Object)
                    {
                        t = current;
                    }
                    else if (it.TryGetProperty("track", out var legacy)
                        && legacy.ValueKind == JsonValueKind.Object)
                    {
                        t = legacy;
                    }
                    else
                    {
                        continue;
                    }

                    if (t.TryGetProperty("type", out var type)
                        && type.GetString() != "track")
                    {
                        continue;
                    }

                    list.Add(ToTrack(t));
                }
                catch
                {
                    // Skip unavailable or unsupported playlist items.
                }
            }

            next = doc.RootElement.TryGetProperty("next", out var n)
                && n.ValueKind == JsonValueKind.String
                ? n.GetString()!.Replace(
                    "https://api.spotify.com/v1", "")
                : null;
        }

        return list;
    }


    // ---- your library: playlists, Liked Songs, followed artists ----
    public sealed record PlaylistInfo(string Id, string Name, string Snapshot, string? Image, int Total);
    public sealed record ArtistInfo(string Id, string Name, string? Image);

    static string? NextPage(JsonElement root)
        => root.TryGetProperty("next", out var n) && n.ValueKind == JsonValueKind.String
            ? n.GetString()!.Replace("https://api.spotify.com/v1", "") : null;

    static string? BestImage(JsonElement e)
        => e.TryGetProperty("images", out var imgs) && imgs.ValueKind == JsonValueKind.Array && imgs.GetArrayLength() > 0
            ? imgs[0].GetProperty("url").GetString() : null;

    async Task<JsonDocument> GetJsonAsync(string url)
    {
        var res = await SendAsync(HttpMethod.Get, url);
        var body = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode)
            throw new Exception($"Spotify request failed: {(int)res.StatusCode} {res.ReasonPhrase}. {body}");
        return JsonDocument.Parse(body);
    }

    /// <summary>Every playlist in your Spotify library (made and followed), with version stamps.</summary>
    public async Task<List<PlaylistInfo>> MyPlaylistsAsync()
    {
        var list = new List<PlaylistInfo>();
        string? next = "/me/playlists?limit=50";
        while (next != null)
        {
            using var doc = await GetJsonAsync(next);
            foreach (var p in doc.RootElement.GetProperty("items").EnumerateArray())
            {
                if (p.ValueKind != JsonValueKind.Object) continue;
                int total = 0;
                foreach (var key in new[] { "items", "tracks" })
                    if (p.TryGetProperty(key, out var t) && t.ValueKind == JsonValueKind.Object && t.TryGetProperty("total", out var tt)) total = tt.GetInt32();
                list.Add(new PlaylistInfo(p.GetProperty("id").GetString()!, p.GetProperty("name").GetString() ?? "Playlist",
                    p.TryGetProperty("snapshot_id", out var s) ? s.GetString() ?? "" : "", BestImage(p), total));
            }
            next = NextPage(doc.RootElement);
        }
        return list;
    }

    /// <summary>A cheap "has Liked Songs changed?" stamp: count + newest like time (1 request).</summary>
    public async Task<string> LikedStampAsync()
    {
        using var doc = await GetJsonAsync("/me/tracks?limit=1");
        var root = doc.RootElement;
        string newest = root.GetProperty("items").GetArrayLength() > 0 && root.GetProperty("items")[0].TryGetProperty("added_at", out var a) ? a.GetString() ?? "" : "";
        int total = root.TryGetProperty("total", out var t) ? t.GetInt32() : 0;
        LogSpotify($"Liked Songs check: total={total}");
        return $"{total}|{newest}";
    }

    public async Task<List<Track>> LikedSongsAsync()
    {
        var list = new List<Track>();
        string? next = "/me/tracks?limit=50";
        while (next != null)
        {
            using var doc = await GetJsonAsync(next);
            foreach (var it in doc.RootElement.GetProperty("items").EnumerateArray())
            {
                // Spotify's newer responses call the song "item"; older ones "track" (same as playlists).
                JsonElement t;
                if (it.TryGetProperty("item", out var current) && current.ValueKind == JsonValueKind.Object) t = current;
                else if (it.TryGetProperty("track", out var legacy) && legacy.ValueKind == JsonValueKind.Object) t = legacy;
                else continue;
                try { list.Add(ToTrack(t)); } catch { }
            }
            next = NextPage(doc.RootElement);
        }
        LogSpotify($"Liked Songs: {list.Count} songs read");
        return list;
    }

    static void LogSpotify(string message)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlassPlayer");
            File.AppendAllText(Path.Combine(dir, "audio.log"), $"{DateTime.Now:HH:mm:ss} Spotify {message}\n");
        }
        catch { }
    }

    public async Task<List<ArtistInfo>> FollowedArtistsAsync()
    {
        var list = new List<ArtistInfo>();
        string? next = "/me/following?type=artist&limit=50";
        while (next != null)
        {
            using var doc = await GetJsonAsync(next);
            var artists = doc.RootElement.GetProperty("artists");
            foreach (var a in artists.GetProperty("items").EnumerateArray())
                list.Add(new ArtistInfo(a.GetProperty("id").GetString()!, a.GetProperty("name").GetString() ?? "Artist", BestImage(a)));
            next = NextPage(artists);
        }
        return list.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public async Task<List<Track>> ArtistTopTracksAsync(string artistId)
    {
        using var doc = await GetJsonAsync($"/artists/{artistId}/top-tracks?market=from_token");
        var list = new List<Track>();
        foreach (var t in doc.RootElement.GetProperty("tracks").EnumerateArray())
            try { list.Add(ToTrack(t)); } catch { }
        return list;
    }

    public Task<string?> ResolveAsync(Track t) => Task.FromResult<string?>(null); // played remotely, see PlayAsync

    // ---- account ----
    public record Profile(string Name, string? Plan, string? Country, string? Image);

    public async Task ConnectAsync() { Premium = null; await TokenAsync(); }

    /// <summary>Learns the account's plan once (one /me call); later calls use the cached answer.</summary>
    public async Task<bool?> CheckPremiumAsync()
    {
        if (Premium == null) { try { await ProfileAsync(); } catch { } }
        return Premium;
    }

    public void SignOut()
    {
        access = null; refresh = null; Premium = null;
        try { File.Delete(Store); } catch { }
    }

    public async Task<Profile?> ProfileAsync()
    {
        if (!SignedIn) return null;
        var res = await SendAsync(HttpMethod.Get, "/me");
        if (!res.IsSuccessStatusCode) return null;
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var e = doc.RootElement;
        string? Str(string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        string? img = e.TryGetProperty("images", out var im) && im.ValueKind == JsonValueKind.Array && im.GetArrayLength() > 0 ? im[0].GetProperty("url").GetString() : null;
        string? plan = Str("product");
        if (plan != null && Environment.GetEnvironmentVariable("GLASSPLAYER_TEST_FREE_SPOTIFY") != "1") Premium = plan == "premium";
        return new Profile(Str("display_name") ?? Str("id") ?? "Spotify user", plan, Str("country"), img);
    }

    // ---- playback (Spotify Connect) ----
    async Task<(string Id, string Name)> PickDeviceAsync()
    {
        bool launched = false;
        for (int attempt = 0; attempt < 9; attempt++)
        {
            var res = await SendAsync(HttpMethod.Get, "/me/player/devices");
            res.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var devs = doc.RootElement.GetProperty("devices").EnumerateArray().ToList();
            deviceSummary = devs.Count == 0 ? "none" : string.Join(", ", devs.Select(d => $"{d.GetProperty("name").GetString()} ({d.GetProperty("type").GetString()})"));
            bool IsPc(JsonElement d) => d.GetProperty("type").GetString() == "Computer" && !d.GetProperty("is_restricted").GetBoolean();
            bool Active(JsonElement d) => d.GetProperty("is_active").GetBoolean();

            var pick = devs.FirstOrDefault(d => IsPc(d) && Active(d));
            if (pick.ValueKind == JsonValueKind.Undefined) pick = devs.FirstOrDefault(IsPc);

            // No Spotify on this PC yet: launch it and wait up to ~6s for it to appear before falling back to other devices.
            if (pick.ValueKind == JsonValueKind.Undefined && AutoLaunch && attempt < 6)
            {
                if (!launched) { launched = true; try { Process.Start(new ProcessStartInfo("spotify:") { UseShellExecute = true }); } catch { } }
                await Task.Delay(1000);
                continue;
            }
            if (pick.ValueKind == JsonValueKind.Undefined) pick = devs.FirstOrDefault(Active);
            if (pick.ValueKind == JsonValueKind.Undefined && devs.Count > 0) pick = devs[0];
            if (pick.ValueKind != JsonValueKind.Undefined)
                return (pick.GetProperty("id").GetString()!, pick.GetProperty("name").GetString() ?? "Spotify");
            if (!AutoLaunch) break;
            await Task.Delay(1000);
        }
        throw new Exception("No Spotify device found. Open the Spotify app on this PC, then try again.");
    }

    string? deviceId;
    string deviceSummary = "none";

    public async Task<string> PlayAsync(string uri)
    {
        // 1) Preferred: play inside Glass itself (Spotify Web Playback SDK). No Spotify app needed.
        if (Web != null)
        {
            var dev = await Web.WaitReadyAsync(TimeSpan.FromSeconds(15));
            // The in-app player refuses free accounts ("account_error"); don't go on to
            // launch the desktop app, which would refuse too.
            if (dev == null && Web.AccountError) { Premium = false; throw new SpotifyPremiumRequiredException(); }
            if (dev != null)
            {
                Web.ClearState();
                bool checkedTrack = false;
                int refusals = 0;
                for (int i = 0; i < 4; i++)
                {
                    var r = await SendAsync(HttpMethod.Put, $"/me/player/play?device_id={dev}", new { uris = new[] { uri } });
                    if (r.IsSuccessStatusCode) { deviceId = dev; UseWeb = true; return "Glass"; }
                    if (r.StatusCode == HttpStatusCode.Forbidden) refusals++;
                    // 403 isn't always "no Premium". Only the PREMIUM_REQUIRED reason means that;
                    // "Restriction violated" usually means this one track can't be played on
                    // this account (region-locked, removed, replaced by a re-release).
                    if (r.StatusCode == HttpStatusCode.Forbidden && await IsPremiumRequiredAsync(r))
                        { Premium = false; throw new SpotifyPremiumRequiredException(); }
                    if (r.StatusCode == HttpStatusCode.Forbidden && !checkedTrack)
                    {
                        checkedTrack = true;
                        var (playable, playableUri, reason) = await CheckPlayableAsync(uri);
                        if (!playable) throw new SpotifyTrackUnavailableException(reason);
                        if (playableUri != null && playableUri != uri) { uri = playableUri; continue; } // Spotify's own replacement version
                    }
                    if (r.StatusCode != HttpStatusCode.NotFound && r.StatusCode != HttpStatusCode.Forbidden) break;
                    await Task.Delay(800 + i * 400);
                }
                // The in-app player works but Spotify keeps refusing this exact track: the
                // desktop app would refuse it too, so let the caller find it elsewhere.
                if (refusals >= 3) throw new SpotifyTrackUnavailableException(null);
            }
        }
        UseWeb = false;

        // 2) Fallback: remote-control the Spotify desktop app.
        string name = "";
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var (dev, n) = await PickDeviceAsync();
            deviceId = dev; name = n;
            // Wake the device and make it the active one before sending the track.
            await SendAsync(HttpMethod.Put, "/me/player", new { device_ids = new[] { dev }, play = false });
            await Task.Delay(attempt == 0 ? 600 : 1500);
            var res = await SendAsync(HttpMethod.Put, $"/me/player/play?device_id={dev}", new { uris = new[] { uri } });
            if (res.StatusCode == HttpStatusCode.Forbidden && await IsPremiumRequiredAsync(res))
                { Premium = false; throw new SpotifyPremiumRequiredException(); }
            if (res.IsSuccessStatusCode)
            {
                await Task.Delay(1500);
                var st = await StateAsync();
                if (st != null && (st.Value.Playing || st.Value.Uri == uri)) return name;
            }
            else await Task.Delay(1000);
        }
        throw new Exception("Couldn't start playback. Check that your Spotify Premium is active, then try again.");
    }

    /// <summary>
    /// Asks Spotify whether a track can be played on this account (market=from_token).
    /// Returns the playable URI too: when Spotify "relinks" a track to another release, that
    /// version is the one to play. Unknown answers count as playable so nothing is blocked.
    /// </summary>
    public async Task<(bool Playable, string? PlayableUri, string? Reason)> CheckPlayableAsync(string uri)
    {
        try
        {
            string id = uri.Split(':').Last();
            var res = await SendAsync(HttpMethod.Get, $"/tracks/{id}?market=from_token");
            string body = await res.Content.ReadAsStringAsync();
            if (!res.IsSuccessStatusCode) return (true, null, null);
            using var doc = JsonDocument.Parse(body);
            var e = doc.RootElement;
            bool playable = !e.TryGetProperty("is_playable", out var p) || p.ValueKind != JsonValueKind.False;
            string? playableUri = e.TryGetProperty("uri", out var u) ? u.GetString() : null;
            string? reason = e.TryGetProperty("restrictions", out var rs) && rs.TryGetProperty("reason", out var rr) ? rr.GetString() : null;
            try
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlassPlayer");
                File.AppendAllText(Path.Combine(dir, "audio.log"), $"{DateTime.Now:HH:mm:ss} Spotify track check {uri}: playable={playable} reason={reason ?? "-"} playableUri={playableUri}\n");
            }
            catch { }
            return (playable, playableUri, reason);
        }
        catch { return (true, null, null); }
    }

    // Reads Spotify's error body: {"error":{"status":403,"message":"…","reason":"PREMIUM_REQUIRED"}}.
    // Every 403 is logged to audio.log so other refusals can be diagnosed.
    static async Task<bool> IsPremiumRequiredAsync(HttpResponseMessage response)
    {
        string body = "";
        try { body = await response.Content.ReadAsStringAsync(); } catch { }
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlassPlayer");
            File.AppendAllText(Path.Combine(dir, "audio.log"), $"{DateTime.Now:HH:mm:ss} Spotify play refused (403): {body}\n");
        }
        catch { }
        return body.Contains("PREMIUM_REQUIRED", StringComparison.OrdinalIgnoreCase);
    }

    async Task CmdAsync(string url, bool quiet = false)
    {
        if (deviceId != null) url += (url.Contains('?') ? "&" : "?") + "device_id=" + deviceId;
        var res = await SendAsync(HttpMethod.Put, url);
        if (!res.IsSuccessStatusCode && res.StatusCode != HttpStatusCode.Forbidden && !quiet)
            throw new Exception($"Spotify error ({(int)res.StatusCode}).");
    }
    public Task PauseAsync() => UseWeb ? Web!.CallAsync("pause()") : CmdAsync("/me/player/pause");
    public Task ResumeAsync() => UseWeb ? Web!.CallAsync("resume()") : CmdAsync("/me/player/play");
    public Task SeekAsync(int ms) => UseWeb ? Web!.CallAsync($"seek({ms})") : CmdAsync($"/me/player/seek?position_ms={ms}");
    public Task VolumeAsync(int pct) => UseWeb ? Web!.CallAsync("setVolume(" + (pct / 100.0).ToString("0.00", CultureInfo.InvariantCulture) + ")") : CmdAsync($"/me/player/volume?volume_percent={pct}", quiet: true);

    public async Task<(bool Playing, int Progress, int Duration, string? Uri)?> StateAsync()
    {
        if (UseWeb) return Web?.Current();
        var res = await SendAsync(HttpMethod.Get, "/me/player");
        if (res.StatusCode != HttpStatusCode.OK) return null;
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var e = doc.RootElement;
        if (!e.TryGetProperty("item", out var item) || item.ValueKind != JsonValueKind.Object) return null;
        return (e.GetProperty("is_playing").GetBoolean(), e.GetProperty("progress_ms").GetInt32(),
                item.GetProperty("duration_ms").GetInt32(), item.GetProperty("uri").GetString());
    }
}

/// <summary>Spotify asked us to slow down (HTTP 429) for longer than is worth waiting inline.</summary>
class SpotifyRateLimitedException : Exception
{
    public TimeSpan RetryAfter { get; }
    public SpotifyRateLimitedException(TimeSpan retryAfter)
        : base("Spotify is limiting requests right now. " + (retryAfter.TotalMinutes >= 90
            ? $"Try again in about {Math.Ceiling(retryAfter.TotalHours):0} hours."
            : retryAfter.TotalMinutes >= 1.5
                ? $"Try again in about {Math.Ceiling(retryAfter.TotalMinutes):0} minutes."
                : "Try again in a minute."))
        => RetryAfter = retryAfter;
}

/// <summary>The account is on Spotify's free plan, which other apps can't play music from.</summary>
class SpotifyPremiumRequiredException : Exception
{
    public SpotifyPremiumRequiredException() : base("Playing songs from Spotify needs Spotify Premium.") { }
}

/// <summary>Spotify won't play this particular track for this account (region lock, takedown…).</summary>
class SpotifyTrackUnavailableException : Exception
{
    public string? Reason { get; }
    public SpotifyTrackUnavailableException(string? reason)
        : base(reason == "market" ? "This song isn't available on Spotify in your country." : "Spotify can't play this song right now.")
        => Reason = reason;
}

/// <summary>Songs imported from files on this PC.</summary>
class LocalFiles : IProvider
{
    public string Name => "Local";
    public bool Enabled => true;
    public Task<List<Track>> SearchAsync(string q) => Task.FromResult(new List<Track>());
    public Task<string?> ResolveAsync(Track t) => Task.FromResult<string?>(t.OpenUri);

    public static Track ToTrack(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var parts = name.Split(" - ", 2);
        return parts.Length == 2
            ? new Track(path, parts[1].Trim(), parts[0].Trim(), null, null, "Local", path)
            : new Track(path, name, "This PC", null, null, "Local", path);
    }
}

/// <summary>Imports a playlist or song from a YouTube, YouTube Music or SoundCloud link.</summary>
static class Importer
{
    public static async Task<List<Track>> FromLinkAsync(string url)
    {
        bool sc = url.Contains("soundcloud.com", StringComparison.OrdinalIgnoreCase);
        await Dlp.EnsureAsync();
        var output = await Dlp.RunAsync($"-j {(sc ? "" : "--flat-playlist ")}--no-warnings --playlist-end 100 \"{url.Replace("\"", "")}\"", allowPartial: true);
        var list = new List<Track>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                using var d = JsonDocument.Parse(line);
                var e = d.RootElement;
                string? S(string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                string? art = S("thumbnail");
                if (art == null && e.TryGetProperty("thumbnails", out var th) && th.ValueKind == JsonValueKind.Array && th.GetArrayLength() > 0)
                    art = th[th.GetArrayLength() - 1].GetProperty("url").GetString();
                int ms = e.TryGetProperty("duration", out var du) && du.ValueKind == JsonValueKind.Number ? (int)(du.GetDouble() * 1000) : 0;
                string artist = (S("uploader") ?? S("channel") ?? "").Replace(" - Topic", "");
                list.Add(new Track(e.GetProperty("id").ToString(), S("title") ?? "", artist, art, sc ? "" : null,
                    sc ? "SoundCloud" : "YouTube Music", sc ? S("webpage_url") : null, ms));
            }
            catch { }
        }
        return list;
    }
}
