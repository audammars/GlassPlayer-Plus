using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace GlassPlayer;

/// <summary>
/// SoundCloud's real sign-in page. When the site sets its login cookie the window closes by
/// itself and hands the key back. Your password is never seen.
/// </summary>
sealed class SoundCloudLoginWindow : Window
{
    readonly NativeWebView web = new();
    readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromMilliseconds(700) };
    bool checking;
    internal bool CanReadCookies => web.TryGetCookieManager() != null;

    public SoundCloudLoginWindow()
    {
        Title = "Sign in to SoundCloud";
        Width = 520; Height = 760;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(0x12, 0x12, 0x14));
        Content = web;
        Opened += (_, _) => { web.Navigate(new Uri("https://soundcloud.com/signin")); poll.Start(); };
        Closed += (_, _) => poll.Stop();
        poll.Tick += async (_, _) => await CheckAsync();
    }

    async Task CheckAsync()
    {
        if (checking || web.TryGetCookieManager() is not { } cookies) return;
        checking = true;
        try
        {
            var login = (await cookies.GetCookiesAsync()).FirstOrDefault(c => c.Name == "oauth_token" && c.Domain.EndsWith("soundcloud.com") && !string.IsNullOrWhiteSpace(c.Value));
            if (login == null) return;
            poll.Stop();
            // The page's own copy isn't needed any more; signing out later then really signs out.
            try { cookies.DeleteCookie(login); } catch { }
            Close(login.Value);
        }
        catch { }
        finally { checking = false; }
    }
}
