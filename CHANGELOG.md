# Changelog

All notable changes to this project are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## [Unreleased]

### Security

- **The pending file handed to the Administrator instance could be swapped.** It lives in
  `%LOCALAPPDATA%\ZidWindowsApps`, which any program running as the same user can write, so a
  program without Administrator rights could replace it while the UAC prompt was open and make the
  Administrator instance offer (already ticked) another app's folders, registry keys and services.
  The SHA-256 of the file is now passed on the elevated instance's command line, which other
  programs cannot change; a file that does not match, or a launch without the hash, is refused and
  deleted.

## [1.6.1-beta] — 2026-12-09

### Added

- **Force uninstall.** Apps whose uninstaller is missing or broken are listed and can be
  force-uninstalled: ZidWindowsApps stops the app's services and processes, then scans its install
  folder, leftover registry items and the broken uninstall entry for review. Portable apps that are
  not registered can be force-uninstalled from a folder ("Paksa uninstall dari folder…").
- New review screen after uninstalling: a step indicator (Uninstall → Scan → Review & clean),
  scan depth cards (**Cepat / Standar / Mendalam**, previously Aman / Sedang / Lanjutan) and one review
  screen with leftovers grouped by category (files & folders, registry, auto-start & tasks,
  services), group checkboxes, size, date and reason.

### Fixed

- **Advanced scan could offer Windows folders as leftovers.** `Common Files\System` (ADO/OLE DB
  components used by Windows) was offered for Lenovo Vantage because one of its executables had
  "System" in its name. Windows refused the deletion, but the folder should never have been
  listed. Folders owned by Windows are now always protected, including everything inside them:
  `Common Files\System`, `Microsoft Shared`, `Services`, Windows Defender/Mail/Media Player/NT,
  `WindowsApps`, `ProgramData\Microsoft`, `Package Cache`, `AppData\…\Microsoft` and Temp. App
  shortcuts in the Start Menu can still be cleaned. Generic words (system, core, framework,
  services, drivers, …) no longer count as a name match.
- Recycle Bin errors are explained, for example "access denied" instead of "code 0x78".

### Changed

- **Restore backups.** Settings has a new "Cadangan registry & task" card that lists every backup
  made before a registry key, service or scheduled task was removed, and a **Restore selected**
  button. `.reg` files are imported again and tasks are recreated. HKLM keys and services need
  Administrator rights.
- Backups are kept for **30 days** and older ones are deleted automatically when the app starts.

## [1.6.0-beta] — 2026-12-09

### Added

- **Uninstall wizard.**
  - Step 1 runs the analysis and the app's own uninstaller, with a status for each stage
    (fingerprint, force-kill services and processes, uninstaller, verification).
  - You then pick a scan mode: **Aman** (only clearly connected leftovers), **Sedang**
    (recommended) or **Lanjutan** (thorough).
  - Leftover registry items are shown as a tree (Computer → HKCU/HKLM → … → keys and values,
    services, scheduled tasks). Checking a parent checks everything below it, and items that
    will be deleted are shown in bold.
  - Leftover files and folders are shown in a list (path, size, date, confidence, reason) or as
    a tree, with the total size of the selection.
- **Chained removal.** Deleting a leftover folder or registry key also removes parent folders and
  keys that become empty (for example `Program Files\Vendor`, `AppData\Local\Vendor`,
  `Start Menu\Programs\Vendor`, `HKCU\Software\Vendor`). It never goes above the scanned
  locations and never touches folders of other installed apps. Parent keys are backed up first.
- New leftover sources:
  - Moderate mode: executable traces in the registry (MuiCache, Compatibility Assistant,
    AppCompat Layers, Explorer FeatureUsage).
  - Advanced mode: file associations/ProgIDs that start the app, and Windows Installer folders.
- Leftovers that need Administrator rights (Program Files, ProgramData, HKLM, services) can be
  resumed: ZidWindowsApps relaunches as Administrator, scans again with the same mode and
  restores your selection. You can also delete only the items that do not need Administrator
  rights.

