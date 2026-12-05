using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace GlassPlayer;

/// <summary>
/// Finds a song's official music video on YouTube Music and downloads a silent, video-only
/// copy (H.264 so Windows can decode it without extra codecs) into the app cache, for the
/// full-screen backdrop. The normal cache cleanup removes these after a few days.
/// </summary>
static class MusicVideo
{
    static readonly Dictionary<string, string?> FoundIds = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, Task<string?>> Downloads = new();
    static readonly object Gate = new();

    // Uploads that aren't the actual music video.
    static readonly string[] Unwanted = { "acapella", "a cappella", "lyric", "lyrics", "audio", "instrumental", "karaoke", "cover", "sped up", "slowed", "reverb", "8d", "live", "remix", "visualizer", "visualiser", "teaser", "trailer", "snippet", "behind the scenes", "reaction" };

    /// <summary>Returns the YouTube video id of the song's music video, or null if there isn't one.</summary>
    public static async Task<string?> FindIdAsync(Track track)
    {
        string title = Lyrics.CleanTitle(track.Title);
        string artist = Lyrics.MainArtist(track.Artist);
        string key = artist + "\u001f" + title;
        lock (Gate) { if (FoundIds.TryGetValue(key, out var known)) return known; }

        string nTitle = Norm(title), nArtist = Norm(artist);
        // "Sunflower - Spider-Man: Into the Spider-Verse" → the video is just "Sunflower (…)".
        string nBase = Norm(Regex.Split(title, @"\s+[-–—]\s+|\s*[\(\[]")[0]);
        if (nBase.Length < 2) nBase = nTitle;
        string? id = null;
        int checkedCount = 0;
        var tried = new HashSet<string>();
        bool unsure = false;
        // "official video" makes YouTube Music list the real video first (Starboy, Levitating
        // only show up this way); the plain search is the backup.
        foreach (var query in new[] { $"{artist} {title} official video", $"{artist} {title}" })
        {
            if (id != null || nTitle.Length == 0 || checkedCount > 3) break;
            List<(Track Track, string VideoType)> results;
            try { results = await YouTubeMusic.SearchVideosAsync(query); }
            catch { unsure = true; continue; }
            foreach (var (r, type) in results.Take(10))
            {
                if (!tried.Add(r.Id)) continue;
                // Only YouTube Music's "official music video" class (posted by the artist or
                // their label). Fan uploads, lyric videos, covers and edits are "UGC" and are
                // never used; if there's no official video the ambient cover stays.
                if (!type.Equals("OMV", StringComparison.OrdinalIgnoreCase)) continue;
                string rt = Norm(r.Title), ra = Norm(r.Artist);
                // Same song: the video title must be the song title, optionally followed by a
                // tag like "(Official Music Video)" — not a different song by the same artist.
                if (!TitleMatches(rt, nTitle) && !TitleMatches(rt, nBase)) continue;
                // Posted under the artist's own name (YouTube Music shows the artist for OMVs).
                if (nArtist.Length > 0 && !ra.Contains(nArtist)) continue;
                // Official audio, visualizers, live performances etc. aren't the music video.
                if (Unwanted.Any(w => HasWord(rt, w) && !HasWord(nTitle, w))) continue;
                // YouTube Music's label isn't always right (it has tagged fan lyric uploads as
                // official), so confirm against the real YouTube page before using it.
                if (++checkedCount > 3) break;
                var genuine = await IsGenuineAsync(r.Id, TitleMatches(rt, nTitle) ? nTitle : nBase, nArtist);
                if (genuine == null) unsure = true;
                if (genuine != true) continue;
                id = r.Id;
                break;
            }
        }
        // A check that failed for a passing reason isn't remembered as "no video".
        if (id != null || !unsure) lock (Gate) { FoundIds[key] = id; }
        return id;
    }

    /// <summary>Downloads (or reuses) the video and returns the local file path.</summary>
    /// <summary>Max video height to download (Settings → Full screen → Video quality).</summary>
    public static int MaxHeight { get; set; } = 720;

