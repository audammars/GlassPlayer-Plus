using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace GlassPlayer;

/// <summary>Draws one icon in the surrounding text colour, sized by Width/Height or else the font size.</summary>
public class Glyph : Control
{
    public static readonly StyledProperty<Geometry?> DataProperty = AvaloniaProperty.Register<Glyph, Geometry?>(nameof(Data));
    public Geometry? Data { get => GetValue(DataProperty); set => SetValue(DataProperty, value); }

    static Glyph()
    {
        AffectsRender<Glyph>(DataProperty, TextElement.ForegroundProperty);
        AffectsMeasure<Glyph>(DataProperty, TextElement.FontSizeProperty);
    }

    protected override Size MeasureOverride(Size available)
    {
        double size = GetValue(TextElement.FontSizeProperty);
        return new Size(size, size);
    }

    public override void Render(DrawingContext context)
    {
        if (Data is not { } shape) return;
        // The shapes leave a margin inside their 24 x 24 grid, so draw a little larger to match text.
        double scale = Math.Min(Bounds.Width, Bounds.Height) * 1.25 / 24;
        var move = Matrix.CreateTranslation(-12, -12) * Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(Bounds.Width / 2, Bounds.Height / 2);
        using (context.PushTransform(move)) context.DrawGeometry(GetValue(TextElement.ForegroundProperty), null, shape);
    }
}

/// <summary>A cover that loads itself from a web address or file, off the UI thread, with a small shared cache.</summary>
public class ArtImage : Image
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(12) };
    static readonly Dictionary<string, Bitmap> Cache = new();
    static readonly Queue<string> Order = new();

    public static readonly StyledProperty<string?> UrlProperty = AvaloniaProperty.Register<ArtImage, string?>(nameof(Url));
    public string? Url { get => GetValue(UrlProperty); set => SetValue(UrlProperty, value); }

    protected override Type StyleKeyOverride => typeof(Image);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == UrlProperty) _ = LoadAsync(Url);
    }

    async Task LoadAsync(string? url)
    {
        Source = null;
        if (string.IsNullOrWhiteSpace(url)) return;
        if (Cache.TryGetValue(url, out var known)) { Source = known; return; }
        try
        {
            // Rows are reused while scrolling: only fetch covers that are still wanted a moment later.
            await Task.Delay(90);
            if (Url != url) return;
            var bytes = await BytesAsync(url);
            var bitmap = await Task.Run(() => Bitmap.DecodeToWidth(new MemoryStream(bytes), 220));
            // Dropped covers may still be on screen, so they're left for the garbage collector.
            if (Cache.TryAdd(url, bitmap)) { Order.Enqueue(url); if (Order.Count > 240) Cache.Remove(Order.Dequeue()); }
            if (Url == url) Source = bitmap;
        }
        catch { /* a missing cover just stays blank */ }
    }

    public static async Task<byte[]> BytesAsync(string url)
    {
        url = url.Trim().Replace("&amp;", "&");
        if (url.StartsWith("//")) url = "https:" + url;
        return url.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? await Http.GetByteArrayAsync(url) : await File.ReadAllBytesAsync(url);
    }
}