### Changed

- The Uninstaller page opens the wizard instead of the old flat leftover list.

### Security

- The Administrator instance never trusts a list of items from disk. The pending file only holds
  the app identity, fingerprint, mode and selection, expires after 15 minutes and is deleted after
  it is read. Leftovers are always scanned again and deletion still needs your confirmation.
- Store package data is never offered while a package of the same family is installed.
- ProgID removal is limited to app ProgIDs. Extensions, CLSID/TypeLib/AppID, shell classes,
  protocols and `Microsoft.*`/`Windows.*`/AppX entries are refused.

## [1.5.0-beta] — 2026-12-07

### Added

- **Accurate leftover scan** (scoring adapted from Bulk Crap Uninstaller):
  - A fingerprint of the app (install folders and executables) is taken right before
    the uninstaller runs, so leftovers can still be linked to it afterwards.
  - Every candidate gets a confidence score — **Tinggi / Sedang / Rendah** — from a
    normalised name match (version, architecture and language removed), the
    `Publisher\Product` location, explicit references to the install folder, and
    penalties for generic names, publisher-only folders, and folders still used by
    other installed apps. High-confidence items are pre-selected.
  - New locations: Common Files, LocalLow, `AppData\Local\Programs`, Start Menu,
    Temp, Store package data (`Packages\<family name>`), `.lnk` shortcuts (including
    broken ones), registry `Software` keys two levels deep (+ `WOW6432Node` and
    `VirtualStore`), App Paths, `Classes\Applications`, Run values with their
    `StartupApproved` entries, RegisteredApplications, scheduled tasks, and services.
  - Leftovers are scanned automatically after a successful uninstall.
- Processes page: **Refresh** button.
- Installer: **Buat pintasan di Desktop** checkbox on the finish page.
- `tools/FluentReview <dir> services`: fixtures for force kill, leftover detection and
  command-line parsing.

### Changed

- **Hentikan Proses / Hentikan Process Tree** now force-kill immediately
  (TerminateProcess, with SeDebugPrivilege when running as Administrator and
  `taskkill /F` as a fallback) and reload the process list afterwards.
- Before uninstalling, the app's services are stopped and every process running from
  its install folder is force-killed (previously processes were only asked to close).
- The install folder is derived from `DisplayIcon` or the uninstaller when
  `InstallLocation` is empty.
- Registry, scheduled-task and service removals are backed up to `.reg` / `.xml`
  in `%LOCALAPPDATA%\ZidWindowsApps\RegistryBackups`.

### Fixed

- Leftover scan found almost nothing because folder names were compared with the
  full display name (for example `Mozilla Firefox (x64 en-US)`).
- Store apps were always treated as uninstalled, so data of an installed Store app
  could be offered as leftovers.

### Security

- Uninstall entries from HKCU (writable without admin rights) are no longer started
  elevated.
- Unquoted uninstaller paths are resolved from the longest existing prefix, and
  executables in a drive root are refused (unquoted-path hijacking).
- Commands without a full path (such as `MsiExec.exe`) are only resolved in System32;
  PowerShell, reg, sc, schtasks and taskkill are always started from System32.
- The scheduled cleanup only runs with highest privileges when the app is installed
  under Program Files.
- Leftover scanning skips junctions/symlinks and checks again right before deleting.
- CI: read-only token, actions pinned to commit SHAs, format check.

### Removed

- The legacy interface (`--legacy-ui`). The argument is ignored and the Fluent UI opens.
- Internal work notes were removed from the repository and its history.

## [1.2.2-beta] — 2026-11-22

### Fixed

- **Empty Recycle Bin always failed** with "Ukuran Recycle Bin tidak dapat dibaca"
  (the parameter is incorrect). The `SHQUERYRBINFO` struct was declared with
  `Pack = 1` (20 bytes); 64-bit Windows expects 24 bytes, so every query was
  rejected with `E_INVALIDARG`.
