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
- **Cloud Sync & Achievements**: Aggregates achievement and trophy progress across **Steam**, **PlayStation Network**, and **Xbox Live**, complete with a **Game Info** window showing per-platform progress and detailed achievement lists.
- **Floating Side Shelves**: Pin games to up to 3 floating side shelves for instant 1-click launch (primary or secondary executable).
- **Windows 11 Fluent Design**: Acrylic/Mica blur, Light / Dark / System themes, proportional display scaling, multi-monitor support (all 4 taskbar edges), and English / Italian localization.
- **Controller Support**: Detects Xbox Series, Xbox 360, DualSense, Nintendo Switch Pro, and Steam controllers (up to 4 displayed in the footer) with contextual `A / X / Y` prompts.
- **Minimal Resource Usage**: Drops idle image caches when hidden (~10 MB RAM, 0% CPU in background) and uses native Win32 hooks for instant wakeup.

---

## 🎮 Controls & Navigation

| Keyboard | Controller | Action |
| --- | --- | --- |
| `Left Alt` + `G` | `Start` + `Select` (Back) | Open or hide GameBox |
| `Arrow Keys` | `D-Pad` / `Left Stick` | Navigate games and shelves |
| `Enter` | `A` | Launch game |
| — | `X` | Launch secondary / modded executable |
| `I` | `Y` | Open Game Info & Achievements |
| `Ctrl` + `F` | — | Focus search bar |
| `Esc` | `B` | Hide GameBox |

---

## 📦 Installation & Setup

### Download from Releases (Recommended)

The easiest way to run GameBox is to download the latest pre-built package from the [Releases](https://github.com/yrrehsz/GameBox/releases) page:

1. Download the `.zip` archive from the latest release.
2. Extract it to a permanent folder of your choice and run `GameBox.exe`.
3. *(Optional)* Open **Settings → General** to enable **Launch at Windows startup** or reveal the taskbar launcher executable in Explorer to pin it to your taskbar.

> **Note:** Since GameBox is not code-signed, Windows SmartScreen may show a warning on first launch (*More info → Run anyway*).

### Build from Source

Requires Windows 10/11 and the [.NET 8 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/8.0):

```powershell
git clone https://github.com/yrrehsz/GameBox.git
cd GameBox
dotnet build
dotnet run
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
- **SteamGridDB** (*SteamGridDB API Key*, recommended for custom/non-Steam covers, icons & hero banners):
  - Sign in at [steamgriddb.com/profile/preferences/api](https://www.steamgriddb.com/profile/preferences/api) and generate an API key.

All credentials and library caches are stored locally in `%AppData%\GameBox\`.

---

## 🗺️ Planned Features

- [ ] **Active Game Process Tracking**: Detect when a launched game is running (even through chained launchers like Steam → Ubisoft Connect), prevent accidental launches of other games, and allow closing the active game directly from GameBox.
- [ ] **Game News & Updates Feed**: Display official patch notes and updates for owned games (via Steam News API) alongside platform news feeds (Xbox Wire, PlayStation Blog, Epic Games freebies).
- [ ] **Light Theme Polish**: Light mode is already supported, but colors, contrast, and Acrylic readability still need refinement.
- [ ] **Native Taskbar Pinning**: Explore MSIX / Sparse Package identity to support Windows 11's native 1-click taskbar pinning prompt.
- [ ] **Controller Customization & Actions**: Re-enable the Controller settings tab for custom controller icons, vibration testing, and power-off controls.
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

**Disclaimer:** GameBox is an independent, community-built project and is not affiliated with, endorsed by, or sponsored by Microsoft / Xbox, Valve / Steam, Sony / PlayStation, Nintendo, Epic Games, Blizzard / Battle.net, Ubisoft, or SteamGridDB. All trademarks, logos, and game artwork belong to their respective owners.