    public static Task<string?> DownloadAsync(string id, bool fallbackFormat = false)
    {
        string key = (fallbackFormat ? "mvb" : MaxHeight >= 720 ? "mv" : "mv" + MaxHeight + "_") + id;
        lock (Gate)
        {
            if (Downloads.TryGetValue(key, out var running)) return running;
            var task = DownloadCoreAsync(id, key, fallbackFormat);
            Downloads[key] = task;
            return task;
        }
    }

    static async Task<string?> DownloadCoreAsync(string id, string key, bool fallbackFormat)
    {
        try
        {
            var hit = Cache.Find(key);
            if (hit != null) return hit;
            await Dlp.EnsureAsync();
            Directory.CreateDirectory(Cache.Dir);
            // Normal: 720p H.264 video-only. Fallback: classic 360p MP4, which every
            // Windows player handles if the first one won't open.
            string format = fallbackFormat ? "18" : $"bv*[vcodec^=avc1][height<={MaxHeight}][ext=mp4]/18";
            await Dlp.RunAsync($"-f \"{format}\" --no-playlist --no-warnings -q --no-progress -o \"{Path.Combine(Cache.Dir, key)}.%(ext)s\" \"https://www.youtube.com/watch?v={id}\"");
            return Cache.Find(key);
        }
        catch
        {
            lock (Gate) { Downloads.Remove(key); } // allow a retry later
            return null;
        }
    }

    /// <summary>
    /// Checks the actual YouTube upload: its real title must be this song with no
    /// lyric/audio/cover tags, and it must come from the artist's own channel (including their
    /// VEVO), or from a label/platform channel whose upload is titled as the (music) video and is
    /// verified or widely watched. Very low view counts are rejected: official videos are never obscure.
    /// </summary>
    static async Task<bool?> IsGenuineAsync(string id, string nTitle, string nArtist)
    {
        try
        {
            await Dlp.EnsureAsync();
            string output = await Dlp.RunAsync(
                $"--no-warnings --skip-download --no-playlist --print \"%(title)s\t%(channel)s\t%(uploader)s\t%(channel_is_verified)s\t%(view_count)s\" \"https://www.youtube.com/watch?v={id}\"");
            var parts = output.Trim().Split('\t');
            if (parts.Length < 5) return false;
            string title = Norm(parts[0]);
            string channel = Norm(parts[1] + " " + parts[2]).Replace(" ", "");
            bool verified = parts[3].Trim().Equals("True", StringComparison.OrdinalIgnoreCase);
            long.TryParse(parts[4].Trim(), out long views);

            if (!title.Contains(nTitle)) return false;
            if (Unwanted.Any(w => HasWord(title, w) && !HasWord(nTitle, w))) return false;

            string artistKey = nArtist.Replace(" ", "");
            bool artistsOwn = artistKey.Length > 0 && channel.Contains(artistKey) && (verified || channel.Contains("vevo"));
            // Many official videos premiere on a label or music platform's channel (e.g. Central
            // Cee's "Molly" on GRM Daily, titled "[Music Video]"), which YouTube may not report as
            // verified. Accept those when the upload calls itself the video and is widely watched.
            bool labelOrPlatform = HasWord(title, "video") && (verified || views >= 100_000);
            if (!artistsOwn && !labelOrPlatform) return false;
            return views >= 10_000;
        }
        catch { return null; } // couldn't check (network, YouTube busy): try again next time
    }

    static bool TitleMatches(string rt, string t) =>
        t.Length > 0 && (rt == t || rt.StartsWith(t + " ") || rt.Contains(" " + t + " ") || rt.EndsWith(" " + t));

    static bool HasWord(string text, string word) => (" " + text + " ").Contains(" " + word + " ");

    static string Norm(string s)
    {
        s = (s ?? "").ToLowerInvariant().Replace('’', '\'').Replace("'", "");
        s = Regex.Replace(s, @"[^\p{L}\p{N}]+", " ");
        return Regex.Replace(s, @"\s+", " ").Trim();
    }
}