- Emptying an already-empty Recycle Bin no longer reports an error
  (`E_UNEXPECTED` is treated as "nothing to do").
- The dashboard card showed **"Belum dipindai"** right after a cleanup. It now
  shows the last cleanup (size, number of files, time, and whether it was the
  scheduled task). The summary survives restarts and is also written by the
  scheduled cleanup.
- Cleanup under-reported freed space when a batch failed part-way. Files that the
  batch had already moved are now counted, and a cancelled cleanup still records
  what it finished.
- The "Empty Recycle Bin" button disappeared after a restart. It is now always
  available on the Cleanup page.
- The tray icon used the generic Windows application icon instead of the app icon.
- Restoring from the tray after minimising opened a small window instead of the
  previous (maximised) size.
- Labels in button rows touched the neighbouring button (Cleanup footer, Settings).

### Changed

- Free-space telemetry refreshes right after a cleanup or after emptying the
  Recycle Bin.
- README screenshots are rendered from the real UI with anonymous sample data
  (`tools/FluentReview <dir> readme`).
- Repository tidy-up: `.gitattributes`, merged `.gitignore`, anonymised preview
  data, CI also builds the review tool.

## [1.2.1-beta.1] — 2026-11-21

### Changed

- The main window opens maximised (Fluent and legacy UI). Title bar, taskbar, and
  window controls stay available.

## [1.2.1-beta] — 2026-11-21

### Fixed

- Cleanup: "select all" no longer ticks Downloads files; they must still be
  selected one by one. Clearing the selection also clears Downloads.
- Settings are saved through a unique temporary file each time. Settings from
  1.2.0 are still read.
- The self-contained uninstaller removes only the files listed when the package was
  built. An install folder that still contains extra files is kept.

### Changed

- Icon and documentation images compressed losslessly.
- Installer name, Windows version info, and window title show the beta version.

## [1.2.0] — 2026-11-21

### Added

- New Fluent WPF interface: nine modules backed by real Windows services, Ctrl+K
  quick search, light/dark theme, and a collapsible sidebar (both persisted).
- Health score from memory use, system-drive free space, auto-start items, and
  processes.
- Duplicate finder keeps one original and re-verifies hashes before moving copies.
- Optional "Empty Recycle Bin" step after cleanup, with its own confirmation.

### Changed

- The previous interface is still available with `ZidWindowsApps.exe --legacy-ui`.

## [1.1.0] — 2026-10-29

First public release.

### Added

- Dashboard with CPU, RAM, disk, startup, processes, and a health score
- Uninstaller for desktop and Store apps with leftover scan (files, folders,
  registry keys) and registry backup
- Process manager with protection for critical processes
- Auto-start manager (reversible, Task Manager `StartupApproved` mechanism)
- Cleanup per category: temp files, browser cache, old Downloads; scheduled
  cleanup via Task Scheduler
- Duplicate finder (size first, then hash)
- System info: CPU, RAM, storage, GPU, battery, firmware, network, drivers,
  TPM, Secure Boot, BitLocker; TXT export
- Battery report, power plans, troubleshooting checks (SFC, disk, network)
- Settings: Indonesian/English navigation labels, tray behaviour, confirmation
  prompts
- Self-contained installer (NSIS), no .NET runtime needed on the target PC

[1.6.1-beta]: https://github.com/zidnammc/ZidWindowsApps/releases/tag/v1.6.1-beta
[1.6.0-beta]: https://github.com/zidnammc/ZidWindowsApps/releases/tag/v1.6.0-beta
[1.5.0-beta]: https://github.com/zidnammc/ZidWindowsApps/releases/tag/v1.5.0-beta
[1.2.2-beta]: https://github.com/zidnammc/ZidWindowsApps/releases/tag/v1.2.2-beta
[1.1.0]: https://github.com/zidnammc/ZidWindowsApps/releases/tag/v1.1.0
