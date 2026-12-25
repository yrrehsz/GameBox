# GameBox

GameBox is a lightweight, Windows 11-style game launcher that behaves like the Start menu — staying out of your way until you need it, with minimal resource usage (~10 MB RAM and 0% CPU in the background, ~100 MB when active). It can be navigated seamlessly with a mouse, keyboard, or controller.

<p align="center">
  <img src="./assets/demo/screen1.png" alt="GameBox Overview" width="700" />
</p>

| Mouse & Keyboard | Controller |
| :---: | :---: |
| ![Mouse Demo](./assets/demo/demo_mouse.gif) | ![Controller Demo](./assets/demo/demo_controller.gif) |

---

## ✨ Features

- **Multi-Storefront Library**: Automatically detects installed games from **Steam**, **Xbox / PC Game Pass**, **Epic Games**, **Battle.net**, and **Ubisoft Connect**, plus custom executables and optional secondary/modded launchers.
- **Active Game Process Tracking**: Detects when a game is running (launched from GameBox or externally), prevents accidental double launches, and lets you close the active game directly from the launcher or side shelves (including controller hold-to-stop).
- **Cloud Sync & Achievements**: Aggregates achievement and trophy progress across **Steam**, **PlayStation Network**, **Xbox Live**, and **RetroAchievements** (Hardcore), complete with a **Game Info** window showing per-platform progress and detailed achievement lists.
- **Floating Side Shelves & Custom Window Layout**: Pin games to up to 3 floating side shelves and arrange **GameBox**, **Achievements**, and each **Shelf** horizontally via a Windows 11 Display-style drag-and-drop editor.
- **Windows 11 Fluent Design**: Acrylic/Mica blur with **Windows 11 Accent Color** integration, Light / Dark / System themes, proportional display scaling, multi-monitor & auto-hide taskbar support, customizable footer controls, and English / Italian localization.
- **Advanced Controller Support**: Native **XInput + HID/DirectInput** support for **Xbox**, **DualSense / DualSense Edge**, **Nintendo Switch Pro Controller**, **DualShock 4**, and generic gamepads (USB & Bluetooth). Includes **Controller Customization** (custom names + 33 color icons), **Primary Controller Mode**, **Controller Cursor Mode**, customizable shortcuts, and live-switching vector button prompts.
- **Multi-User & Auto-Updates**: Shares downloaded artwork caches across Windows accounts in `C:\ProgramData\GameBox\` while keeping per-user settings in `%AppData%\GameBox\`, with a built-in GitHub updater (including an optional Beta channel).
- **Minimal Resource Usage**: Drops idle image caches when hidden (~10 MB RAM, 0% CPU in background) and uses native Win32 hooks for instant wakeup.

---

## 🎮 Controls & Navigation

| Keyboard | Controller | Action |
| --- | --- | --- |
| `Left Alt` + `G` *(customizable)* | `Start` + `Select` *(customizable)* | Open or hide GameBox |
| `Arrow Keys` | `D-Pad` / `Left Stick` | Navigate games, shelves, and footer |
| `Enter` | `A` / `✕` / `B` | Launch game (hold ~1s to stop active game) |
| `Shift` / `Ctrl` + `Enter` | `X` / `□` / `Y` | Launch secondary / modded executable (hold ~1s to stop) |
| `I` | `Y` / `△` / `X` | Open Game Info & Achievements |
| — | `LB` / `RB` (`L1`/`R1`, `L`/`R`) | Jump directly to / from the footer bar |
| — | `L3` + `R3` | Exit Controller Cursor Mode |
| `Ctrl` + `F` | — | Focus search bar |
| `Esc` | `B` / `○` / `A` | Hide GameBox |

---

## 📦 Installation & Setup

### Download from Releases (Recommended)

The easiest way to install GameBox is from the [Releases](https://github.com/yrrehsz/GameBox/releases) page:

1. Download **`GameBox-Setup-<version>.exe`** from the latest release and run the installer (installs to `C:\Program Files\GameBox` and prepares the shared `C:\ProgramData\GameBox` artwork folder for all users).
2. *(Optional)* Open **Settings → General** to enable **Launch at Windows startup**, check for updates (with optional Beta channel), or reveal the shared taskbar launcher (`C:\ProgramData\GameBox\GameBox.exe`) in Explorer to pin it to your taskbar.

> **Note:** Since GameBox is not code-signed, Windows SmartScreen may show a warning on first launch (*More info → Run anyway*).

### Build from Source

Requires Windows 10/11 and the [.NET 8 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/8.0):

```powershell
git clone https://github.com/yrrehsz/GameBox.git
cd GameBox
dotnet build
dotnet run
```

To build a single-file Release binary and compile the Inno Setup installer (requires [Inno Setup 6](https://jrsoftware.org/isdl.php)):

```powershell
powershell -ExecutionPolicy Bypass -File .\publish.ps1
```

### API Keys & Cloud Sync (Optional)

Local game detection works out of the box. To sync cloud libraries, achievements/trophies, and high-resolution artwork, open **Settings → Sync** and enter the keys for the services you want to use:

- **Steam** (*Steam Web API Key* & *SteamID*):
  - Generate your 32-character API key at [steamcommunity.com/dev/apikey](https://steamcommunity.com/dev/apikey) (any domain name works).
  - Find your 17-digit **SteamID64** under **Steam → Account Details** (or via [steamid.io](https://steamid.io/)). Make sure your Steam *Game details* privacy setting is set to **Public**.
- **PlayStation Network** (*PSN NPSSO Token*):
  - Sign in at [store.playstation.com](https://store.playstation.com), then open [ca.account.sony.com/api/v1/ssocookie](https://ca.account.sony.com/api/v1/ssocookie) in the same browser and copy the 64-character `npsso` value.
- **Xbox Live** (*OpenXBL API Key*):
  - Sign in with your Microsoft account at [xbl.io](https://xbl.io/) and copy your API key from your profile page.
- **RetroAchievements** (*Username* & *Web API Key*):
  - Sign in at [retroachievements.org/settings](https://retroachievements.org/settings) and copy your **Web API Key** (tracks Hardcore achievements).
- **SteamGridDB** (*SteamGridDB API Key*, recommended for custom/non-Steam covers, icons & hero banners):
  - Sign in at [steamgriddb.com/profile/preferences/api](https://www.steamgriddb.com/profile/preferences/api) and generate an API key.

Per-user settings, credentials, and library caches are stored locally in `%AppData%\GameBox\`, while downloaded artwork caches are shared across users in `C:\ProgramData\GameBox\`.

---

## 🗺️ Planned Features

- [x] **Active Game Process Tracking**: Detect running games (including chained launchers), prevent accidental double launches, and close active games directly from GameBox.
- [x] **Controller Customization & Native HID**: Native DualSense / Switch Pro input, custom controller names & color icons, Primary Controller Mode, and Controller Cursor Mode.
- [x] **Installer & Built-in Updates**: Inno Setup multi-user installer and GitHub Releases updater with Beta channel support.
- [ ] **Game News & Updates Feed**: Display official patch notes and updates for owned games (via Steam News API) alongside platform news feeds (Xbox Wire, PlayStation Blog, Epic Games freebies).
- [ ] **Light Theme Polish**: Light mode is already supported, but colors, contrast, and Acrylic readability still need refinement.
- [ ] **Native Taskbar Pinning**: Explore MSIX / Sparse Package identity to support Windows 11's native 1-click taskbar pinning prompt.
- [ ] **More Storefronts**: Add local detection for additional PC launchers (such as GOG Galaxy and EA App).

---

## 🙏 AI Usage Disclosure & Credits

AI was used to help write the code for this project, but everything has been personally reviewed and tested. Generative AI was never used for images or graphical assets.

**Credits for assets used in GameBox:**
- **Xbox Achievement Icons**: Xbox
- **PlayStation Trophy Icons**: PlayStation
- **Steam Award Icons**: Steam *(Note: Neither the current icons nor the official Steam ones look quite right, so I am looking for better ones that match the overall style. If anyone wants to help with the graphics, any contribution is welcome!)*
- **Controller Icons**: [Icons8](https://icons8.com/)
- **Settings Page Icons**: [Iconbuddy](https://iconbuddy.com/)
- **Game Covers & Artwork**: Steam and [SteamGridDB](https://www.steamgriddb.com/)

**Disclaimer:** GameBox is an independent, community-built project and is not affiliated with, endorsed by, or sponsored by Microsoft / Xbox, Valve / Steam, Sony / PlayStation, Nintendo, Epic Games, Blizzard / Battle.net, Ubisoft, RetroAchievements, or SteamGridDB. All trademarks, logos, and game artwork belong to their respective owners.