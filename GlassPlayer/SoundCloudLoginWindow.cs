using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace GlassPlayer;

/// <summary>
/// A window showing SoundCloud's real sign-in page. When the site sets its login cookie the
/// window closes by itself and hands the key back. Uses its own browser profile.
/// </summary>
sealed class SoundCloudLoginWindow : Window
{
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    readonly WebView2 web = new();
    readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromMilliseconds(700) };
    public string? Token { get; private set; }

    public SoundCloudLoginWindow()
    {
        Title = "Sign in to SoundCloud";
        Width = 520;
        Height = 760;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(0x12, 0x12, 0x14));
        ShowInTaskbar = false;
        Content = web;
        SourceInitialized += (_, _) =>
        {
            int dark = 1;
            DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref dark, 4); // dark title bar
        };
        Loaded += async (_, _) => await StartAsync();
        Closed += (_, _) => { poll.Stop(); web.Dispose(); };
    }

    async Task StartAsync()
    {
        try
        {
            Directory.CreateDirectory(SoundCloudAccount.WebDataFolder);
            var env = await CoreWebView2Environment.CreateAsync(null, SoundCloudAccount.WebDataFolder);
            await web.EnsureCoreWebView2Async(env);
            web.CoreWebView2.Navigate("https://soundcloud.com/signin");
            poll.Tick += async (_, _) => await CheckCookieAsync();
            poll.Start();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Couldn't open the SoundCloud sign-in page: " + ex.Message, "SoundCloud");
            Close();
        }
    }

    async Task CheckCookieAsync()
    {
        if (web.CoreWebView2 == null || Token != null) return;
        try
        {
            var cookies = await web.CoreWebView2.CookieManager.GetCookiesAsync("https://soundcloud.com");
            var login = cookies.FirstOrDefault(c => c.Name == "oauth_token" && !string.IsNullOrWhiteSpace(c.Value));
            if (login == null) return;
            Token = login.Value;
            poll.Stop();
            DialogResult = true; // closes the window
        }
        catch { }
    }
}
