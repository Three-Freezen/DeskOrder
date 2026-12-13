[简体中文](README.md) | **English**

<div align="center">
  <img src="docs/images/icon-256.png" width="128" alt="DeskOrder" />

  <h1>DeskOrder</h1>

  <p><strong>Desktop organization and tile beautification, in one app</strong></p>

  <p>
    <a href="https://github.com/Three-Freezen/DeskOrder/releases/latest"><img src="https://img.shields.io/github/v/release/Three-Freezen/DeskOrder" alt="Release" /></a>
    <a href="https://github.com/Three-Freezen/DeskOrder/releases"><img src="https://img.shields.io/github/downloads/Three-Freezen/DeskOrder/total" alt="Downloads" /></a>
    <a href="LICENSE"><img src="https://img.shields.io/github/license/Three-Freezen/DeskOrder" alt="License: Apache-2.0" /></a>
    <img src="https://img.shields.io/badge/Windows-10%201809%2B%20x64-0078D4" alt="Platform" />
    <img src="https://img.shields.io/badge/.NET-10.0%20self--contained-512BD4" alt=".NET" />
    <a href="https://three-freezen.github.io/DeskOrder/"><img src="https://img.shields.io/badge/Website-three--freezen.github.io-1E88E5" alt="Website" /></a>
  </p>
</div>

![Real desktop: calendar, analog clock, vinyl player and sticky note](website/assets/hero.webp)

---

## About

A messy desktop needs organizing, and a plain desktop could look better. That usually means two tools. DeskOrder does both: zones keep your icons tidy, while tiles, liquid glass, widgets and the dock make the desktop look the way you want.

- Organization and beautification in one app
- Tune the look once, save it as a preset card, apply it to other zones, panels and widgets
- Icons are only references to the original file paths: files never move, and deleting an icon never touches the file

## Screenshots

<table>
  <tr>
    <td width="50%"><img src="website/assets/zones.webp" alt="Zone close-up: everyday tools in one zone" /></td>
    <td width="50%"><img src="website/assets/widgets.webp" alt="Calendar, analog clock, vinyl player and sticky note" /></td>
  </tr>
  <tr>
    <td colspan="2"><img src="website/assets/glass.webp" alt="Eight liquid glass material samples" /></td>
  </tr>
  <tr>
    <td width="50%"><img src="website/assets/panel.webp" alt="Quick panel" /></td>
    <td width="50%"><img src="website/assets/japanese.webp" alt="Japanese UI: the settings page translated" /></td>
  </tr>
  <tr>
    <td colspan="2"><img src="website/assets/market.webp" alt="Plugin marketplace: clock faces and the Japanese language pack" /></td>
  </tr>
</table>

## Features

### Zones and tiles

Transparent zones float on the desktop; drop files in to file them away. Grid or free layout, snap to grid, and multi-monitor support. Want it cleaner? Switch a zone to tile mode: the title bar goes away and only the icons stay; double-click to open.

An icon is only a reference to a file path: nothing is copied, moved or renamed, and removing the icon leaves the file where it is.

### Liquid glass

Eight material presets, one click each. Blur, tint and luminosity are all adjustable, and the recipe can be saved as a preset card. The backdrop has two renderers: DWM hands the blur to Windows so dynamic wallpapers keep moving behind the glass, while wallpaper sampling computes a real pixel-radius blur for the full material feel.

### Widgets

Analog clock, calendar, sticky note and vinyl player, pinned to the desktop layer without covering app windows. Notes can bind a global hotkey, calendar to-dos trigger tray notifications, and the clock can wear faces from an appearance pack.

### Player

A "now playing" for the desktop in two shapes: spectrum bars bouncing to the music, or a vinyl record with the album cover spinning on it. Track, artwork and accent colour are read automatically; players that don't expose a system media session are still detected.

### Dock and quick panel

The dock is a capsule on the desktop layer: your everyday apps in one row, with hover magnify, icon reflections, an optional Start button and the usual show / minimize / hide states. The quick panel opens with one hotkey and keeps zone cards, file search and new documents or folders in one place.

### Plugin marketplace

Language packs, appearance packs and desktop widgets install, update and uninstall right from the marketplace. Three official plugins are listed, including **Clock Faces · Classic Four** and **Japanese (full translation)**: the Japanese pack translates all 1143 host strings (100% coverage) and applies as soon as you switch to it.

Plugin specs and the community index live in [DeskOrder-Plugins](https://github.com/Three-Freezen/DeskOrder-Plugins).

> ⚠ Plugins are community-made and not reviewed by us. Installing one gives it the same permissions as your user account, so judge the risk yourself.

## Download & install

Requirements: Windows 10 1809 (build 17763) or later, 64-bit. The app ships with its own runtime, so there is no separate .NET installation.

- **Installer** DeskOrder-win-Setup.exe: setup wizard, with in-app upgrades afterwards
- **Portable** DeskOrder-win-Portable.zip: unzip and run

Command-line download (PowerShell, always fetches the latest release):

```powershell
# Installer
irm https://github.com/Three-Freezen/DeskOrder/releases/latest/download/DeskOrder-win-Setup.exe -OutFile DeskOrder-win-Setup.exe

# Or portable
irm https://github.com/Three-Freezen/DeskOrder/releases/latest/download/DeskOrder-win-Portable.zip -OutFile DeskOrder-win-Portable.zip
```

You can also grab them from the [Releases page](https://github.com/Three-Freezen/DeskOrder/releases). To update, open Settings → Check for updates: the app downloads, installs and restarts, and your configuration is kept.

User data lives in `%APPDATA%\DesktopZones` by default; in portable mode it stays in the `Data\` folder next to the app, which upgrades and uninstalls never delete.

## Technical notes

- A native Windows desktop app: C# / WPF / .NET 10, self-contained, so it runs with or without a system .NET.
- Zones and widgets stay on the desktop layer: above the wallpaper and below normal app windows.
- The glass backdrop supports two renderers, DWM and wallpaper sampling, switchable in Settings.
- Configuration is JSON stored in `%APPDATA%\DesktopZones`; it stays local and is never uploaded.
- Apache-2.0 open source. Website: [three-freezen.github.io/DeskOrder](https://three-freezen.github.io/DeskOrder/).
- Build from source: `dotnet build`, `dotnet run`, `dotnet publish DesktopZones.csproj -c Release -r win-x64 --self-contained` for a single-folder publish; `tools/pack.ps1` builds the installer. The dev quickstart (build, run, test switches, release) is in [docs/dev/build-and-test.md](docs/dev/build-and-test.md).

## Future plans

- More player themes, and per-app capture for music apps only
- More performance work

Release notes: [Releases](https://github.com/Three-Freezen/DeskOrder/releases).

## License

[Apache License 2.0](LICENSE) · Three-Freeze

Apache-2.0 applies from v1.0.19; earlier releases were MIT.

---

> **Image credits**: all icons, wallpapers, fonts and other assets shown in this project's screenshots remain the property of their respective owners. If any of them infringes your rights, please open an issue on the [Issues](https://github.com/Three-Freezen/DeskOrder/issues) page.
