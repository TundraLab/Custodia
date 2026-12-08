# Changelog

## [4.1.0] - 2026-12-08

### Added
- **New visual identity and official logo:** new high-resolution official **Custodia** icon applied across the Desktop app, graphical installer, system tray, pairing QR Code, and Android companion app.
- **End-to-end encrypted mobile access (Desktop + Android app):** pair phones or tablets under **Settings > Mobile Access** after accepting the terms and security tips, using an exclusive QR Code (with an **Enlarge QR** button, automatic expiration with revocation, and one-tap regeneration when expired) that animates when scanned, displays an 8-digit verification code, and confirms pairing. The official relay (`relay.tundralab.com.br`) never stores your files, photos, or Google credentials.
- **Dedicated Phone tab in the sidebar:** appears automatically once mobile access is enabled, showing encrypted relay status, the `relay.tundralab.com.br` info link, paired devices (auto-detecting phone vs. tablet), and a live summary of folders and transfers.
- **Android companion app with TundraLab identity, Light/Dark themes, and 3 interactive widgets:**
  - **3 native home-screen widgets** (**Custodia · Compact**, **Custodia · Panel**, and **Custodia · Cloud**) adapting automatically to Android Light and Dark themes, with live one-tap refresh and sync, cloud storage overview, quick account switcher (`>`), and paired PC switching.
  - **Exclusive TundraLab artwork in Light and Dark themes** for first launch, QR Code scanning, 2FA PIN entry, main dashboard, and **PC disconnected** mode (sleeping penguin in the arctic tundra in both night and day variants with silent background reconnection).
  - Real-time folder and activity updates (up to 150 recent items), visual badges for **Upload**, **Download**, and **Delete**, reorganized top bar with paired-PC selector and action capsule, and **Settings** syncing theme (**Dark**, **Light**, or **System**), 6 accent colors, and language in real time with your computer.
  - Background monitoring service hardened for Android 15/16 with options to **mute sound only** or **mute all notifications**, alerts scoped to the active Google account, and battery optimization guidance.
- **On-demand Google Drive Virtual Folder (`~/Custódia`) with Shared Drives:** browse **My Drive**, **Shared with me**, and **Shared Drives** directly from your Linux file manager without downloading everything to disk.
- **Interactive conflict resolution and Drive version history:** new **Ask before overwriting** conflict policy with a visual side-by-side comparison dialog (size, timestamp, and previews for local vs. cloud) plus a choice to apply to remaining conflicts in the cycle, and a **Version History** modal in the file menu to download or restore previous Google Drive revisions.
- **Incremental Delta Sync, system accent color, and native Linux keyring storage:** automatic sync cycles now query only real cloud changes, appearance settings support automatic GNOME accent tracking (**Automatic (GNOME System)**), and account tokens are encrypted at rest with AES-256-GCM backed by your native system keyring (GNOME Keyring / KWallet) with transparent migration.
- **Native Nautilus (GNOME) and Dolphin (KDE) integration:** live sync status emblems directly on synced files, sidebar shortcuts in your file manager, and context menu actions to sync, pause/resume, copy share link, open in Google Drive, or reveal in Custodia.
- **Change local folder without re-downloading:** new **Change folder** action in **Sync Folders** to relocate a synced folder on your computer without deleting cloud files or downloading everything again.
- **Default video player selector:** choose in **Settings** between automatic playback (prioritizing dedicated players such as MPV or VLC), your system default player, or a custom application.

### Improved
- **Redesigned Settings, About, and Phone screens:** better use of window width, **Sync** tab organized into clear sections with an interactive ignore list (`+` button and red removal chips), simplified **Local API** tab without technical jargon, cleaner numeric inputs and dropdowns, and removal of redundant visual pills.
- **Multi-account workflow and notification controls:** dedicated drag-and-drop area for `.json` credentials with automatic validation (reusing the active JSON or importing a separate one per account), quick `>` account switcher in the Desktop sidebar and Android app, notifications scoped to the active account, and direct mute controls in **Settings** and the **system tray**.
- **Faster media previews:** tuned instant in-app preview threshold and more reliable playback in external video players.

