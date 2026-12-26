using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Templates;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;

namespace GlassPlayer;

public class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        // A button whose content is an icon shape draws it at the button's font size.
        DataTemplates.Add(new FuncDataTemplate<Geometry>((g, _) => new Glyph { Data = g }));
    }

    public override void OnFrameworkInitializationCompleted()
    {
        Dispatcher.UIThread.UnhandledException += (_, e) => { Report(e.Exception); e.Handled = Program.SelfTestFolder == null; };
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new MainWindow();
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>One of the shapes in Icons.axaml.</summary>
    public static Geometry Icon(string key) => Current!.TryGetResource(key, null, out var shape) && shape is Geometry g ? g : throw new KeyNotFoundException(key);

    public static void Report(Exception? ex)
    {
        Console.Error.WriteLine(ex);
        try
        {
            Directory.CreateDirectory(AppPaths.Local);
            File.AppendAllText(Path.Combine(AppPaths.Local, "crash.log"), $"{DateTime.Now}\n{ex}\n\n");
        }
        catch { }
    }
}
