# Troubleshooting

> 🌐 **Language / Idioma:** [🇧🇷 Português](../TROUBLESHOOTING.md) | **🇺🇸 English (current)**

Practical guide to diagnose and resolve common issues with installation, desktop integration, OAuth2 authentication, and multimedia previews.

---

## 1. AppImage won't open or doesn't launch on double-click

### Most common cause — Execution permission disabled
For Linux security reasons, `.AppImage` files downloaded from a web browser do not have permission to run as a program by default.

**How to fix using your file manager (no terminal needed):**
1. Open your **Downloads** folder (GNOME Files, Dolphin, etc.).
2. Right-click the `.AppImage` file (`Custodia-Installer-x86_64.AppImage` or `Custodia-4.1.0-x86_64.AppImage`).
3. Click **Properties**.
4. Enable **Executable as Program** *(on some desktops: **Permissions** tab → check **Allow executing file as program** / **Is executable**)*.
5. Close Properties and double-click the file to launch it.

**Terminal alternative:**
```bash
chmod +x Custodia-Installer-x86_64.AppImage
./Custodia-Installer-x86_64.AppImage
```

> **GNOME Files tip:** if double-clicking still opens a "Run Software" prompt without launching after enabling **Executable as Program**, clear the conflicting MIME association:
> ```bash
> sed -i '/application\/vnd\.appimage=/d' ~/.config/mimeapps.list
> ```

### Case 2 — FUSE error (`libfuse.so.2`)
On newer distributions (such as Ubuntu 24.04+, Pop!_OS, or Fedora without `fuse2`), the AppImage may fail when trying to mount the image.

**Solution 1 — Run by extracting temporarily (without FUSE):**
```bash
./Custodia-4.1.0-x86_64.AppImage --appimage-extract-and-run
```

**Solution 2 — Install FUSE2 support:**
- **Fedora:**
  ```bash
  sudo dnf install fuse fuse-libs
  ```
- **Ubuntu / Pop!_OS / Debian:**
  ```bash
  sudo apt install libfuse2
  ```

---

## 2. System tray icon does not appear on GNOME

GNOME Workstation does not display `StatusNotifierItem` / AppIndicator icons natively without an extension. *(On KDE Plasma and Pop!_OS, support is enabled by default.)*

**Solution (Fedora Workstation / GNOME):**
```bash
sudo dnf install gnome-shell-extension-appindicator
gnome-extensions enable appindicatorsupport@rgcjonas.gmail.com
```
After enabling for the first time, **log out and log back in** to your GNOME session so the top bar loads the extension. *(Using `gnome-extensions enable` preserves your other existing GNOME extensions.)*

---

## 3. D-Bus notifications or sound are not working

- **Visual notifications:** verify that your desktop environment's notification daemon is running and **Do Not Disturb** mode is not turned on in GNOME, KDE Plasma, or COSMIC.
- **Notification ringtones:** Custódia includes 6 synthesized ringtone variations plus silent mode. Check in **Settings** that notification sound is not set to silent and that your default audio device (`PipeWire`/`PulseAudio`) is active.

---

## 4. `403: access_denied` error when connecting a Google account (OAuth2)

This error occurs when the Google Cloud Console project is in **Testing** mode and the email used to sign in has not been added to the test users list.

**Solution:**
1. Open [Audience in Google Auth Platform](https://console.cloud.google.com/auth/audience).
2. Scroll to **Test users** and click **+ Add users**.
3. Add the exact Gmail/Google address you are using in Custódia and save.
4. Try connecting again from the application.

See the illustrated step-by-step guide in [OAuth2 Setup](OAUTH_SETUP.md).

---

## 5. OAuth2 JSON rejected on import (`Web` vs `Desktop app`)

Custódia accepts only **Desktop app** credentials (`"installed"` field in the JSON). **Web application** (`"web"`) credentials are rejected for security.

**Solution:**
- In Google Cloud Console (**APIs & Services → Credentials → + Create credentials → OAuth client ID**), select **Desktop app**, download the new `client_secret_*.json`, and import it into Custódia.

---

## 6. PDF, video, audio, or Office previews do not load thumbnails

The core app runs without external dependencies, but full thumbnail generation and multimedia previews use standard system tools when available.

**Install the recommended optional packages:**
- **Fedora / RHEL:**
  ```bash
  sudo dnf install poppler-utils ghostscript ffmpeg libreoffice ImageMagick
  ```
- **Pop!_OS / Ubuntu / Debian:**
  ```bash
  sudo apt install poppler-utils ghostscript ffmpeg libreoffice imagemagick
  ```

---

## 7. `.rpm` package installation or update fails

- **Conflict or corrupted package:** validate the `SHA-256` hash against the `SHA256SUMS.txt` file from the same release or use the official installer:
  ```bash
  ./install-custodia.sh --update
  ```
- **Manual installation with `dnf`:**
  ```bash
  sudo dnf install -y ./Custodia-4.1.0-1.x86_64.rpm
  ```

---

## 8. Local REST API (`127.0.0.1:5080`) does not respond or returns `401`

1. Confirm Custódia is running (the embedded HTTP server starts alongside the application).
2. Test locally on *loopback* passing the Bearer token (`~/.config/custodia/api-token`):
   ```bash
   API_TOKEN="$(cat ~/.config/custodia/api-token)"
   curl -s -H "Authorization: Bearer ${API_TOKEN}" http://127.0.0.1:5080/api/v1/status
   ```
3. Check whether another local process is already occupying port `5080`:
   ```bash
   ss -tlnp | grep 5080
   ```
4. Remember that the API listens exclusively on `127.0.0.1` (it does not respond on external network IPs or `0.0.0.0`).

---

## 9. Virtual Drive (`~/Custódia`) fails to mount via FUSE

- **Missing `fusermount3`:** install FUSE 3 for your distribution:
  - Fedora: `sudo dnf install fuse3`
  - Ubuntu / Pop!_OS / Debian: `sudo apt install fuse3`
- **Stale mount after abrupt shutdown:** detach safely and re-enable in **Settings**:
  ```bash
  fusermount3 -u -z ~/Custódia
  ```

---

## 10. Custódia emblems or context menu missing in Nautilus / Dolphin

- **GNOME Files (Nautilus):** ensure `python3-nautilus` (`nautilus-python`) is installed and restart the Nautilus background daemon so extensions reload:
  ```bash
  nautilus -q
  ```
- **KDE Dolphin:** confirm Custódia ServiceMenus are enabled in Dolphin's context menu settings and check integration toggles in Custódia **Settings**.

---

## 11. Android app shows "PC disconnected" or fails pairing

- **Expired QR Code:** pairing sessions expire after **5 minutes** for security; generate a new code on Desktop if it times out before scanning.
- **PC asleep or closed:** the mobile app stays connected via Relay and resumes automatically once Custódia Desktop is open again.
- **Android killing background monitoring:** open Settings (gear icon) in the mobile app and tap **Allow background** to exempt Custódia from battery optimization.

---

## 12. Collecting technical diagnostics to report a bug

In Custódia's **About** tab:
1. Select **Bug / Error** in the support form.
2. Click **View data** to inspect the sanitized diagnostic bundle (no tokens, passwords, or file contents).
3. Use **Copy text** if the full log exceeds the browser's URL length limit when opening the GitHub issue.