### Fixed
- **Android background stability and reconnection:** fixed unexpected crashes during concurrent reconnects and Android 15/16 background service timeouts, and eliminated offline screen flickering during silent background reconnection.
- **Unpair synchronization between phone and PC:** disconnecting a device from the Android app immediately removes it from the Desktop paired devices list and clears stale QR notices after pairing completes.
- **Android folder sync state compatibility:** fixed folder sync status parsing between Desktop and mobile.
- **Sharing for read-only files and folders:** fixed errors when opening share options on restricted items (allowing link copy), improved direct folder links, added scrolling to the permissions list, and added clear notices when a session expires.
- **Drag-and-drop and Linux UI smoothness:** fixed drag-and-drop uploads in **My Files** and `.json` import in **Settings > Accounts**, along with smoother animations across Desktop views.
- **Nautilus extension and file manager actions:** fixed launching across installation formats, opening browser links from AppImage, explicit action notifications, Wayland/GNOME window focus, and redirecting to **Accounts** when a session expires.
- **Session restoration on startup:** Custodia no longer shows expired accounts as connected after a silent refresh failure.

## [4.0.0] - 2026-11-27

### Added
- **Lightweight Linux graphical installer (`Custodia-Installer-x86_64.AppImage`):** compact graphical installer where you pick the release version and format (`.deb`, `.rpm`, or `.AppImage`, with a recommendation for your distro), verify integrity via SHA-256, install, and auto-clean on completion.
- **Native `.deb` package:** official `.deb` distribution for Ubuntu, Debian, Pop!_OS, and Linux Mint alongside `.rpm` and `.AppImage`.
- **Sharing and "Shared with me" tab:** browse and download files shared with your account, create or revoke public share links (view or edit), and invite people by email directly in the app.
- **Redesigned My Files:** cleaner single-line layout, faster grid thumbnails, custom TundraLab icons, Google Vids support, and a **Save as...** destination picker on download.
- **Transfer Queue with filters and resume:** filter by uploads, downloads, or failures, retry failed items in one click, resume large transfers after disconnects, and configure an optional bandwidth limit.
- **Instant auto-save Settings:** preferences save immediately without manual Save buttons, and the **About** tab includes a direct GitHub repository shortcut.
- **Stability and fluidity fixes:** eliminated freezes during transfers and thumbnail decoding, fixed reload animation direction, and polished Trash and queue views.

## [3.0.5] - 2026-11-26

### Added
- **Favorites tab in the File Hub:** star files and folders in one click, manage favorites in batch, and access them quickly from the **Favorites** tab with Google Drive sync and offline support.
- **Concurrent uploads, downloads, and syncs with configurable limit:** upload multiple files or entire folders at once, download multiple items in parallel, and choose between 1 and 6 concurrent transfers or unlimited in **Settings > Sync**.

### Changed
- **Direct folder deletion:** deleting an entire folder on your PC or Google Drive now moves the whole folder to Trash in one operation instead of file by file.
- **Optimized transfers for larger files:** upload and download chunk sizes scale with file size to reduce requests and improve throughput.
- **Animated indicator in Sync Folders:** pulsing emblem while monitored and spinning animation while actively syncing.
- **Cleaner Transfer Queue badges:** simplified timestamp and Material Design 3 direction/status chip.

### Fixed
- **File preview in the Hub:** fixed the **Preview** action for images, PDFs, documents, text, and videos without freezing or conflicting with grid thumbnails.

## [3.0.4] - 2026-11-25

### Added
- **Light Theme and Automatic (System) mode:** choose between **Dark**, **Light**, or **Automatic (System)** under **Settings > Appearance & Language** with instant application.
- **Light-mode contrast and icon adaptation:** accent colors, status badges, cards, sidebar, and TundraLab logos automatically adapt for comfortable reading in both Light and Dark themes.

## [3.0.3] - 2026-11-25

