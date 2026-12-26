using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia.Threading;

namespace GlassPlayer;

/// <summary>Keyboard media keys, AirPods controls and the Now Playing panel in Control Centre.</summary>
sealed unsafe class MacMedia
{
    const string ObjC = "/usr/lib/libobjc.A.dylib";
    [DllImport(ObjC)] static extern IntPtr objc_getClass(string name);
    [DllImport(ObjC)] static extern IntPtr sel_registerName(string name);
    [DllImport(ObjC)] static extern IntPtr objc_allocateClassPair(IntPtr super, string name, IntPtr extra);
    [DllImport(ObjC)] static extern void objc_registerClassPair(IntPtr cls);
    [DllImport(ObjC)] static extern bool class_addMethod(IntPtr cls, IntPtr sel, IntPtr imp, string types);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern IntPtr Send(IntPtr obj, IntPtr sel);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern IntPtr Send(IntPtr obj, IntPtr sel, IntPtr a);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern IntPtr Send(IntPtr obj, IntPtr sel, IntPtr a, IntPtr b);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern IntPtr SendDouble(IntPtr obj, IntPtr sel, double a);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern double GetDouble(IntPtr obj, IntPtr sel);
    static IntPtr S(string name) => sel_registerName(name);

    static MacMedia? current;
    public event Action? Play, Pause, Toggle, Next, Previous;
    public event Action<TimeSpan>? SeekRequested;

    readonly IntPtr framework, center;
    Track? track;
    bool playing;
    long position, length;
    DateTime lastSent;

    public MacMedia()
    {
        framework = NativeLibrary.Load("/System/Library/Frameworks/MediaPlayer.framework/MediaPlayer");
        center = Send(objc_getClass("MPNowPlayingInfoCenter"), S("defaultCenter"));
        current = this;

        var cls = objc_allocateClassPair(objc_getClass("NSObject"), "GlassPlayerRemote", IntPtr.Zero);
        void Method(string sel, delegate* unmanaged<IntPtr, IntPtr, IntPtr, nint> f) => class_addMethod(cls, S(sel), (IntPtr)f, "q@:@");
        Method("play:", &OnPlay); Method("pause:", &OnPause); Method("toggle:", &OnToggle);
        Method("next:", &OnNext); Method("previous:", &OnPrevious); Method("seek:", &OnSeek);
        objc_registerClassPair(cls);
        var handler = Send(cls, S("new"));
        Handler = handler;
        var remote = Send(objc_getClass("MPRemoteCommandCenter"), S("sharedCommandCenter"));
        foreach (var (command, sel) in new[] { ("playCommand", "play:"), ("pauseCommand", "pause:"), ("togglePlayPauseCommand", "toggle:"),
                     ("nextTrackCommand", "next:"), ("previousTrackCommand", "previous:"), ("changePlaybackPositionCommand", "seek:") })
            Send(Send(remote, S(command)), S("addTarget:action:"), handler, S(sel));
    }

    internal IntPtr Handler { get; }
    /// <summary>For the self-test: presses a media key the way macOS does.</summary>
    internal void Simulate(string sel) => Send(Handler, S(sel), IntPtr.Zero);

    static nint Raise(Func<MacMedia, Action?> pick)
    {
        if (current is { } m) Dispatcher.UIThread.Post(() => pick(m)?.Invoke());
        return 0; // MPRemoteCommandHandlerStatusSuccess
    }
    [UnmanagedCallersOnly] static nint OnPlay(IntPtr self, IntPtr cmd, IntPtr e) => Raise(m => m.Play);
    [UnmanagedCallersOnly] static nint OnPause(IntPtr self, IntPtr cmd, IntPtr e) => Raise(m => m.Pause);
    [UnmanagedCallersOnly] static nint OnToggle(IntPtr self, IntPtr cmd, IntPtr e) => Raise(m => m.Toggle);
    [UnmanagedCallersOnly] static nint OnNext(IntPtr self, IntPtr cmd, IntPtr e) => Raise(m => m.Next);
    [UnmanagedCallersOnly] static nint OnPrevious(IntPtr self, IntPtr cmd, IntPtr e) => Raise(m => m.Previous);
    [UnmanagedCallersOnly] static nint OnSeek(IntPtr self, IntPtr cmd, IntPtr e)
    {
        if (e == IntPtr.Zero) return 0;
        var at = TimeSpan.FromSeconds(GetDouble(e, S("positionTime")));
        if (current is { } m) Dispatcher.UIThread.Post(() => m.SeekRequested?.Invoke(at));
        return 0;
    }

    public void SetTrack(Track t) { track = t; position = 0; length = t.DurationMs; Send(); }
    public void SetPlaying(bool on) { if (on != playing) { playing = on; Send(); } }
    public void SetTimeline(long pos, long len)
    {
        bool jumped = Math.Abs(pos - position - (playing ? (DateTime.UtcNow - lastSent).TotalMilliseconds : 0)) > 1500;
        if (!jumped && len == length) return; // macOS counts forward by itself
        position = pos; length = len;
        Send();
    }

    void Send()
    {
        if (track == null) return;
        lastSent = DateTime.UtcNow;
        var pool = Send(objc_getClass("NSAutoreleasePool"), S("new"));
        var info = Send(objc_getClass("NSMutableDictionary"), S("dictionary"));
        void Set(string constant, IntPtr value) => Send(info, S("setObject:forKey:"), value, Marshal.ReadIntPtr(NativeLibrary.GetExport(framework, constant)));
        Set("MPMediaItemPropertyTitle", Text(track.Title));
        Set("MPMediaItemPropertyArtist", Text(track.Artist));
        Set("MPMediaItemPropertyPlaybackDuration", Number(length / 1000.0));
        Set("MPNowPlayingInfoPropertyElapsedPlaybackTime", Number(position / 1000.0));
        Set("MPNowPlayingInfoPropertyPlaybackRate", Number(playing ? 1 : 0));
        Send(center, S("setNowPlayingInfo:"), info);
        Send(center, S("setPlaybackState:"), playing ? 1 : 2);
        Send(pool, S("drain"));
    }

    static IntPtr Number(double v) => SendDouble(objc_getClass("NSNumber"), S("numberWithDouble:"), v);
    static IntPtr Text(string s)
    {
        IntPtr utf8 = Marshal.StringToCoTaskMemUTF8(s ?? "");
        try { return Send(objc_getClass("NSString"), S("stringWithUTF8String:"), utf8); }
        finally { Marshal.FreeCoTaskMem(utf8); }
    }
}
