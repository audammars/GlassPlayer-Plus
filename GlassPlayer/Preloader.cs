using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace GlassPlayer;

/// <summary>A song ready to play: the track that will actually be heard and where its audio is.</summary>
sealed record ReadySong(Track Played, string Url, bool Alternative);

/// <summary>
/// Gets songs ready before you press play: the next songs in line and the song under the
/// mouse are looked up (stream address, or the same song on SoundCloud / YouTube Music)
/// ahead of time, so starting them is instant. Lookups are shared, so a song already being
/// prepared is never looked up twice.
/// </summary>
sealed class Preloader
{
    readonly IReadOnlyDictionary<string, IProvider> providers;
    readonly Dictionary<string, (Task<ReadySong?> Task, DateTime At)> items = new();

    public Preloader(IReadOnlyDictionary<string, IProvider> providers) => this.providers = providers;

    /// <param name="alternative">Play the same song from SoundCloud / YouTube Music instead of its own service.</param>
    public Task<ReadySong?> GetAsync(Track t, bool alternative)
    {
        string key = (alternative ? "alt|" : "") + t.Source + "|" + t.Id;
        lock (items)
        {
            if (items.TryGetValue(key, out var entry) && Fresh(entry.Task, entry.At)) return entry.Task;
            var task = alternative ? AlternativeAsync(t) : DirectAsync(t);
            items[key] = (task, DateTime.UtcNow);
            if (items.Count > 300)
                foreach (var old in items.OrderBy(kv => kv.Value.At).Take(100).Select(kv => kv.Key).ToList())
                    items.Remove(old);
            return task;
        }
    }

    // A finished lookup is reused while its address still works: local files while they exist,
    // YouTube addresses for 2 hours (they last ~6), SoundCloud's signed links for 4 minutes.
    // Once the song has been saved for replay, the local copy is used instead.
    static bool Fresh(Task<ReadySong?> task, DateTime at)
    {
        if (!task.IsCompleted) return true;
        if (task.IsFaulted || task.IsCanceled || task.Result is not { } song) return false;
        if (!song.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return File.Exists(song.Url);
        if (CacheKey(song.Played) is { } ck && Cache.Find(ck) != null) return false;
        var age = DateTime.UtcNow - at;
        return song.Url.Contains("googlevideo.com") ? age < TimeSpan.FromHours(2) : age < TimeSpan.FromMinutes(4);
    }

    async Task<ReadySong?> DirectAsync(Track t)
    {
        if (!providers.TryGetValue(t.Source, out var p)) return null;
        var url = await p.ResolveAsync(t);
        return url == null ? null : new ReadySong(t, url, false);
    }

    async Task<ReadySong?> AlternativeAsync(Track t)
    {
        var alt = await Alternatives.FindAsync(t, providers);
        if (alt == null) return null;
        string? url = null;
        try { url = await providers[alt.Source].ResolveAsync(alt); } catch { }
        if (url == null)
        {
            // That copy can't be streamed (some uploads are protected): try the best match
            // from the other service.
            var other = await Alternatives.FindAsync(t, providers, skipSource: alt.Source);
            if (other == null) return null;
            try { url = await providers[other.Source].ResolveAsync(other); } catch { }
            alt = other;
        }
        return url == null ? null : new ReadySong(alt, url, true);
    }

    /// <summary>Saves a streamed song to the cache in the background so it plays from disk next time.</summary>
    public static void KeepForReplay(ReadySong song)
    {
        if (!song.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return; // already local
        var t = song.Played;
        _ = Task.Run(async () =>
        {
            try
            {
                if (t.Source == "SoundCloud") await SoundCloud.SaveToCacheAsync(song.Url, "sc" + t.Id);
                else if (t.Source == "YouTube Music") await Dlp.DownloadAsync($"https://music.youtube.com/watch?v={t.Id}", "yt" + t.Id);
            }
            catch { }
        });
    }

    static string? CacheKey(Track t) => t.Source switch
    {
        "SoundCloud" => "sc" + t.Id,
        "YouTube Music" => "yt" + t.Id,
        _ => null
    };
}
