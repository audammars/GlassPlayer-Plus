using System;
using System.IO;
using System.Text.Json;

namespace GlassPlayer;

class AppSettings
{
    public bool Autoplay { get; set; } = true;
    public bool LaunchSpotify { get; set; } = true;
    public bool AmbientGlow { get; set; } = true;
    public bool RememberVolume { get; set; } = true;
    public double Volume { get; set; } = 0.8;
    public string LastProvider { get; set; } = "SoundCloud";
    public string Repeat { get; set; } = "Off"; // Off / All / One
    public bool AutoSync { get; set; } = true;          // sync SoundCloud/Spotify playlists at startup
    public bool ResumeSession { get; set; } = true;     // reopen on the last song, paused where you left it
    public bool FullscreenVideos { get; set; } = true;  // official music videos behind full screen
    public bool FullscreenAutoHide { get; set; } = true; // fade controls/cursor when idle in full screen
    public int VideoQuality { get; set; } = 720;        // 480 or 720
    public int CrossfadeSeconds { get; set; }           // 0 = off; 3 / 6 / 9 / 12
    public DateTime SpotifyCooldownUntilUtc { get; set; } // set when Spotify rate-limits playlist sync

    static readonly string File_ = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GlassPlayer", "settings.json");

    public static AppSettings Load()
    {
        try { return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(File_)) ?? new(); }
        catch { return new(); }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(File_)!);
            File.WriteAllText(File_, JsonSerializer.Serialize(this));
        }
        catch { }
    }
}
