using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace GlassPlayer;

public sealed record LyricLine(long TimeMs, string Text);

public sealed class LyricsResult
{
    public List<LyricLine> Lines { get; init; } = new();
    public bool Synced { get; init; }
    public bool Instrumental { get; init; }
}

/// <summary>
/// Fetches lyrics from LRCLIB (https://lrclib.net), a free, key-less lyrics database that
/// provides time-synced (LRC) lyrics. Results are cached per song for the session.
/// </summary>
static class Lyrics
{
    static readonly HttpClient Http = CreateClient();
    static readonly Dictionary<string, LyricsResult?> Cache = new(StringComparer.OrdinalIgnoreCase);
    static readonly object CacheLock = new();

    static HttpClient CreateClient()
    {
        var http = new HttpClient { BaseAddress = new Uri("https://lrclib.net/"), Timeout = TimeSpan.FromSeconds(12) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("GlassPlayer/1.0");
        return http;
    }

    /// <summary>Returns null when no lyrics exist for the song. Throws on network errors.</summary>
    public static async Task<LyricsResult?> GetAsync(string title, string artist, int durationMs, CancellationToken ct)
    {
        string key = $"{artist}\u001f{title}\u001f{durationMs / 1000}";
        lock (CacheLock) { if (Cache.TryGetValue(key, out var hit)) return hit; }

        string cleanTitle = CleanTitle(title);
        string mainArtist = MainArtist(artist);
        var candidates = await SearchAsync($"api/search?track_name={E(cleanTitle)}&artist_name={E(mainArtist)}", ct);
        if (candidates.Count == 0)
            candidates = await SearchAsync($"api/search?q={E(mainArtist + " " + cleanTitle)}", ct);

        var result = Pick(candidates, durationMs);
        lock (CacheLock) { Cache[key] = result; }
        return result;
    }

    sealed record Candidate(double Duration, bool Instrumental, string? Synced, string? Plain);

    static async Task<List<Candidate>> SearchAsync(string url, CancellationToken ct)
    {
        using var response = await Http.GetAsync(url, ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var list = new List<Candidate>();
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            double duration = item.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetDouble() : 0;
            bool instrumental = item.TryGetProperty("instrumental", out var i) && i.ValueKind == JsonValueKind.True;
            string? synced = item.TryGetProperty("syncedLyrics", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            string? plain = item.TryGetProperty("plainLyrics", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            list.Add(new Candidate(duration, instrumental, synced, plain));
        }
        return list;
    }

    static LyricsResult? Pick(List<Candidate> candidates, int durationMs)
    {
        if (candidates.Count == 0) return null;
        double seconds = durationMs / 1000.0;
        // Prefer the same cut of the song (radio edits and extended versions have different
        // timings), then synced over plain lyrics.
        var best = candidates
            .Where(c => c.Instrumental || !string.IsNullOrWhiteSpace(c.Synced) || !string.IsNullOrWhiteSpace(c.Plain))
            .OrderBy(c => seconds > 0 && c.Duration > 0 && Math.Abs(c.Duration - seconds) <= 4 ? 0 : 1)
            .ThenBy(c => string.IsNullOrWhiteSpace(c.Synced) ? 1 : 0)
            .ThenBy(c => seconds > 0 && c.Duration > 0 ? Math.Abs(c.Duration - seconds) : 0)
            .FirstOrDefault();
        if (best == null) return null;
        if (best.Instrumental && string.IsNullOrWhiteSpace(best.Synced) && string.IsNullOrWhiteSpace(best.Plain))
            return new LyricsResult { Instrumental = true };
        if (!string.IsNullOrWhiteSpace(best.Synced))
        {
            var lines = ParseLrc(best.Synced!);
            if (lines.Count > 0) return new LyricsResult { Lines = lines, Synced = true };
        }
        var plainLines = (best.Plain ?? "").Replace("\r", "").Split('\n')
            .Select(l => l.Trim())
            .Select(l => new LyricLine(0, l.Length == 0 ? "" : l))
            .ToList();
        // Collapse runs of blank lines into single paragraph gaps.
        var tidy = new List<LyricLine>();
        foreach (var l in plainLines)
            if (l.Text.Length > 0 || (tidy.Count > 0 && tidy[^1].Text.Length > 0)) tidy.Add(l);
        while (tidy.Count > 0 && tidy[^1].Text.Length == 0) tidy.RemoveAt(tidy.Count - 1);
        return tidy.Count == 0 ? null : new LyricsResult { Lines = tidy, Synced = false };
    }

    static readonly Regex Stamp = new(@"\[(\d{1,3}):(\d{1,2}(?:[.:]\d{1,3})?)\]", RegexOptions.Compiled);

    public static List<LyricLine> ParseLrc(string lrc)
    {
        var lines = new List<LyricLine>();
        foreach (var raw in lrc.Replace("\r", "").Split('\n'))
        {
            var matches = Stamp.Matches(raw);
            if (matches.Count == 0) continue;
            string text = Stamp.Replace(raw, "").Trim();
            foreach (Match m in matches)
            {
                int minutes = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                double secs = double.Parse(m.Groups[2].Value.Replace(':', '.'), CultureInfo.InvariantCulture);
                lines.Add(new LyricLine((long)Math.Round((minutes * 60 + secs) * 1000), text.Length == 0 ? "♪" : text));
            }
        }
        lines.Sort((a, b) => a.TimeMs.CompareTo(b.TimeMs));
        // Drop a leading "♪" and repeated "♪" gaps so breaks show once.
        var tidy = new List<LyricLine>();
        foreach (var l in lines)
        {
            if (l.Text == "♪" && (tidy.Count == 0 || tidy[^1].Text == "♪")) continue;
            tidy.Add(l);
        }
        while (tidy.Count > 0 && tidy[^1].Text == "♪") tidy.RemoveAt(tidy.Count - 1);
        return tidy;
    }

    static string E(string s) => Uri.EscapeDataString(s);

    static readonly Regex Featuring = new(@"\s*[\(\[](feat\.?|ft\.?|with|prod\.?)\s[^\)\]]*[\)\]]", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex VersionSuffix = new(@"\s+-\s+.*\b(remaster(ed)?|version|edit|mix|live|mono|stereo|sped up|slowed)\b.*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static string CleanTitle(string title)
    {
        string t = Featuring.Replace(title ?? "", "");
        t = VersionSuffix.Replace(t, "");
        return t.Trim().Length > 0 ? t.Trim() : (title ?? "").Trim();
    }

    internal static string MainArtist(string artist)
    {
        var a = artist ?? "";
        foreach (var sep in new[] { ",", " & ", " x ", " X ", " feat", " ft.", " with " })
        {
            int i = a.IndexOf(sep, StringComparison.Ordinal);
            if (i > 0) a = a[..i];
        }
        return a.Trim();
    }
}
