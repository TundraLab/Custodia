# Virtual Drive (FUSE) & Nautilus / Dolphin Integration

> 🌐 **Language / Idioma:** [🇧🇷 Português](../VIRTUAL_DRIVE_SHELL.md) | **🇺🇸 English (current)**

Beyond standard folder sync, Custódia integrates Google Drive directly into your Linux file manager with an **on-demand FUSE Virtual Drive (`~/Custódia`)**, **status emblems**, **sidebar bookmarks**, and **native context menus** for Nautilus (GNOME Files) and Dolphin (KDE Plasma).

---

## 1. FUSE Virtual Drive (`~/Custódia`)

`GoogleDriveVirtualFileSystem` mounts a userspace virtual filesystem via **FUSE (`fusermount3`)**, letting you browse and open cloud folders without pre-downloading your entire Google Drive.

### Default Mounted Tree (`AppPaths.DefaultVirtualDrivePath`)

Once an account is connected and **Virtual Drive** is enabled in **Settings**, Custódia mounts `~/Custódia` with up to 3 top-level branches:

| Root Folder | Contents | Read / Write behavior |
| :--- | :--- | :--- |
| **`My Drive`** (`Meu Drive`) | Complete personal Google Drive tree | Full read and write |
| **`Shared with me`** (`Compartilhados comigo`) | Items shared by others with your account | Read-only branch |
| **`Shared drives`** (`Drives compartilhados`) | All Workspace Shared Drives available to the account | Root protected (cannot create new Drives); folders inside each Drive are writable |

### On-Demand Caching and Staging

- Directory listings and metadata are fetched lazily from Google Drive API v3 without consuming local disk upfront.
- Opened files are cached temporarily under `~/.cache/custodia/vfs-cache`, and edited uploads are staged safely in `~/.cache/custodia/vfs-staging` before committing to Google Drive.
- System requirement: `/dev/fuse` device and `fusermount3` (or `fusermount`) available on the system (`fuse3` package on Fedora / Ubuntu / Debian / Arch).

---

## 2. Native Nautilus & KDE Dolphin Integration

`LinuxFileManagerIntegrationService` configures file-manager integration in user space (each option can be toggled individually in **Settings**):

### Status Emblems and Bookmarks

- **Installed emblems:** placed under `~/.local/share/icons/hicolor/scalable/emblems/` (and `/usr/share/icons/hicolor/scalable/emblems/` in `.deb`/`.rpm` packages):
  - `emblem-custodia-synced`: synced file or folder
  - `emblem-custodia-syncing`: transfer or sync currently active
  - `emblem-custodia-paused`: paused folder
  - `emblem-custodia-error`: folder or item requiring attention
- **Sidebar Bookmarks:** registers bookmarks in `~/.config/gtk-3.0/bookmarks` (GNOME Files / GTK) and XDG bookmarks (KDE / Dolphin) pointing to the Virtual Drive (`~/Custódia`) and synced local folders.

### Context Menu Actions and IPC

- **GNOME Files (Nautilus):** Python extension `custodia_nautilus.py` installed under `/usr/share/nautilus-python/extensions/` (or `~/.local/share/nautilus-python/extensions/`) using `nautilus-python`.
- **KDE Dolphin:** KIO `ServiceMenus` installed in `/usr/share/kio/servicemenus/custodia.desktop` and `kservices5` (`~/.local/share/kio/servicemenus/`).
- **Context menu actions:**
  - **Sync now** (`--shell-action sync %F`)
  - **Open in Google Drive** (`--shell-action open_drive %f`)
  - **Copy share link** (`--shell-action copy_link %f`)
  - **Pause / Resume sync** (`--shell-action toggle_pause %F`)
  - **Show in Custódia** (`--shell-action show_in_app %f`)

For fast emblem status lookups from Nautilus without spawning processes per folder, Custódia runs a local low-latency IPC server (`FileManagerIpcServer`); `--shell-status <path>` is also supported directly from CLI for diagnostics.

---

## 3. Supported CLI Flags

| Flag | Purpose |
| :--- | :--- |
| `--minimized` | Launches Custódia minimized to the system tray (used for autostart) |
| `--installer` / `--install` | Opens the built-in graphical update/installer window (`InstallerWindow`) |
| `--shell-action <action> <paths...>` | Dispatches a file-manager context action (`sync`, `open_drive`, `copy_link`, `toggle_pause`, `show_in_app`) to the active instance |
| `--shell-status <path>` | Queries the sync status of a synced or virtual drive path |
