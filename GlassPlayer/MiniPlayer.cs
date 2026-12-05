using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace GlassPlayer;

/// <summary>
/// A small always-on-top player (cover, title, progress, previous/play/next). Drag it
/// anywhere; the expand button (or closing it) brings the full window back.
/// </summary>
sealed class MiniPlayerWindow : Window
{
    readonly MainWindow main;
    readonly DispatcherTimer tick = new(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(250) };
    readonly ImageBrush cover = new() { Stretch = Stretch.UniformToFill };
    readonly TextBlock title = new() { FontSize = 13.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly TextBlock artist = new() { FontSize = 11.5, Opacity = .6, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 1, 0, 0) };
    readonly Border progressFill = new() { Background = Brushes.White, CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
    readonly Grid progressTrack = new() { Height = 3, Margin = new Thickness(0, 9, 0, 0) };
    readonly Button play;

    public MiniPlayerWindow(MainWindow main)
    {
        this.main = main;
        Title = "Glass";
        Icon = main.Icon;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true; // rounded, shadowed card
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        Width = 380;
        Height = 120;
        Foreground = Brushes.White;
        FontFamily = main.FontFamily;
        var area = SystemParameters.WorkArea;
        Left = area.Right - Width - 16;
        Top = area.Bottom - Height - 16;

        Button IconButton(string glyph, double size, string tip, Action click)
        {
            var b = new Button { Content = glyph, Style = (Style)main.FindResource("BareIcon"), Width = size, Height = size, ToolTip = tip, Focusable = false };
            b.Click += (_, _) => click();
            return b;
        }
        play = new Button { Style = (Style)main.FindResource("PlayCircle"), Width = 38, Height = 38, FontSize = 15, Margin = new Thickness(6, 0, 6, 0), Focusable = false, Content = "" };
        play.Click += (_, _) => main.MiniTogglePlay();

        var art = new Border { Width = 72, Height = 72, CornerRadius = new CornerRadius(14), Background = new SolidColorBrush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF)) };
        var artImage = new Border { CornerRadius = new CornerRadius(14), Background = cover };
        art.Child = artImage;

        progressTrack.Children.Add(new Border { Background = new SolidColorBrush(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)), CornerRadius = new CornerRadius(2) });
        progressTrack.Children.Add(progressFill);

        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 8, 0) };
        info.Children.Add(title);
        info.Children.Add(artist);
        info.Children.Add(progressTrack);

        var controls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        controls.Children.Add(IconButton("", 32, "Previous", main.MiniPrevious));
        controls.Children.Add(play);
        controls.Children.Add(IconButton("", 32, "Next", main.MiniNext));

        var expand = IconButton("", 26, "Back to the full player", Close);
        expand.FontSize = 10;
        expand.HorizontalAlignment = HorizontalAlignment.Right;
        expand.VerticalAlignment = VerticalAlignment.Top;
        expand.Margin = new Thickness(0, -6, -6, 0);

        var layout = new Grid();
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layout.ColumnDefinitions.Add(new ColumnDefinition());
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(info, 1);
        Grid.SetColumn(controls, 2);
        layout.Children.Add(art);
        layout.Children.Add(info);
        layout.Children.Add(controls);

        var stack = new Grid();
        stack.Children.Add(layout);
        stack.Children.Add(expand);

        Content = new Border
        {
            Margin = new Thickness(12),
            Padding = new Thickness(12),
            CornerRadius = new CornerRadius(22),
            Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x1E, 0x1E, 0x25)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 4, Direction = 270, Opacity = .45 },
            Child = stack
        };

        MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
        tick.Tick += (_, _) => Refresh();
        Loaded += (_, _) => { Refresh(); tick.Start(); };
        Closed += (_, _) => tick.Stop();
        Opacity = 0;
        Loaded += (_, _) => BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
    }

    void Refresh()
    {
        var track = main.MiniTrack;
        title.Text = track?.Title ?? "Nothing playing";
        artist.Text = track?.Artist ?? "";
        if (!ReferenceEquals(cover.ImageSource, main.MiniCover)) cover.ImageSource = main.MiniCover;
        play.Content = main.MiniIsPlaying ? "" : "";
        double width = progressTrack.ActualWidth;
        progressFill.Width = width > 0 ? width * Math.Clamp(main.MiniProgress, 0, 1) : 0;
    }
}
