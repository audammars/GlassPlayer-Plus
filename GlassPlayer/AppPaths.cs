using System;
using System.IO;

namespace GlassPlayer;

/// <summary>Where GlassPlayer keeps its files. On a Mac both are ~/Library/Application Support/GlassPlayer.</summary>
static class AppPaths
{
    // GLASSPLAYER_DATA points a test run at its own folder, away from your real playlists.
    static readonly string? Override = Environment.GetEnvironmentVariable("GLASSPLAYER_DATA");

    public static readonly string Local = Folder(Environment.SpecialFolder.LocalApplicationData);
    public static readonly string Roaming = Folder(Environment.SpecialFolder.ApplicationData);

    static string Folder(Environment.SpecialFolder kind)
        => string.IsNullOrWhiteSpace(Override) ? Path.Combine(Environment.GetFolderPath(kind), "GlassPlayer") : Override;
}
