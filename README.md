# Xbox Discord Presence for Discord

Show what you're playing on your Xbox console, Xbox Cloud Gaming or PC Game Pass as your Discord status. A standalone Windows app that talks to Xbox Live and to the Discord app on your PC.

![The Xbox Discord Presence dashboard](docs/preview.png)

*The dashboard, shown with sample data.*

> This is an unofficial hobby project. It is not affiliated with, endorsed by or supported by Microsoft, Xbox or Discord. See [Disclaimer](#disclaimer).

## Contents

- [Features](#features)
- [Requirements](#requirements)
- [Install](#install)
- [First-time setup](#first-time-setup)
- [How it works](#how-it-works)
- [Using the app](#using-the-app)
- [Privacy and security](#privacy-and-security)
- [Troubleshooting](#troubleshooting)
- [Building from source](#building-from-source)

## Features

- **Console, cloud and PC games:** Reads your Xbox Live presence, and can also detect Xbox / Game Pass games running on the PC itself.
- **Real game names:** Matches the game against Discord's public list of detectable games, so it can show *Playing &lt;Game Name&gt;* with a console badge.
- **Session timer:** Keeps the elapsed time across app restarts.
- **Live stats:** Story progress, hours played, gamerscore and achievements, console name and latest achievement. What is available depends on what each game publishes.
- **Up to two buttons:** Xbox Store page, publisher website, Xbox profile, TrueAchievements, Xbox Clips (GamerDVR) or your own link.
- **Runs quietly:** System tray, start with Windows, recovery after sleep, network drops and Discord restarts.

## Requirements

- Windows 10 or 11, 64-bit
- The Discord **desktop** app (the browser version can't receive Rich Presence)
- Microsoft Edge WebView2 Runtime (normally already installed; used for the sign-in window)
- A Microsoft account with an Xbox profile

## Install

1. Download `xbox-discord-presence.exe` from [Releases](../../releases). No .NET install is needed.
2. Put it in its own folder somewhere you can write to, such as `Documents\xbox-discord-presence`. Its settings and logs are saved next to it.
3. Optional: check the download against `SHA256SUMS.txt`:
   ```powershell
   Get-FileHash .\xbox-discord-presence.exe -Algorithm SHA256
   ```
4. Run it. The app isn't code-signed, so Windows SmartScreen may warn you. If you downloaded it from this repository's Releases page, choose **More info**, then **Run anyway**.

To update, exit the app from its tray icon and replace the `.exe`. Your settings stay.

## First-time setup

1. In Discord, open **Settings**, then **Activity Privacy**, and turn on sharing your detected activity.
2. In the app, click **Sign In with Xbox** and sign in with your Microsoft account. If the sign-in window doesn't work, click **Open in Browser**, sign in, then paste the address of the final blank page back into the app and click **Use URL**.
3. Click **Start**. With *Start watching automatically on app launch* on (the default), you only do this once.
4. Start a game. It should appear on your Discord profile shortly.

## How it works

```mermaid
flowchart LR
    A[Xbox Live presence] --> C[Pick the active game]
    B[Games running on this PC] --> C
    C --> D[Find artwork, stats and game name]
    D --> E[Discord desktop app on your PC]
```

1. **Sign in.** Microsoft's sign-in page returns a one-time code. The app exchanges it for Xbox Live tokens, which it encrypts and renews automatically. The app never sees your password.
2. **Check presence.** Every few seconds it asks Xbox Live what you're doing. Dashboard and placeholder entries such as *Home* and *Online* are ignored.
3. **Check the PC.** If Xbox Live shows no game, it looks for a running Xbox / Game Pass game, if that option is on.
4. **Add details.** It looks up cover art, store links and stats for the game.
5. **Update Discord.** It sends the status to the Discord app over a local connection. It never asks for your Discord password or token.

## Using the app

| Setting | What it does |
|---|---|
| Game Filter | Show every game, or only one you choose |
| Refresh Rate | How often to check Xbox Live: 5, 10, 15 or 30 seconds |
| Device | Follow any device, or only one |
| Smart idle polling | Check less often when you're on the dashboard (15s) or offline (30s) |
| Ignore media & utility apps | Keep YouTube, Netflix, Spotify, Edge and similar off Discord |
| Stats Placement | Third line, cover art tooltip, both or off |
| Discord Buttons | Up to two links. Discord hides your own buttons from you; others can see them |
| Game Artwork Source | Automatic, or force one source |
| SteamGridDB API Key | Optional extra artwork source |
| Detect local PC games | Find Game Pass games running on this computer |
| Minimize & close to System Tray | Closing the window keeps the app running; exit from the tray icon |
| Launch when Windows starts | Adds the app to your Windows startup programs |
| Manual Test / Preview | Send a cached game to Discord to check the connection |
| Clear RPC | Remove your status and keep the current game hidden until you start another, stop it, or click **Refresh** or **Start** |

## Privacy and security

**Where the app connects**

| Service | Why |
|---|---|
| Microsoft and Xbox Live (`login.live.com`, `*.xboxlive.com`, Microsoft Store catalog, image servers) | Sign-in, presence, stats and artwork |
| Discord (`discord.com`, `cdn.discordapp.com`) and the local Discord app | Game list, images and your status |
| `raw.githubusercontent.com` | Community game and ignore lists, fixed to one reviewed version |
| Image hosts named in the community game list | Artwork, when a game's images come from that list |
| `img.icons8.com` | Console badge icons |
| `steamgriddb.com` | Artwork, only if you add your own API key |

The app has no analytics or telemetry of its own.

**What it stores**

| File | Where | Contents |
|---|---|---|
| `xbox_rpc_settings.json` | Next to the app, or `%LocalAppData%\XboxRichPresenceLocal` | Preferences, gamertag and ID; tokens and API key are encrypted with Windows DPAPI for your Windows account |
| `xbox_rpc.log`, `xbox_rpc.log.1`, `last_error.log` | Next to the app, or the folder above if that isn't writable | Diagnostics, with tokens and keys redacted |
| `discord_app_cache.json`, `WebView2` folder | `%LocalAppData%\XboxRichPresenceLocal` | Cached game matches and the sign-in browser's data |

**Sign Out** removes the saved tokens and tries to clear the sign-in browser's data.

Don't share your settings file. Check a log before posting it, as it can contain your gamertag and the games you play. Both are excluded by `.gitignore`.

**Removing the app:** turn off *Launch automatically when Windows starts*, sign out, exit, then delete the folder and `%LocalAppData%\XboxRichPresenceLocal`.

## Troubleshooting

| Problem | Try this |
|---|---|
| Nothing shows on Discord | Use the desktop app, check Activity Privacy, then click **Refresh** to reconnect |
| Status is slow to change or clear | Xbox Live can take 30 to 120 seconds to report changes |
| Your buttons are missing | Expected on your own profile; ask a friend to check |
| Asked to sign in again | Saved tokens only work for the Windows account that created them |
| Anything else | Click **Open Log** in the Activity Log header |

## Building from source

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download) on Windows. Run these from the project folder:

```powershell
# Run the tests
dotnet test Tests/xbox-discord-presence.Tests/xbox-discord-presence.Tests.csproj -c Release

# Build the standalone app into publish_out\
dotnet publish xbox-discord-presence.csproj -c Release -r win-x64 -o publish_out

# Optional: offline self-test (ExitCode 0 = passed)
Start-Process .\publish_out\xbox-discord-presence.exe -ArgumentList '--self-test' -Wait -PassThru | Select-Object ExitCode

# Optional: redraw docs/preview.png at 2x resolution with sample data
$env:XRPC_SCREENSHOT=1
dotnet test Tests/xbox-discord-presence.Tests/xbox-discord-presence.Tests.csproj --filter ScreenshotGenerator
Remove-Item Env:XRPC_SCREENSHOT
```

**Publishing a release:** push a tag such as `v1.0.0`. The GitHub Actions workflow tests, builds and attaches the `.exe` and its checksum to a release.

**Project layout**

| Path | Contents |
|---|---|
| `MainWindow.xaml`, `XboxLoginWindow.xaml`, `Themes/` | User interface |
| `Services/` | Xbox Live, Discord, artwork, settings and monitoring logic |
| `Models/` | Shared data types |
| `Tests/` | Automated tests |

## Credits

- [discord-rpc-csharp](https://github.com/Lachee/discord-rpc-csharp) (DiscordRichPresence) by Lachee
- Microsoft.Data.Sqlite and Microsoft WebView2
- Community game and ignore lists from [MrCoolAndroid/Xbox-Rich-Presence-Discord](https://github.com/MrCoolAndroid/Xbox-Rich-Presence-Discord)

## Disclaimer

Xbox and Microsoft are trademarks of Microsoft. Discord is a trademark of Discord Inc. Game names and artwork belong to their owners. This project is independent of all of them.

Sign-in uses a public Microsoft Xbox client ID rather than one registered for this project, and several Xbox Live endpoints it uses aren't offered as a public API. Microsoft could change or block them at any time. Use it at your own risk.

## Development note

This project was built, refactored and audited with the help of AI coding tools, with automated tests and manual checks on Windows.

## License

Released under the [MIT License](LICENSE).
