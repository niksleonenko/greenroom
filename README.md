<div align="center">
  <img src="Public/ProviderIcon.png" alt="Greenroom icon" width="64" height="64" />
  <h1>Greenroom</h1>
  <p><strong>Spotify Now Playing widget &amp; WinUI 3 companion app for Windows 11</strong></p>
  <p>
    <a href="https://apps.microsoft.com/detail/9N7M9DDV7WZ1?hl=en-us&gl=LV&ocid=pdpshare">Microsoft Store</a> •
    <a href="https://leonen.co/greenroom/">Website</a> •
    <a href="#features">Features</a> •
    <a href="#screenshots">Screenshots</a> •
    <a href="#privacy--security">Privacy &amp; Security</a> •
    <a href="#install--build">Install &amp; Build</a>
  </p>
  <p>
    <a href="https://apps.microsoft.com/detail/9N7M9DDV7WZ1?hl=en-us&gl=LV&ocid=pdpshare">
      <img src="https://get.microsoft.com/images/en-us%20dark.svg" alt="Get it from Microsoft" width="200" />
    </a>
  </p>
</div>

---

**Greenroom** brings your live Spotify playback directly to the **Windows 11 Widgets Board** (`Win + W`), paired with a native **WinUI 3** companion app with Mica backdrop and real-time widget previews.

## Features

- **Three Windows 11 Widget Sizes**
  - **Small**: Compact player with album art, track/artist/album info, Play/Pause button, and progress bar.
  - **Medium**: Artwork, track details, progress bar, and full playback controls.
  - **Large**: Full playback card plus **1–3 Up Next** queue tracks.
- **Full Playback Controls**: Play/Pause, Previous, Next, Shuffle, Repeat, and Save/Unsave to Liked Songs directly from the widget.
- **13 Accent Colors**: Choose **Default** Spotify Green (`#1DB954`), **Dynamic** (automatically adapts to your Windows 11 system accent color), or 11 WinUI 3 color presets.
- **Custom Artwork & Layout**:
  - Album Art Styles: **Default (Square)**, **Rounded Rectangle**, or **Circle**.
  - Album Art Position: **Left** or **Right** on Small widgets; **Center**, **Left**, or **Right** on Medium and Large widgets.
  - Toggle **Album Name**, **Progress Bar & Timestamps**, **Shuffle, Repeat & Save Buttons**, and **Up Next Tracks** (`Hide`, `1`, `2`, or `3`).
- **Live In-App Previews**: Test every size, color, and layout setting in real time inside the app before pinning.
- **Single-Instance Companion App**: Launching Greenroom from the widget or Start menu focuses the existing window and automatically dismisses the Windows 11 Widgets Board.

## Screenshots

| Dark Mode Overview | Light Mode Overview |
| :---: | :---: |
| ![Dark Mode Overview](MarketingScreenshots/01_Overview.png) | ![Light Mode Overview](MarketingScreenshots/09_Light_Overview.png) |

| Accent Color Picker | Album Art Styles |
| :---: | :---: |
| ![Accent Color Picker](MarketingScreenshots/02_Submenu_AccentColor.png) | ![Album Art Styles](MarketingScreenshots/05_Submenu_ArtStyle.png) |

## Privacy & Security

Greenroom runs **100% locally** on your PC and includes an interactive **Privacy & Security** inspector inside the app:

- **OAuth 2.0 with PKCE**: Sign-in happens directly with Spotify (`accounts.spotify.com`) using Authorization Code + PKCE (`S256`). Greenroom never sees or stores your Spotify password.
- **Local-Only Storage**: OAuth tokens, widget preferences, and playback cache stay inside your Windows app data folder (`%LocalAppData%\Greenroom`). Clicking **Disconnect** erases every file in the data folder, and uninstalling the MSIX app removes the isolated package data automatically.
- **Direct Spotify API Requests**: All requests go directly to `api.spotify.com` over HTTPS — no intermediary servers, no ads, no tracking, and no telemetry.
- **Minimal Scopes**: Only requests `user-read-currently-playing`, `user-read-playback-state`, `user-modify-playback-state`, `user-library-read`, `user-library-modify`, and `user-read-recently-played`.

## Project Structure

- **[Greenroom.csproj](Greenroom.csproj)** — Single-project MSIX WinUI 3 app (`net8.0-windows10.0.19041.0`, `x64` / `ARM64`).
- **[Package.appxmanifest](Package.appxmanifest)** — Registers the out-of-process COM server (`windows.comServer`) and the `com.microsoft.windows.widgets` provider extension.
- **[Program.cs](Program.cs)** & **[App.xaml.cs](App.xaml.cs)** — Handles single-instance UI activation (`AppInstance.FindOrRegisterForKey`) and background `-RegisterProcessAsComServer` widget hosting.
- **[MainWindow.xaml](MainWindow.xaml)** & **[MainWindow.xaml.cs](MainWindow.xaml.cs)** — WinUI 3 settings UI, live widget preview carousel, Privacy & Security code inspector, and About section.
- **[WidgetProvider.cs](WidgetProvider.cs)** & **[FactoryHelper.cs](FactoryHelper.cs)** — Implements `IWidgetProvider` / `IWidgetProvider2` for the Windows 11 Widgets Board.
- **[SpotifyAuthService.cs](SpotifyAuthService.cs)** & **[SpotifyService.cs](SpotifyService.cs)** — OAuth 2.0 PKCE authentication, Spotify Web API client, queue/library support, and rate-limit handling.
- **[ImageHelper.cs](ImageHelper.cs)** — Renders themed progress bars, rounded artwork, and accent-tinted icons.
- **[Templates/](Templates/)** — Adaptive Card v1.5 JSON templates (`NowPlayingWidgetTemplate.json` and `NowPlayingCustomizeTemplate.json`).

## Install & Build

### Microsoft Store (Recommended)

<a href="https://apps.microsoft.com/detail/9N7M9DDV7WZ1?hl=en-us&gl=LV&ocid=pdpshare">
  <img src="https://get.microsoft.com/images/en-us%20dark.svg" alt="Get it from Microsoft" width="200" />
</a>

### Build from Source

#### Prerequisites

1. **Windows 11** (22H2 or newer) with **Developer Mode** enabled (*Settings → System → For developers → Developer Mode*).
2. **.NET 8 SDK** and **Windows App SDK / WinUI 3** tooling (Visual Studio 2022+ with the *Windows application development* workload).

### Command Line (`.NET` + MSIX Register)

```powershell
dotnet build Greenroom.csproj -c Debug -p:Platform=x64 -p:RuntimeIdentifier=win-x64 -p:DeployOnBuild=false
Add-AppxPackage -ForceUpdateFromAnyVersion -Register "bin\x64\Debug\net8.0-windows10.0.19041.0\win-x64\AppxManifest.xml"
```

Then launch **Greenroom** from the Start menu to connect your Spotify account, and press `Win + W` → **+** to pin the **Greenroom** widget.

---

<p align="center">
  Crafted by <a href="https://leonen.co">Niks Ļeoņenko</a><br />
  <sub>Spotify is a trademark of Spotify AB. Greenroom is an independent companion app.</sub>
</p>
