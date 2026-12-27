# Changelog

What changed in each version of SyncDeck. The newest version is always on the
[releases page](https://github.com/athathin/SyncDeck/releases/latest), and SyncDeck installs it by itself (Settings › System).

## 0.4.9 (27 Dec 2026)

New:
- Folders and "Show in folder" open in the program you use for folders, if that isn't File Explorer.
- Other programs on this PC, such as BarDeck, can show the phone's last calls (with SyncDeck for Android 0.3.10). They are not kept: the phone sends them when it connects.
- Other programs on this PC can press the buttons of the phone's notifications, such as "Mark as read": `SyncDeck.exe --press <tag> <button>`.
- When a button would open an app and the phone doesn't allow that, SyncDeck says what to turn on (with SyncDeck for Android 0.3.10).
- Other programs on this PC can reply to the phone's messages: `SyncDeck.exe --reply <tag> <text>`. The notification itself says whether it takes
  a reply, and whether it is a missed call and from which number (with SyncDeck for Android 0.3.10).
- `status.json` also tells about a call in progress and since when (with SyncDeck for Android 0.3.10), and `--decline` hangs it up.
- Other programs on this PC can show the phone: `status.json` in SyncDeck's data folder says which phone is connected, its battery (with
  SyncDeck for Android 0.3.10) and who is calling. It is there only while SyncDeck runs.
- `SyncDeck.exe --dial <number>`, `--answer` and `--decline` call from the phone and answer the call coming in.

Fixed:
- A settings or data file that another program holds open for a moment no longer makes SyncDeck start empty, and a damaged one is kept as a copy.
- The phone could hear of a change up to 25 seconds late.

## 0.4.3 (24 Dec 2026)

Security:
- Updates are only installed when they carry the developer's signature. A file that somebody else puts on SyncDeck's GitHub page is never
  installed; Settings › System then says so.

## 0.4.2 (23 Dec 2026)

Changed:
- Pairing a phone and the list of paired phones are now in Settings › Phone; the separate Phones page is gone (Ctrl+6 opens Settings).

Fixed:
- Photos no longer says "Pair your phone first" when a phone is paired: it did after leaving the page and coming back, and after
  pairing a phone again, until SyncDeck was restarted.
- Coming back to Photos within a few seconds connects to the phone at once.

## 0.4.1 (23 Dec 2026)

New:
- Settings › System › Shortcuts: switches that put SyncDeck on the desktop and in the Start menu, or take it away again.

## 0.4.0 (22 Dec 2026)

New:
- Photos: the phone's photos and videos on this PC, newest first. A click opens one in Windows' own app; the right-click menu has
  Open, Open with, Copy, Save as, Share and Delete, and photos can be dragged into other programs. Several can be selected (the tick on
  each, Ctrl or Shift and click, Ctrl+A) to save, copy, share or delete them together. Needs the phone app's 0.3.0, with "Stay connected" on.
- The phone app's Photos page shows this PC's pictures (Settings › Phone › Photos: turn it off, or pick another folder).

Changed:
- Ctrl+3 opens Photos; Sent & received, Restore bin, Phones and Settings moved one number up.

## 0.3.3 (22 Dec 2026)

Fixed:
- A synced folder that was moved or renamed on the PC, or that can't be read, is no longer taken for an emptied one, which
  removed its files on the phone too. Nothing is removed any more, and the phone says what's wrong. (Get the phone app's
  0.2.1 too: it has its half of this.)
- An update whose download stalls no longer keeps SyncDeck from opening: after 30 seconds without any data it gives up, SyncDeck starts
  as it is, and the update is tried again later.

## 0.3.2 (19 Dec 2026)

Fixed:
- The Settings window is now a normal window: it has its own taskbar button, other windows can go in front of it,
  and minimizing it sends it to the taskbar instead of a small bar at the bottom of the screen. It still opens
  over SyncDeck's window and closes with it.

## 0.3.1 (19 Dec 2026)

Changed:
- The theme changes at once: picking Dark, Light or Follow Windows in Settings › Appearance repaints every open window, the
  title bars and the tray menu straight away, with no restart. Follow Windows also follows Windows while SyncDeck runs.

## 0.3.0 (13 Dec 2026)

New:
- A light theme. Settings › Appearance picks Dark, Light or Follow Windows; the new look comes with the next start
  (Restart now does it at once). The title bar and the tray menu follow it too.
- Settings are a window of their own, laid out like GameDeck's: sections on the left (General, Phone and Files),
  then Appearance, System and Support, the same in every Deck app.
- Uninstall in Settings › System. With AppDeck installed it does it (and keeps its list right); without it, SyncDeck removes
  itself: its shortcuts and start-up entry go, and its folder (and, if you tick it, its data) go to the Recycle Bin.
- Settings › Support: Donate with PayPal, the GitHub page, and Report a problem.

## 0.2.1 (13 Dec 2026)

Bug fixes:
- Updates and release notes work even when GitHub's limit is reached. GitHub answers the Deck apps' questions only 60
  times an hour per PC, for all of them together; after that SyncDeck said "GitHub couldn't be reached" and the release notes
  couldn't be read. It now reads the newest version from GitHub's release page and the notes from the changelog, which
  have no such limit.
- No more build warnings from the tray menu code.

## 0.2.0 (13 Dec 2026)

New:
- **Sent notifications**: when the phone picks up files you sent from the PC, a note says so ("photo.jpg is on Pixel 8
  Pro", or "5 files are on …" for a batch). Click it to see the Sent page. Settings › Received files turns it off.

Bug fixes:
- The tray menu's highlight sits evenly inside the menu (it leaned to one side), lined up with the separators.

## 0.1.1 (13 Dec 2026)

Bug fixes:
- The release notes window shows its ✕ (close) button properly again: it was cut down to a "›".

## 0.1.0 (13 Dec 2026)

The first release on GitHub. Version numbers start again from 0.1.0 here.

New:
- **Updates**: SyncDeck installs new versions from GitHub by itself, when it starts and once a day while it waits in
  the tray (Settings › Updates, on by default). Check now, any time, from the same card.
- **Release notes** after each update: what changed, as updates and bug fixes, with a link to report a bug, request a
  feature, or share a thought. Settings › Updates shows them again, or turns them off.
