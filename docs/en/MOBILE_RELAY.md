# Mobile Access (E2EE), Android App & Relay Bridge

> 🌐 **Language / Idioma:** [🇧🇷 Português](../MOBILE_RELAY.md) | **🇺🇸 English (current)**

Custódia lets you monitor and control Linux desktop sync directly from your Android phone or tablet using **end-to-end encryption (E2EE)**, without ever sending files, folders, or OAuth2 credentials through intermediary servers.

---

## 1. Zero-Knowledge Architecture

```text
  Custódia Desktop (Linux) ──[WSS + AES-256-GCM]──▶ custodia-relay (relay.tundralab.com.br)
                                                            │
  Custódia Mobile (Android) ◀──[WSS + AES-256-GCM]──────────┘
```

- **Zero file access:** the Relay server (`server/custodia-relay`) strictly forwards encrypted envelopes between paired PCs and mobile devices.
- **Identity and local keys:**
  - Each pairing session generates a 32-byte random root secret and an **8-digit verification code**, expiring automatically in **5 minutes** (`PairingTtl = 5 min`).
  - Once confirmed, desktop and phone derive a per-device key using authenticated **AES-256-GCM** encryption (12-byte nonce, 16-byte authentication tag) with anti-replay enforcement (`ReplayWindow = 10 min`).
  - Supported commands are restricted to control and status: account quota/status, folder list, transfer activity, trigger sync, pause/resume folder, switch active Google account, and sync UI language/theme/accent preferences.

---

## 2. Pairing Your Phone or Tablet with Desktop

1. On **Custódia Desktop**, open **Settings > Mobile Access**.
2. Read the privacy notice and accept the encrypted bridge terms.
3. Generate a pairing code:
   - Desktop displays an **exclusive QR Code** (with an **Enlarge QR** button for easier scanning) valid for **5 minutes**.
   - You can rotate or revoke active codes anytime with one click.
4. On **Custódia Mobile (Android)**:
   - On first launch, choose your language (**Português (Brasil)** or **English**) and accept the **Terms of Use and Privacy**.
   - Point the camera at the circular QR code on your PC (or paste the pairing code manually).
   - Once your PC detects the scan, Desktop displays an **8-digit verification PIN**: enter those 8 digits on your phone to complete pairing.
5. Once paired, a dedicated **Phone** tab automatically appears in Desktop's sidebar showing:
   - Live Relay connection status (`relay.tundralab.com.br`).
   - Paired devices list (automatically distinguishing phones and tablets) with individual revocation.
   - Synced folder and transfer summaries.

---

## 3. Android Companion App (`Custodia Mobile`)

- **Compatibility:** Android 8.0+ (`minSdk 26`, `targetSdk 36`).
- **Multiple paired PCs:** switch cleanly between paired computers from the top host selector or scan a new QR Code without losing existing hosts.
- **PC Disconnected mode:** when your PC is turned off or asleep, the app displays a dedicated offline screen with manual retry, PC switcher, and automatic background reconnection once Custódia starts on your PC.
- **Two-way appearance sync:** changing language (PT/EN), theme (**Dark**, **Light**, or **System**), or accent color (6 palettes) in Settings syncs back to Desktop automatically.
- **Notifications and background keep-alive:**
  - Choose between **Active with sound**, **Mute sound only**, or **Mute all**.
  - Inside Settings (gear icon), a built-in shortcut requests Android battery optimization exemption (`REQUEST_IGNORE_BATTERY_OPTIMIZATIONS`) so `CustodiaMonitorService` stays connected reliably.
- **About pop-up:** inside the Settings gear dialog, **About Custódia** opens a pop-up displaying app version, TundraLab company metadata, active connection details, and links to GitHub, official website, Privacy Policy, Terms of Use, and Google API User Data Policy.

### 3 Interactive Home-Screen Widgets

The Android app includes **3 home-screen widgets** adapting to system Light and Dark themes:

| Widget | Focus | Quick actions |
| :--- | :--- | :--- |
| **Custódia · Compact** | Minimalist pill bar | Online/sync status, switch account (`>`), and one-tap sync |
| **Custódia · Panel** | Full overview | PC status, active account, quota bar, switch account, refresh, and sync |
| **Custódia · Cloud** | Storage quota | Used percentage and free Drive storage, switch account, and quick sync |

---

## 4. Self-Hosting Your Own Relay (`server/custodia-relay`)

By default, leaving the server field empty connects via the official `https://relay.tundralab.com.br` bridge. To host your own Relay on a VPS or private network:

1. Deploy `server/custodia-relay` (`Custodia.Relay.csproj`, .NET 10) using the included `docker-compose.yml`:
   - Runs hardened with `read_only: true`, `cap_drop: ALL`, `no-new-privileges: true`, `192m` memory cap, and `0.5` CPU cap.
   - Binds to `127.0.0.1:8787` behind a TLS reverse proxy (Nginx / Caddy).
2. Supported environment variables:
   - `PORT` (default `8787`)
   - `MAX_HOSTS` (default `500` concurrent Desktop hosts)
   - `MAX_CLIENTS` (default `2000` concurrent mobile clients)
3. Exposed Relay endpoints:
   - `GET /`: verification/status page.
   - `GET /health`: JSON healthcheck (`{"ok": true, "service": "custodia", "utc": ...}`).
   - `WS /ws/host`: WebSocket channel for Desktop hosts (HMAC + timestamp authentication).
   - `WS /ws/client`: WebSocket channel for Android clients.
4. Set `https://your-relay.example.com` in **Settings > Mobile Access** on Desktop before generating your QR Code.
