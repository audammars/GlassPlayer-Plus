# GlassPlayer+

A music player for Windows and Mac with a frosted-glass look. Play Spotify, SoundCloud, YouTube Music and your own music files from one smooth, minimal app.

**Heavily inspired by** [Jonzu00](https://github.com/Jonzu00) ([original GlassPlayer](https://github.com/Jonzu00/GlassPlayer))

**Improved by** [audammars](https://github.com/audammars)

> GlassPlayer+ is built on the original GlassPlayer source code and extends it with many new features (see [What's new in GlassPlayer+](#whats-new-in-glassplayer)). It's licensed under GPL-3.0, like the original.

## Features

- **Spotify**: just sign in; all your playlists, Liked Songs and followed artists come in automatically, and Premium plays inside the app (no Spotify app needed)
- **SoundCloud**: search and stream instantly, or sign in to bring in your Likes and playlists
- **YouTube Music** search, and **local music files**
- **Synced lyrics**: Spotify-style lyrics that follow the song; click a line to jump to it
- **Full screen**: big centred cover over a blurred backdrop, with the song's **official music video** playing silently behind it when one exists
- **Mini player**: small always-on-top window with cover and controls
- **Media keys**: keyboard play/pause/next/previous and the Windows media overlay work
- **Resume**: reopens on the song you were playing, paused where you left it, with your queue
- **Queue, shuffle, repeat** (off / all / one)
- If Spotify can't play a song in your country, GlassPlayer finds the same song on SoundCloud or YouTube Music and plays it from there
- Smooth scrolling and animations, Windows 11 acrylic styling

### Keyboard shortcuts

| Key | Action |
|---|---|
| Space | Play / pause |
| Ctrl+← / Ctrl+→ | Previous / next |
| Ctrl+S | Shuffle |
| R | Repeat (off / all / one) |
| L | Lyrics |
| F or F11 | Full screen |
| M | Mini player |
| Esc | Close lyrics / full screen / search |

On a Mac, use ⌘ instead of Ctrl.

## Download

### Mac

Needs macOS 14 (Sonoma) or newer. From the [Releases](../../releases) page, download the file for your Mac (Apple menu → About This Mac shows which chip you have):

- **Apple silicon** (M1 or newer): `GlassPlayer-…-mac-apple-silicon.dmg`
- **Intel**: `GlassPlayer-…-mac-intel.dmg`

Open it and drag **GlassPlayer+** into **Applications**. The app isn't signed with a paid Apple developer account, so macOS blocks it the first time: open it once, then go to **System Settings → Privacy & Security**, scroll down and click **Open Anyway**. Nothing else needs installing.

Differences from the Windows app: Spotify Premium songs play through the Spotify desktop app, which must be installed, rather than inside GlassPlayer+. Sign-ins are kept in your Mac's Keychain.

### Windows

Get the latest version from the [Releases](../../releases) page: download the zip, extract it anywhere and run `GlassPlayer.exe`.

GlassPlayer needs the free [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) (x64). Windows will offer to install it the first time if it's missing.

## Spotify

Open **Settings → Accounts → Connect** and log in with your Spotify account. That's it: GlassPlayer+ brings in **all your playlists**, your **Liked Songs** and the **artists you follow**, and keeps them in sync. With **Spotify Premium**, songs play from Spotify. On a **free** account, GlassPlayer+ plays the same songs from SoundCloud or YouTube Music instead.

GlassPlayer+'s Spotify connection is in Spotify's developer mode, which only lets accounts the app's owner has added sign in (up to 5). If sign-in says your account isn't allowed yet, ask [audammars](https://github.com/audammars) to add the email of your Spotify account. Spotify also requires the owner of a developer-mode app to have Premium.

<details>
<summary>Use your own Spotify app instead (optional)</summary>

1. Go to the [Spotify Developer Dashboard](https://developer.spotify.com/dashboard), log in and create an app.
2. Add this Redirect URI to the app: `http://127.0.0.1:5543/callback`
3. Tick **Web API** and **Web Playback SDK**, then save, and copy the app's **Client ID**.
4. Create `%AppData%\GlassPlayer\config.json` (paste that path into File Explorer's address bar; on a Mac: `~/Library/Application Support/GlassPlayer/config.json`) with:

   ```json
   {
     "SPOTIFY_CLIENT_ID": "your-client-id-here"
   }
   ```

5. Restart GlassPlayer+ and connect Spotify in **Settings**. Add your own Spotify account under **User Management** in the dashboard.

</details>

## SoundCloud

Search and playback work without an account. To bring in your Likes and playlists, open **Settings → SoundCloud → Connect** and sign in on SoundCloud's page. Your login is stored encrypted on your PC only. Signing in with email/password, Apple or Facebook works; Google sign-in is blocked inside apps by Google.

## Building from source

You need Windows and the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (or Visual Studio 2022 with the .NET desktop workload).

```
git clone https://github.com/audammars/GlassPlayer-Plus.git
cd GlassPlayer-Plus/GlassPlayer
dotnet run
```

GlassPlayer downloads [yt-dlp](https://github.com/yt-dlp/yt-dlp) into `%LocalAppData%\GlassPlayer\tools` the first time it needs it (YouTube Music playback, music videos).

### Mac

The Mac app is in `GlassPlayer.Mac` and shares its music code with the Windows app. On a Mac with the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), `GlassPlayer.Mac/build-mac.sh` makes the `.dmg`. It bundles [VLC](https://www.videolan.org)'s audio engine (GPL). `dotnet run` in that folder also works on Windows, for trying changes without a Mac.

## What's new in GlassPlayer+

- Smooth pixel scrolling, draggable scrollbar, reworked animations and a new glass button design
- SoundCloud / Spotify switch that filters playlists and searches by service
- Synced lyrics (via [LRCLIB](https://lrclib.net)), full screen with official music-video backdrops
- SoundCloud account sign-in with Likes and playlist sync, and instant SoundCloud streaming
- Region-locked Spotify songs play from SoundCloud / YouTube Music instead of failing
- Media keys, Windows media overlay, resume where you left off, repeat, mini player

## License

GlassPlayer+ is licensed under the GNU General Public License v3.0. See [LICENSE](LICENSE).

Based on the original [GlassPlayer](https://github.com/Jonzu00/GlassPlayer) by Jonzu00.
