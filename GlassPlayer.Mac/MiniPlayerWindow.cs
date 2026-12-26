using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace GlassPlayer;

/// <summary>A small always-on-top player. Drag it anywhere; expanding or closing it brings the full window back.</summary>
sealed class MiniPlayerWindow : Window
{
    readonly MainWindow main;
    readonly DispatcherTimer tick = new() { Interval = TimeSpan.FromMilliseconds(250) };
    readonly Image cover = new() { Stretch = Stretch.UniformToFill };
    readonly TextBlock title = new() { FontSize = 13.5, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly TextBlock artist = new() { FontSize = 11.5, Opacity = .6, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly Border fill = new() { Background = Brushes.White, CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
    readonly Panel track = new() { Height = 3, Margin = new Thickness(0, 9, 0, 0) };
    readonly Button play;

    static Geometry Ic(string key) => App.Icon(key);
    static Button Make(string icon, string style, double size, double glyph, string tip, Action click)
    {
        var b = new Button { Content = Ic(icon), Width = size, Height = size, FontSize = glyph, Focusable = false };
        b.Classes.Add(style);
        ToolTip.SetTip(b, tip);
        b.Click += (_, _) => click();
        return b;
    }

    public MiniPlayerWindow(MainWindow main)
    {
        this.main = main;
        Title = "GlassPlayer+";
        WindowDecorations = WindowDecorations.None;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Background = Brushes.Transparent;
        Foreground = Brushes.White;
        CanResize = false;
        Topmost = true;
        Width = 380; Height = 120;

        play = Make("IcPlay", "PlayCircle", 38, 15, "Play / pause", main.MiniTogglePlay);
        play.Margin = new Thickness(6, 0);
        track.Children.Add(new Border { Background = new SolidColorBrush(Color.FromArgb(0x38, 255, 255, 255)), CornerRadius = new CornerRadius(2) });
        track.Children.Add(fill);
        var art = new Border { Width = 72, Height = 72, CornerRadius = new CornerRadius(14), ClipToBounds = true, Background = new SolidColorBrush(Color.FromArgb(0x24, 255, 255, 255)), Child = cover };
        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 8, 0), Children = { title, artist, track } };
        var controls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { Make("IcPrev", "BareIcon", 32, 14, "Previous", main.MiniPrevious), play, Make("IcNext", "BareIcon", 32, 14, "Next", main.MiniNext) } };
        Grid.SetColumn(info, 1);
        Grid.SetColumn(controls, 2);
        var expand = Make("IcFullscreen", "BareIcon", 24, 10, "Back to the full player", Close);
        expand.HorizontalAlignment = HorizontalAlignment.Right;
        expand.VerticalAlignment = VerticalAlignment.Top;
        expand.Margin = new Thickness(0, -8, -8, 0);
        Content = new Border
        {
            Margin = new Thickness(12), Padding = new Thickness(12), CornerRadius = new CornerRadius(22),
            Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x1E, 0x1E, 0x25)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x2E, 255, 255, 255)), BorderThickness = new Thickness(1),
            BoxShadow = BoxShadows.Parse("0 4 12 0 #73000000"),
            Child = new Panel { Children = { new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Children = { art, info, controls } }, expand } }
        };
        PointerPressed += (_, e) => { if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e); };
        tick.Tick += (_, _) => Refresh();
        Opened += (_, _) =>
        {
            if (Screens.Primary is { } screen)
            {
                var area = screen.WorkingArea;
                Position = new PixelPoint(area.Right - (int)((Width + 16) * screen.Scaling), area.Bottom - (int)((Height + 16) * screen.Scaling));
            }
            Refresh();
            tick.Start();
        };
        Closed += (_, _) => tick.Stop();
    }

    void Refresh()
    {
        title.Text = main.MiniTrack?.Title ?? "Nothing playing";
        artist.Text = main.MiniTrack?.Artist ?? "";
        cover.Source = main.MiniCover;
        play.Content = Ic(main.MiniIsPlaying ? "IcPause" : "IcPlay");
        fill.Width = track.Bounds.Width * Math.Clamp(main.MiniProgress, 0, 1);
    }
}
