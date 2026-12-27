<p align="center"><img src="docs/icon.png" width="96" alt=""></p>
<h1 align="center">SyncDeck</h1>
<p align="center"><b>Your PC and phone, in step.</b></p>
<p align="center">
  <a href="https://github.com/athathin/SyncDeck/releases/latest"><img alt="Latest release" src="https://img.shields.io/github/v/release/athathin/SyncDeck?label=release&color=7C5CFF"></a>
  <img alt="Windows 10 and 11" src="https://img.shields.io/badge/Windows-10%20%7C%2011-2B2F3A">
  <a href="LICENSE"><img alt="License" src="https://img.shields.io/github/license/athathin/SyncDeck?color=2B2F3A"></a>
</p>
<p align="center">
  <a href="https://github.com/athathin/SyncDeck/releases/latest/download/SyncDeck-win-x64.exe"><b>Download SyncDeck</b></a> ·
  <a href="https://github.com/athathin/SyncDeck/releases">All releases</a> ·
  <a href="#build-from-source">Build from source</a> ·
  <a href="https://github.com/athathin/AppDeck#the-deck-apps">The Deck apps</a>
</p>

![SyncDeck](docs/screenshots/folders.png)

SyncDeck keeps folders the same on your PC and your Android phone over your home Wi-Fi, backs up the phone's camera, shows each one's photos on the other, shares the clipboard, and shows the phone's notifications and calls on the PC. No cloud: the phone talks only to your PC, encrypted.

## Show, Don't Tell

| Feature | Preview |
| :-- | :-- |
| **Folders**<br>Pick a folder on the PC and the phone keeps a copy of it, both ways or one way. | <a href="docs/screenshots/folders.png"><img src="docs/screenshots/folders.png" width="460" alt="Folders"></a> |
| **Calls**<br>Calls from the PC through the phone, and calls ringing on the PC. | <a href="docs/screenshots/calls.png"><img src="docs/screenshots/calls.png" width="460" alt="Calls"></a> |
| **Pairing**<br>Pair a phone with a code in Settings › Phone; only paired phones can talk to SyncDeck. | <a href="docs/screenshots/phones.png"><img src="docs/screenshots/phones.png" width="460" alt="Pairing a phone"></a> |
| **Settings**<br>Syncing, the clipboard, phone notifications and calls, and the Updates card. | <a href="docs/screenshots/settings.png"><img src="docs/screenshots/settings.png" width="460" alt="Settings"></a> |

## Everything it does

- **Folder sync** both ways or one way, with a **restore bin** of everything replaced or removed (30 days).
- **Camera backup** from the phone.
- **Photos** both ways: the phone's photos and videos on the PC, and the PC's Pictures folder on the phone. Open, copy, save, share or
  delete them, one or several at a time.
