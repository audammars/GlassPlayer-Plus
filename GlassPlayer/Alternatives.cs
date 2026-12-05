using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace GlassPlayer;

/// <summary>
/// When Spotify won't play a track for this account (region-locked, taken down…), finds the
/// same recording on SoundCloud or YouTube Music so it can still be played. A candidate has
/// to contain the song's title words, and its length must match when both are known; edits
/// like remixes, slowed/sped-up versions and covers are skipped.
/// </summary>
static class Alternatives
{
    static readonly Dictionary<string, Track?> Found = new();
    static readonly string[] Edits = { "remix", "slowed", "sped", "reverb", "nightcore", "8d", "cover", "karaoke", "instrumental", "acapella", "live", "bass boosted" };
    // Words that describe an upload rather than name the song ("(Kyle Richh verse)" is a cut
    // of "4100 One Mic", not a different title).
    static readonly HashSet<string> Filler = new() { "the", "a", "an", "and", "feat", "ft", "with", "x", "official", "audio", "video", "lyrics", "prod", "by", "verse" };

    /// <param name="skipSource">A source whose copy couldn't be streamed (e.g. DRM-protected on SoundCloud).</param>
    public static async Task<Track?> FindAsync(Track track, IReadOnlyDictionary<string, IProvider> providers, string? skipSource = null)
    {
        string key = skipSource == null ? track.Id : track.Id + "|" + skipSource;
        lock (Found) { if (Found.TryGetValue(key, out var known)) return known; }

        string title = Lyrics.CleanTitle(track.Title);
        string artist = Lyrics.MainArtist(track.Artist);
        var titleWords = Words(title);
        var artistWords = Words(artist);
        string query = $"{artist} {title}".Trim();

        Track? best = null;
        double bestScore = 0;
        foreach (var source in new[] { "SoundCloud", "YouTube Music" }) // SoundCloud streams start fastest
        {
            if (source == skipSource || !providers.TryGetValue(source, out var provider)) continue;
            List<Track> results;
            try { results = await provider.SearchAsync(query); }
            catch { continue; }
            foreach (var c in results.Take(12))
            {
                double s = Score(c, titleWords, artistWords, title, track.DurationMs);
                if (s > bestScore) { bestScore = s; best = c; }
            }
            if (bestScore >= .95) break; // near-certain match, no need to search further
        }
        // Full title match + close length is enough even when the credited artist differs
        // (region-locked tracks are often re-uploads credited to someone else).
        var result = bestScore >= .65 ? best : null;
        lock (Found) { Found[key] = result; }
        return result;
    }

    static double Score(Track c, HashSet<string> titleWords, HashSet<string> artistWords, string title, int durationMs)
    {
        if (titleWords.Count == 0) return 0;
        string candidateText = Norm(c.Title + " " + c.Artist);
        var candidateWords = new HashSet<string>(candidateText.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        string nTitle = Norm(title);
        if (Edits.Any(e => (" " + candidateText + " ").Contains(" " + e + " ") && !(" " + nTitle + " ").Contains(" " + e + " ")))
            return 0;

        double coverage = titleWords.Count(candidateWords.Contains) / (double)titleWords.Count;
        if (coverage < .75) return 0; // must clearly be the same song title
        double score = .6 * coverage;
        if (artistWords.Count > 0 && artistWords.All(candidateWords.Contains)) score += .2;

        if (durationMs > 0 && c.DurationMs > 0)
        {
            double diff = Math.Abs(durationMs - c.DurationMs) / 1000.0;
            score += diff <= 4 ? .25 : diff <= 12 ? .12 : diff <= 30 ? 0 : -.5; // a different cut/edit
        }
        else score += .05;
        return score;
    }

    static HashSet<string> Words(string s)
        => new(Norm(s).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => !Filler.Contains(w)));

    static string Norm(string s)
    {
        s = (s ?? "").ToLowerInvariant().Replace('’', '\'').Replace("'", "");
        s = Regex.Replace(s, @"[^\p{L}\p{N}]+", " ");
        return Regex.Replace(s, @"\s+", " ").Trim();
    }
}
