using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using LibVLCSharp.Shared;

namespace GlassPlayer;

/// <summary>
/// Plays the silent music video behind full screen. VLC decodes into memory and each frame is
/// drawn as a normal picture, so the controls and lyrics can sit on top of it.
/// </summary>
sealed unsafe class VideoBackdrop
{
    readonly Image target;
    readonly LibVLC lib;
    readonly MediaPlayer player;
    readonly object gate = new();
    IntPtr buffer;
    int width, height, frameQueued;
    WriteableBitmap? bitmap;

    public event Action? FirstFrame, Ended, Failed;
    bool shown;

    // Kept as fields: VLC holds on to these callbacks.
    readonly MediaPlayer.LibVLCVideoLockCb onLock;
    readonly MediaPlayer.LibVLCVideoDisplayCb onDisplay;
    readonly MediaPlayer.LibVLCVideoFormatCb onFormat;
    readonly MediaPlayer.LibVLCVideoCleanupCb onCleanup;

    public VideoBackdrop(Image target)
    {
        this.target = target;
        Vlc.Initialize();
        lib = new LibVLC("--no-audio", "--quiet");
        player = new MediaPlayer(lib);
        onFormat = Format; onCleanup = (ref IntPtr _) => { };
        onLock = Lock; onDisplay = (_, _) => QueueFrame();
        player.SetVideoFormatCallbacks(onFormat, onCleanup);
        player.SetVideoCallbacks(onLock, null, onDisplay);
        player.EndReached += (_, _) => Dispatcher.UIThread.Post(() => Ended?.Invoke());
        player.EncounteredError += (_, _) => Dispatcher.UIThread.Post(() => Failed?.Invoke());
    }

    uint Format(ref IntPtr opaque, IntPtr chroma, ref uint w, ref uint h, ref uint pitches, ref uint lines)
    {
        Marshal.Copy("BGRA"u8.ToArray(), 0, chroma, 4);
        lock (gate)
        {
            width = (int)w; height = (int)h;
            // Never freed while VLC might still write to it: only replaced when a bigger video needs more room.
            buffer = Marshal.ReAllocHGlobal(buffer, (IntPtr)(w * (h + 32) * 4));
        }
        pitches = w * 4;
        lines = h;
        return 1;
    }

    IntPtr Lock(IntPtr opaque, IntPtr planes) { Marshal.WriteIntPtr(planes, buffer); return IntPtr.Zero; }

    void QueueFrame()
    {
        if (Interlocked.Exchange(ref frameQueued, 1) == 0) Dispatcher.UIThread.Post(ShowFrame, DispatcherPriority.Render);
    }

    void ShowFrame()
    {
        Interlocked.Exchange(ref frameQueued, 0);
        lock (gate)
        {
            if (buffer == IntPtr.Zero || width == 0) return;
            if (bitmap == null || bitmap.PixelSize.Width != width || bitmap.PixelSize.Height != height)
                bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
            using var fb = bitmap.Lock();
            for (int y = 0; y < height; y++)
                Buffer.MemoryCopy((byte*)buffer + y * width * 4, (byte*)fb.Address + y * fb.RowBytes, fb.RowBytes, width * 4);
        }
        if (!ReferenceEquals(target.Source, bitmap)) target.Source = bitmap;
        target.InvalidateVisual();
        if (!shown) { shown = true; FirstFrame?.Invoke(); }
    }

    public void Open(string path)
    {
        shown = false;
        using var media = new Media(lib, path, FromType.FromPath, ":avcodec-hw=none");
        player.Play(media);
    }

    public void Stop() { shown = false; Task.Run(player.Stop); }
    public void SetPaused(bool on) => player.SetPause(on);
    public long TimeMs { get => player.Time; set => player.Time = value; }
    public long LengthMs => player.Length;
}