- **Quick send** of files both ways (Explorer's "Send to phone"), and a shared **clipboard** (text).
- **Phone notifications** on the PC, with reply and dismiss.
- **Calls**: answer, decline or decline with a message; start calls from the PC.
- Home network only, encrypted, paired phones only.

## Downloads

- [**SyncDeck-win-x64.exe**](https://github.com/athathin/SyncDeck/releases/latest/download/SyncDeck-win-x64.exe): the latest version for 64-bit Windows 10 and 11.
  One file, nothing to install first (.NET is built in). Put it in a folder of its own and start it.
- [All releases and their notes](https://github.com/athathin/SyncDeck/releases).
- Windows may say it "protected your PC" the first time, because the file isn't signed: choose **More info › Run anyway**.

## Updates

SyncDeck keeps itself up to date from this page's releases (**Settings › System**, on by default): when it starts, and once a day while it waits in the tray, it installs the latest release. A new version that fails to start is swapped back for the one before. After an update the **release notes** show what changed, once (*Don't show again* turns that off; Settings shows them any time). [Report a bug, request a feature, or share a thought](https://github.com/athathin/SyncDeck/issues/new/choose).

## Build from source

With the [.NET 10 SDK](https://dotnet.microsoft.com/download):

```powershell
git clone https://github.com/athathin/SyncDeck
cd SyncDeck
dotnet publish SyncDeck/SyncDeck.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o out
```

Releases are built and signed on the developer's PC. The app only installs an update with that signature (`<file>.sig`, checked in `Signing.cs`), whoever put it on GitHub.

## The Deck apps

SyncDeck is one of the Deck apps: small Windows (and Android) apps that work offline, in the same look. [AppDeck](https://github.com/athathin/AppDeck) installs and updates all of them.

| | App | What it's for |
| :-: | :-- | :-- |
| <img src="https://raw.githubusercontent.com/athathin/AppDeck/main/docs/icon.png" width="32" alt=""> | [AppDeck](https://github.com/athathin/AppDeck) | One place for all the Deck apps: open, install, update and remove them, PC and phone. |
| <img src="https://raw.githubusercontent.com/athathin/BarDeck/main/docs/icon.png" width="32" alt=""> | [BarDeck](https://github.com/athathin/BarDeck) | A floating bar in place of the Windows 11 taskbar, with its own Start, search, Alt+Tab and quick settings. |
| <img src="https://raw.githubusercontent.com/athathin/ChatDeck/main/docs/icon.png" width="32" alt=""> | [ChatDeck](https://github.com/athathin/ChatDeck) | Offline AI chat on your own PC (Ollama), with a Code mode and a memory. |
| <img src="https://raw.githubusercontent.com/athathin/CleanDeck/main/docs/icon.png" width="32" alt=""> | [CleanDeck](https://github.com/athathin/CleanDeck) | Uninstaller that also removes the leftovers, with a backup of everything it removes. |
| <img src="https://raw.githubusercontent.com/athathin/DiskDeck/main/docs/icon.png" width="32" alt=""> | [DiskDeck](https://github.com/athathin/DiskDeck) | Shows what fills your drives as a map of blocks, with clean-up and duplicates. |
| <img src="https://raw.githubusercontent.com/athathin/FileDeck/main/docs/icon.png" width="32" alt=""> | [FileDeck](https://github.com/athathin/FileDeck) | File manager with tabs, two folders side by side, instant search, previews and fast copying. |
| <img src="https://raw.githubusercontent.com/athathin/GameDeck/main/GameDeck/Assets/icon.png" width="32" alt=""> | [GameDeck](https://github.com/athathin/GameDeck) · [for Android](https://github.com/athathin/GameDeck-Android) | Every PC game launcher in one library, with a controller-driven Big Picture mode. |
| <img src="https://raw.githubusercontent.com/athathin/MusicDeck/main/docs/icon.png" width="32" alt=""> | [MusicDeck](https://github.com/athathin/MusicDeck) · [for Android](https://github.com/athathin/MusicDeck-Android) | Music player for your own files, plus streaming from YouTube, SoundCloud and Bandcamp. |
| <img src="https://raw.githubusercontent.com/athathin/NetDeck/main/docs/icon.png" width="32" alt=""> | [NetDeck](https://github.com/athathin/NetDeck) | The devices on your network, watched from the tray, with alerts, health and tools. |
| <img src="https://raw.githubusercontent.com/athathin/PackDeck/main/docs/icon.png" width="32" alt=""> | [PackDeck](https://github.com/athathin/PackDeck) | Archive tool on 7-Zip: open, extract and create .zip, .7z, .rar and more from the right-click menu. |
| <img src="https://raw.githubusercontent.com/athathin/PlanDeck/main/docs/icon.png" width="32" alt=""> | [PlanDeck](https://github.com/athathin/PlanDeck) · [for Android](https://github.com/athathin/PlanDeck-Android) | Notes, tasks, calendar and reminders, with desktop sticky notes and a phone app. |
| <img src="https://raw.githubusercontent.com/athathin/SenseDeck/main/docs/icon.png" width="32" alt=""> | [SenseDeck](https://github.com/athathin/SenseDeck) | Hardware monitor: temperatures, loads, fans, battery and drive health, with history and alerts. |
| <img src="https://raw.githubusercontent.com/athathin/SpecDeck/main/docs/icon.png" width="32" alt=""> | [SpecDeck](https://github.com/athathin/SpecDeck) | Everything that's in your PC, part by part, with upgrade advice and reports that are safe to share. |
| <img src="https://raw.githubusercontent.com/athathin/SyncDeck/main/docs/icon.png" width="32" alt=""> | **SyncDeck** · [for Android](https://github.com/athathin/SyncDeck-Android) | Keeps folders in step between your PC and phone over Wi-Fi, plus phone notifications and calls on the PC. |
| <img src="https://raw.githubusercontent.com/athathin/TapDeck/main/docs/icon.png" width="32" alt=""> | [TapDeck](https://github.com/athathin/TapDeck) · [for Android](https://github.com/athathin/TapDeck-Android) | Turns your phone into a button panel for your PC: programs, games, keys and more, one tap each. |
| <img src="https://raw.githubusercontent.com/athathin/TidyDeck/main/docs/icon.png" width="32" alt=""> | [TidyDeck](https://github.com/athathin/TidyDeck) | Boxes on your desktop that keep its files and shortcuts in order. |

## License

[MIT](LICENSE). Copyright (c) 2026 athathin.
