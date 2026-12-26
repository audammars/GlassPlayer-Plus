using Avalonia;

namespace GlassPlayer;

static class Program
{
    /// <summary>Set by "--selftest folder": checks the app by itself and saves screenshots there.</summary>
    public static string? SelfTestFolder;

    [STAThread]
    public static void Main(string[] args)
    {
        int i = Array.IndexOf(args, "--selftest");
        if (i >= 0 && i + 1 < args.Length) SelfTestFolder = args[i + 1];
        AppDomain.CurrentDomain.UnhandledException += (_, e) => App.Report(e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => e.SetObserved();
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect();
}
