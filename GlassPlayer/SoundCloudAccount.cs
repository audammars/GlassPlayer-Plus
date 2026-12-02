using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace GlassPlayer;

public sealed record SoundCloudPlaylistInfo(string Id, string Title, int TrackCount);

/// <summary>
/// Your SoundCloud account. SoundCloud no longer accepts new API apps, so this signs in the
/// way soundcloud.com itself does: you log in on SoundCloud's own page (in a GlassPlayer
/// window), and the site's login key (the oauth_token cookie) is kept, encrypted for your
/// Windows user only, the same way the Spotify login is stored. Your password is never seen.
/// </summary>
sealed class SoundCloudAccount
{
    static readonly string DataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlassPlayer");
    static readonly string Store = Path.Combine(DataFolder, "soundcloud.bin");
    public static readonly string WebDataFolder = Path.Combine(DataFolder, "webview-soundcloud");

    static readonly HttpClient Http = CreateClient();
    static HttpClient CreateClient()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36");
        h.DefaultRequestHeaders.Add("Origin", "https://soundcloud.com");
        h.DefaultRequestHeaders.Add("Referer", "https://soundcloud.com/");
        return h;
    }

    readonly SoundCloud provider;
    string? token;
    long? userId;

    public SoundCloudAccount(SoundCloud provider)
    {
        this.provider = provider;
        try
        {
            if (File.Exists(Store))
                token = Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(Store), null, DataProtectionScope.CurrentUser));
        }
        catch { token = null; }
        SoundCloud.OAuthToken = token;
    }

    public bool SignedIn => token != null;

    // Counts only (never the login key), so sync results can be checked in audio.log.
    static void Log(string message)
    {
        try { File.AppendAllText(Path.Combine(DataFolder, "audio.log"), $"{DateTime.Now:HH:mm:ss} {message}\n"); } catch { }
    }

    public void SetToken(string value)
    {
        token = value;
        userId = null;
        SoundCloud.OAuthToken = value;
        Directory.CreateDirectory(DataFolder);
        File.WriteAllBytes(Store, ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));
    }

    /// <summary>Forgets the login here and wipes the sign-in window's cookies.</summary>
    public void SignOut()
    {
        token = null;
        userId = null;
        SoundCloud.OAuthToken = null;
        try { File.Delete(Store); } catch { }
        try { if (Directory.Exists(WebDataFolder)) Directory.Delete(WebDataFolder, true); } catch { }
    }

    async Task<JsonDocument> GetAsync(string url)
    {
        if (token == null) throw new InvalidOperationException("Not signed in to SoundCloud.");
        for (int attempt = 0; ; attempt++)
        {
            string cid = await provider.ClientIdAsync(refresh: attempt > 0);
            string full = url.StartsWith("http") ? url : "https://api-v2.soundcloud.com" + url;
            if (!full.Contains("client_id=")) full += (full.Contains('?') ? "&" : "?") + "client_id=" + cid;
            using var req = new HttpRequestMessage(HttpMethod.Get, full);
            req.Headers.TryAddWithoutValidation("Authorization", "OAuth " + token);
            using var res = await Http.SendAsync(req);
            if (res.StatusCode == HttpStatusCode.Unauthorized)
                throw new SoundCloudSignedOutException();
            if (!res.IsSuccessStatusCode && attempt == 0) continue; // client id may have rotated
            res.EnsureSuccessStatusCode();
            return JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        }
    }

    public async Task<(string Name, string? Avatar)> ProfileAsync()
    {
        using var doc = await GetAsync("/me");
        var e = doc.RootElement;
        userId = e.GetProperty("id").GetInt64();
        string name = e.TryGetProperty("username", out var u) ? u.GetString() ?? "SoundCloud" : "SoundCloud";
        string? avatar = e.TryGetProperty("avatar_url", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString()?.Replace("-large", "-t200x200") : null;
        return (name, avatar);
    }

    async Task<long> UserIdAsync()
    {
        if (userId == null) await ProfileAsync();
        return userId!.Value;
    }

    /// <summary>Follows SoundCloud's paged lists (next_href) and returns every item.</summary>
    async Task<List<JsonElement>> PagedAsync(string firstUrl, int max)
    {
        var items = new List<JsonElement>();
        string? next = firstUrl;
        while (next != null && items.Count < max)
        {
            using var doc = await GetAsync(next);
            var root = doc.RootElement;
            if (root.TryGetProperty("collection", out var col))
                foreach (var x in col.EnumerateArray()) items.Add(x.Clone());
            next = root.TryGetProperty("next_href", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
        }
        return items;
    }

    /// <summary>Your liked tracks, newest first.</summary>
    public async Task<List<Track>> LikesAsync()
    {
        long id = await UserIdAsync();
        var items = await PagedAsync($"/users/{id}/track_likes?limit=200&linked_partitioning=1", 5000);
        var list = new List<Track>();
        int previews = 0;
        foreach (var item in items)
        {
            if (!item.TryGetProperty("track", out var t)) continue;
            if (SoundCloud.ParseTrack(t) is { } track) list.Add(track);
            else if (t.TryGetProperty("policy", out var pol) && pol.GetString() is "SNIP" or "BLOCK") previews++;
        }
        Log($"SoundCloud likes: {items.Count} received, {list.Count} playable, {previews} preview-only/blocked skipped");
        return list;
    }

    /// <summary>Playlists in your library: ones you made and ones you liked (no albums-only stubs).</summary>
    public async Task<List<SoundCloudPlaylistInfo>> PlaylistsAsync()
    {
        long id = await UserIdAsync();
        var result = new List<SoundCloudPlaylistInfo>();
        var seen = new HashSet<string>();
        List<JsonElement> items;
        try { items = await PagedAsync("/me/library/all?limit=50&linked_partitioning=1", 500); }
        catch (SoundCloudSignedOutException) { throw; }
        catch { items = await PagedAsync($"/users/{id}/playlists?limit=50&linked_partitioning=1", 500); }
        foreach (var item in items)
        {
            // Library entries wrap the playlist; the fallback list returns playlists directly.
            var p = item.TryGetProperty("playlist", out var wrapped) ? wrapped : item;
            if (!p.TryGetProperty("kind", out var kind) || kind.GetString() != "playlist") continue;
            string pid = p.GetProperty("id").GetRawText();
            if (!seen.Add(pid)) continue;
            string title = p.TryGetProperty("title", out var t) ? t.GetString() ?? "SoundCloud playlist" : "SoundCloud playlist";
            int count = p.TryGetProperty("track_count", out var c) && c.TryGetInt32(out var n) ? n : 0;
            result.Add(new SoundCloudPlaylistInfo(pid, title, count));
        }
        Log($"SoundCloud library: {items.Count} entries, {result.Count} playlists");
        return result;
    }

    /// <summary>All playable tracks of a playlist, in order (SoundCloud sends most as id-only stubs).</summary>
    public async Task<List<Track>> PlaylistTracksAsync(string playlistId)
    {
        using var doc = await GetAsync($"/playlists/{playlistId}?representation=full");
        var raw = doc.RootElement.GetProperty("tracks").EnumerateArray().Select(t => t.Clone()).ToList();
        var full = new Dictionary<string, Track>();
        var missing = new List<string>();
        foreach (var t in raw)
        {
            string tid = t.GetProperty("id").GetRawText();
            if (SoundCloud.ParseTrack(t) is { } parsed) full[tid] = parsed;
            else if (!t.TryGetProperty("title", out _)) missing.Add(tid);
        }
        for (int i = 0; i < missing.Count; i += 50)
        {
            string ids = string.Join(",", missing.Skip(i).Take(50));
            using var batch = await GetAsync($"/tracks?ids={ids}");
            foreach (var t in batch.RootElement.EnumerateArray())
                if (SoundCloud.ParseTrack(t) is { } parsed) full[t.GetProperty("id").GetRawText()] = parsed;
        }
        return raw.Select(t => t.GetProperty("id").GetRawText()).Where(full.ContainsKey).Select(k => full[k]).ToList();
    }
}

sealed class SoundCloudSignedOutException : Exception
{
    public SoundCloudSignedOutException() : base("Your SoundCloud sign-in expired. Connect SoundCloud again in Settings.") { }
}

/// <summary>
/// A window showing SoundCloud's real sign-in page. When the site sets its login cookie the
/// window closes by itself and hands the key back. Uses its own browser profile.
/// </summary>
sealed class SoundCloudLoginWindow : Window
{
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    readonly WebView2 web = new();
    readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromMilliseconds(700) };
    public string? Token { get; private set; }

    public SoundCloudLoginWindow()
    {
        Title = "Sign in to SoundCloud";
        Width = 520;
        Height = 760;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(0x12, 0x12, 0x14));
        ShowInTaskbar = false;
        Content = web;
        SourceInitialized += (_, _) =>
        {
            int dark = 1;
            DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref dark, 4); // dark title bar
        };
        Loaded += async (_, _) => await StartAsync();
        Closed += (_, _) => { poll.Stop(); web.Dispose(); };
    }

    async Task StartAsync()
    {
        try
        {
            Directory.CreateDirectory(SoundCloudAccount.WebDataFolder);
            var env = await CoreWebView2Environment.CreateAsync(null, SoundCloudAccount.WebDataFolder);
            await web.EnsureCoreWebView2Async(env);
            web.CoreWebView2.Navigate("https://soundcloud.com/signin");
            poll.Tick += async (_, _) => await CheckCookieAsync();
            poll.Start();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Couldn't open the SoundCloud sign-in page: " + ex.Message, "SoundCloud");
            Close();
        }
    }

    async Task CheckCookieAsync()
    {
        if (web.CoreWebView2 == null || Token != null) return;
        try
        {
            var cookies = await web.CoreWebView2.CookieManager.GetCookiesAsync("https://soundcloud.com");
            var login = cookies.FirstOrDefault(c => c.Name == "oauth_token" && !string.IsNullOrWhiteSpace(c.Value));
            if (login == null) return;
            Token = login.Value;
            poll.Stop();
            DialogResult = true; // closes the window
        }
        catch { }
    }
}