### Changed
- **Material Design 3 redesigned tabs:** **Sync Folders**, **Transfer Queue**, **Activity Logs**, and **About** updated with cleaner borderless cards, contextual buttons, and simpler navigation.
- **Clearer copy and subtitles:** simplified user-facing descriptions across the app.
- **Smart Transfer Queue ordering:** completed transfers bubble to the top and scroll into view automatically.

### Fixed
- **Full scrolling on the About tab in full screen:** adjusted bottom spacing so support and submission buttons remain fully accessible.

## [3.0.2] - 2026-11-24

### Changed
- **Refreshed My Files layout:** separates **Folders** (compact horizontal cards) and **Files** (clean thumbnail/icon cards) with contextual selection bars.
- **Streamlined header and search:** simplified breadcrumb bar, integrated search with quick clear, and clearer tab filters (**Google Drive**, **Synced**, and **Trash**).
- **Six accent colors:** added **Purple**, **Amber**, **Rose**, and **Cyan** alongside Blue and Emerald Green.
- **Refined sidebar and tray icons:** crisp custom TundraLab vector icons across the app and system tray.

### Fixed
- **More reliable previews:** improved support for extensionless text files and automatic fallback for large Google Workspace documents.
- **Preserved folder customizations during initial sync:** nickname, color, and icon choices are no longer overwritten during the first background sync.

## [3.0.1] - 2026-11-24

### Added
- **Accent color selector:** switch between **Blue** and **Emerald Green** directly in **Settings**.
- **Rename and move in My Files:** quick toolbar and context-menu actions to rename or move items on Google Drive and local folders.
- **Confirmation before destructive actions:** confirmation prompt before removing a synced folder or clearing activity logs.

### Improved
- **Categorized Settings:** organized into **General**, **Accounts**, **Sync**, and **Local API** tabs.
- **Update panel layout:** dedicated scrolling and line wrapping in the **About** tab update card.

## [3.0.0] - 2026-11-24

### Changed
- **Full Material Design 3 redesign:** cleaner dark palette, rounded buttons, pill navigation, and tonal elevation cards.
- **Linux/GNOME-inspired grouped lists:** related options grouped cleanly across **Settings**, **Accounts**, **About**, and **Logs**.
- **Standardized status and alert colors:** consistent contrast for uploads, downloads, success, warnings, and errors.

### Added
- **Privacy, Terms of Use, and first-run consent:** review Terms of Use and Privacy Policy on first launch and choose whether to receive optional welcome/disconnect emails.

## [2.9.2] - 2026-11-24

### Changed
- **Folder customization directly in My Files:** right-click any folder to customize nickname, color, and icon.
- **Red highlight for destructive actions:** **Move to Trash**, **Delete permanently**, and **Empty Trash** highlighted in red in context menus.
- **Automated emails without Gmail permission:** welcome and disconnect notifications sent directly by TundraLab without requesting Gmail access.
- **Updated documentation and security guide:** clearer privacy, permission, and architecture explanations.

### Fixed
- **Cleaner feedback form on the About tab:** technical diagnostics option appears only when reporting a bug.
- **Cleaner credentials card:** removed redundant badges in **Settings**.

## [2.9.1] - 2026-11-24

### Changed
- **Redesigned tray icon:** sharper status indicator for uploads, downloads, deletions, syncs, and alerts.
- **Easier multi-account and credential management:** drag-and-drop JSON import in **Settings**, auto-detection in `~/Downloads`, and quick per-account actions.
- **Preserve folders on disconnect:** option to keep folder mappings when removing an account.
- **Unified Bug and Suggestion support:** adaptive form on the **About** tab with automatic personal-data redaction in diagnostics.
- **Complete context menu in My Files:** right-click empty areas for **New Folder**, **Upload File**, **Refresh**, **Back**, and selection.

### Fixed
- **Tray status stuck after tasks finish:** ensured tray returns to idle once transfers complete.
- **Email alerts on secondary accounts:** improved delivery when multiple accounts are connected.

## [2.9.0] - 2026-11-24

