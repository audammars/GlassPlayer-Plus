using System;
using System.Windows.Threading;
using Windows.Media;
using Windows.Storage.Streams;

namespace GlassPlayer;

/// <summary>
/// Registers GlassPlayer with Windows' media controls: the keyboard's play/pause/next/previous
/// keys work even when the window isn't focused, and the song, artist and cover show in the
/// media panel of the volume flyout / lock screen. Uses a silent Windows MediaPlayer only to
/// own the session; GlassPlayer's real audio still plays through its own engine.
/// </summary>
sealed class MediaSession
{
    readonly Windows.Media.Playback.MediaPlayer owner = new();
    readonly SystemMediaTransportControls smtc;
    readonly Dispatcher ui;
    DateTime lastTimeline;

    public event Action? Play, Pause, Next, Previous;
    public event Action<TimeSpan>? SeekRequested;

    public MediaSession(Dispatcher ui)
    {
        this.ui = ui;
        owner.CommandManager.IsEnabled = false; // we drive the controls ourselves
        smtc = owner.SystemMediaTransportControls;
        smtc.IsEnabled = true;
        smtc.IsPlayEnabled = smtc.IsPauseEnabled = smtc.IsNextEnabled = smtc.IsPreviousEnabled = true;
        smtc.PlaybackStatus = MediaPlaybackStatus.Closed;
        smtc.ButtonPressed += (_, e) => ui.InvokeAsync(() =>
        {
            switch (e.Button)
            {
                case SystemMediaTransportControlsButton.Play: Play?.Invoke(); break;
                case SystemMediaTransportControlsButton.Pause: Pause?.Invoke(); break;
                case SystemMediaTransportControlsButton.Next: Next?.Invoke(); break;
                case SystemMediaTransportControlsButton.Previous: Previous?.Invoke(); break;
            }
        });
        smtc.PlaybackPositionChangeRequested += (_, e) => ui.InvokeAsync(() => SeekRequested?.Invoke(e.RequestedPlaybackPosition));
    }

    public void SetTrack(Track track)
    {
        try
        {
            var updater = smtc.DisplayUpdater;
            updater.ClearAll();
            updater.Type = MediaPlaybackType.Music;
            updater.MusicProperties.Title = track.Title ?? "";
            updater.MusicProperties.Artist = track.Artist ?? "";
            if (Uri.TryCreate(track.Art, UriKind.Absolute, out var art) && (art.Scheme == Uri.UriSchemeHttps || art.Scheme == Uri.UriSchemeHttp))
                updater.Thumbnail = RandomAccessStreamReference.CreateFromUri(art);
            updater.Update();
        }
        catch { /* the overlay is a nice-to-have; never let it break playback */ }
    }

    public void SetPlaying(bool playing)
    {
        try { smtc.PlaybackStatus = playing ? MediaPlaybackStatus.Playing : MediaPlaybackStatus.Paused; } catch { }
    }

    /// <summary>Keeps the overlay's progress bar in step (throttled to once a second).</summary>
    public void SetTimeline(long positionMs, long lengthMs)
    {
        if (lengthMs <= 0 || (DateTime.UtcNow - lastTimeline).TotalMilliseconds < 1000) return;
        lastTimeline = DateTime.UtcNow;
        try
        {
            var length = TimeSpan.FromMilliseconds(lengthMs);
            smtc.UpdateTimelineProperties(new SystemMediaTransportControlsTimelineProperties
            {
                StartTime = TimeSpan.Zero,
                EndTime = length,
                MinSeekTime = TimeSpan.Zero,
                MaxSeekTime = length,
                Position = TimeSpan.FromMilliseconds(Math.Clamp(positionMs, 0, lengthMs))
            });
        }
        catch { }
    }
}
