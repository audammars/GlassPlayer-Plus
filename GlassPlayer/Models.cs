using System.Collections.Generic;

namespace GlassPlayer;

public sealed class SavedPlaylist
{
    public string Name { get; set; } = "Imported playlist";
    public string SpotifyId { get; set; } = "";
    // Spotify's version stamp from the last sync: unchanged = nothing to download.
    public string SpotifySnapshot { get; set; } = "";
    // Brought in automatically from your Spotify library (removed again if you unfollow it there).
    // Playlists imported from a pasted link stay false and are never removed by sync.
    public bool SpotifyAuto { get; set; }
    // Set for playlists imported from your SoundCloud account ("likes" = your Likes).
    public string SoundCloudId { get; set; } = "";
    // Optional user-selected local image path. Empty means use the first track's art.
    public string Artwork { get; set; } = "";
    public List<Track> Tracks { get; set; } = new();
}

public sealed class LibraryRow
{
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string? Art { get; set; }
    public string DurationText { get; set; } = "";
    public Track? Track { get; set; }
    public SavedPlaylist? Playlist { get; set; }
    public bool IsEditablePlaylist { get; set; }
    public bool IsLibraryPlaylist { get; set; }
    public bool IsQueued { get; set; }
    public bool IsArtistsEntry { get; set; }   // the "Followed artists" row on the Spotify home
    public string? ArtistId { get; set; }      // a followed artist (opens their top songs)
}

public sealed record FollowedArtist(string Id, string Name, string? Image);

public sealed class LibraryPlaylistPreferences
{
    public string Name { get; set; } = "My Library";
    public string Artwork { get; set; } = "";
    // "Deleting" the built-in library only hides its row: the songs are still used by the
    // queue and re-added by every Spotify sync, so wiping them would just bring it back.
    public bool Hidden { get; set; }
}