### Added
- **Dynamic system tray icon:** real-time visual status for uploads, downloads, deletions, syncs, and errors.
- **Folder creation and batch folder uploads:** **New Folder** button and multi-folder upload preserving empty subfolders.
- **Folder customization:** custom nickname, color, and icon reflected in **My Files**.
- **Visual alerts for failed transfers:** clear indicators in the sidebar, **Transfer Queue**, and **My Files**.
- **Customizable notification sounds:** 6 built-in tones with preview button or silent mode.
- **Optional email notifications:** automatic confirmation when connecting or disconnecting a Google account.
- **Update schedule and built-in support on the About tab:** automatic check interval display, offline detection, and bug/suggestion forms.
- **First-sync completion notification:** dedicated alert when a newly added folder finishes its first sync.

### Changed
- **Renamed My Drive tab to My Files:** updated across the UI, tray menu, remote browser, and documentation.

### Fixed
- **Full Transfer Queue history:** removed the 200-item display cap.
- **Sync animation stops when finished:** fixed indicator continuing to spin after all folders finish syncing.
- **Offline update check:** check button exits immediately and reports when the computer is offline.

## [2.8.0] - 2026-11-20

### Changed
- **New official name and visual identity (`Custódia by TundraLab`):** renamed to **Custódia** (*"Your files. Always safe."*), with a new logo, new system tray icon, new `Custodia` packages (`.rpm` and `.AppImage`), and automatic migration of saved accounts and settings.
- **Improved About tab and update panel:** cards use full window width, **Download and update now** sits right above release notes, and the changelog panel scrolls independently without resizing the window.

## [2.7.4] - 2026-11-20

### Fixed
- **Clean autostart without duplicate tray icons:** waits for the Linux top bar to load before registering the tray icon, preventing duplicate icons or early exits right after login.
- **Automatic tray icon recovery:** automatically recreates the tray icon if the desktop panel restarts or temporarily fails.
- **Duplicate menu shortcut cleanup:** `.rpm` installs no longer create a second redundant shortcut in the user folder.

## [2.7.3] - 2026-11-19

### Improved
- **Clean shutdown on uninstall or update:** automatically closes running instances (including AppImage in the tray) when updating or removing via terminal.
- **Graceful system signal handling:** cleanly shuts down tray, sync engine, and local API on system termination signals.
- **Cleaner release notes in About:** formats headings and bullets clearly without raw markup symbols.

## [2.7.2] - 2026-11-19

### Added
- **5-second update check animation:** displays an animated progress bar with clear steps and countdown while checking for updates.
- **Monthly automatic check by default:** checks for new releases every 30 days by default, with Settings options for monthly, biweekly, weekly, or on startup.

## [2.7.1] - 2026-11-19

### Improved
- **Release notes preview before updating:** new version notes appear directly in the **About** tab before starting the download.
- **Version shown in tray tooltip:** hovering the system tray icon displays the installed version.
- **Clean folder after terminal install/update:** temporary `.rpm` and `.AppImage` installers are cleaned up automatically after installation finishes.

## [2.7.0] - 2026-11-18

### Added
- **Enforced single instance:** launching Custodia again brings the existing window (even when minimized to tray) to the foreground.
- **Built-in in-app updater:** manual and automatic update checks, subtle top banner, system notification, download progress bar, integrity check, and assisted install for `.rpm` and `.AppImage`.
- **Extra terminal installer options:** automatic latest-version detection and direct update command for existing installs.

### Changed
- Dynamic version display across the app without hardcoded strings.
- Removed outdated `.deb` mentions from repository docs (before native `.deb` support arrived in 4.0.0).

## [2.6.0] - 2026-11-18

### Added
- **Multi-selection in My Files:** select multiple files in List or Grid mode using checkboxes, `Ctrl + Click`, `Shift + Click`, or `Ctrl + A`, with batch actions (download, Trash, restore, permanent delete, and multi-file upload).
- **Transfer animations and colors:** blue for uploads, green for downloads, and red for deletions in the sidebar and Transfer Queue, with a detail panel on click.
- **Native notifications with quick action:** **Open folder** button in system sync notifications and automatic suppression when nothing changed.
- **Broader Linux desktop support:** tuned for KDE Plasma 5 and 6 (dialogs, shortcuts, Dolphin, and Trash) alongside GNOME and COSMIC (Pop!_OS).
- **Interactive terminal installer:** official wizard to install, update, or remove `.rpm` and `.AppImage` packages with integrity verification.
- **Dedicated flow for additional accounts:** prompts for the new account's credentials file before opening browser authorization.
- **Visual previews and setup guide:** added screenshots and illustrated OAuth setup guide to documentation.

### Security
- **Invalid path protection:** strict path validation across downloads, subfolder reads, and uploads to prevent access outside synced folders.
- **Hardened local communication:** origin checks on local requests and automatic rejection of web-type credentials instead of desktop credentials.

### Fixed
- **Reliable restore from tray:** clicking the tray icon reliably restores the minimized window on GNOME, Pop!_OS, and KDE Plasma.
- **AppImage shortcuts and autostart:** proper desktop menu shortcut and autostart generation for AppImage.
- **Cleaner screen headers:** removed repetitive page subtitles.

## [2.5.0] - 2026-11-17

### Added
- **Built-in local automation:** loopback-only local server for status queries and personal integrations.
- **File previews and thumbnails:** disk cache and built-in viewer for images, audio, video, PDFs, and office documents.
- **Automatic memory optimization:** periodic and manual cleanup of offscreen media caches for low tray memory usage.
- **Multi-account foundation:** groundwork for connecting and switching Google accounts in the sidebar.

### Improved
- Faster remote folder listing and immediate storage quota refresh after downloads or deletions.

## [2.4.0] - 2026-11-05

### Added
- **Transfer Queue screen:** real-time progress bars, active task cancellation, and completed-item cleanup.
- **Cloud storage breakdown:** separate space usage for Drive, Gmail/Photos, and Trash with a quick manage-storage shortcut.
- **Instant language switching:** switch between Portuguese (Brazil) and English in real time without restarting.
- **UI zoom control:** adjust scaling from 100% to 300% in Settings or via `Ctrl +`, `Ctrl -`, and `Ctrl 0`.

## [2.2.0] - 2026-10-18

### Added
- **Remote Google Drive browser:** browse cloud folders before choosing which ones to sync or download on demand.
- **Full Trash integration:** view trashed Google Drive items, restore files, or permanently delete them from the app.
- **Search and view toggle:** quick name/path search and Grid/List switching.

### Improved
- Friendly conversion and export for Google Docs, Sheets, and Slides on download.

## [2.0.0] - 2026-10-02

### Changed
- Structural separation of sync engine, local service, and desktop UI.
- New native Linux desktop UI with unified dark theme across modern and classic desktop sessions.

### Added
- **Persistent system tray icon:** close the window while keeping background sync active.
- **Autostart with Linux session:** option to launch automatically on login.
- **About screen:** displays version, developer info, and official repository shortcut.

## [1.5.0] - 2026-09-12

### Added
- **Two sync modes per folder:** choose **Two-Way** or **Upload-Only / Backup**.
- **Exclusion rules:** filter out temporary files, caches, and user-defined patterns.
- **Integrity and conflict checks:** automatic content comparison before overwriting local or cloud changes.

### Fixed
- Prevented unnecessary re-uploads immediately after downloading an updated file.

## [1.2.0] - 2026-08-22

### Added
- **Continuous folder watcher:** automatically detects created, modified, or moved files, debouncing rapid edits.
- **Persistent local history:** safely stores accounts, mapped folders, and per-file state across restarts.
- **Activity Logs screen:** detailed sync history with event-type filters and text search.

## [1.0.0] - 2026-08-01

### Added
- **Initial Custodia release for Linux:** first desktop client to sync local folders with Google Drive.
- **Secure BYO-credentials auth:** direct connection to the user's Google account with protected local key storage.
- **Initial folder mapping:** link local Linux directories to Google Drive folders.
