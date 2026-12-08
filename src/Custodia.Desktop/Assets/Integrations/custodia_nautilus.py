"""Nautilus extension for Custodia (context menus and sync status emblems)."""

import json
import locale
import os
import shutil
import socket
import subprocess
import sys
import threading
import time

from gi.repository import GObject, Nautilus


LABELS = {
    "pt": {
        "root_tip": "Ações do Google Drive com o Custódia",
        "sync_now": "Sincronizar agora",
        "open_drive": "Abrir no Google Drive",
        "copy_link": "Copiar link de compartilhamento",
        "pause_sync": "Pausar sincronização",
        "resume_sync": "Retomar sincronização",
        "show_in_app": "Mostrar no Custódia",
        "add_folder": "Sincronizar pasta com o Custódia",
        "upload_file": "Enviar para o Google Drive",
        "open_app": "Abrir Custódia",
    },
    "en": {
        "root_tip": "Google Drive actions with Custodia",
        "sync_now": "Sync now",
        "open_drive": "Open in Google Drive",
        "copy_link": "Copy share link",
        "pause_sync": "Pause sync",
        "resume_sync": "Resume sync",
        "show_in_app": "Show in Custodia",
        "add_folder": "Sync folder with Custodia",
        "upload_file": "Upload to Google Drive",
        "open_app": "Open Custodia",
    },
}

PING_CACHE_TTL_SECONDS = 1.5
STATUS_CACHE_TTL_SECONDS = 1.5
OFFLINE_BACKOFF_SECONDS = 2.0
QUERY_SOCKET_TIMEOUT_SECONDS = 0.15
ACTION_SOCKET_TIMEOUT_SECONDS = 15.0
MAX_STATUS_CACHE_SIZE = 2048


def _resolve_socket_path():
    runtime_dir = os.environ.get("XDG_RUNTIME_DIR")
    if runtime_dir and os.path.isdir(runtime_dir):
        candidate = os.path.join(runtime_dir, "custodia-shell.sock")
        if len(candidate.encode("utf-8")) < 100:
            return candidate
    return os.path.join("/tmp", f"custodia-shell-{os.getuid()}.sock")


def _resolve_custodia_executable():
    home = os.path.expanduser("~")
    candidates = [
        shutil.which("custodia"),
        os.path.join(home, ".local", "bin", "custodia"),
        "/usr/bin/custodia",
        "/opt/custodia/Custodia",
        os.path.join(home, ".local", "opt", "custodia", "Custodia.AppImage"),
    ]
    for candidate in candidates:
        if candidate and os.path.isfile(candidate) and os.access(candidate, os.X_OK):
            return candidate
    return None


def _log_debug(message):
    try:
        cache_dir = os.environ.get("XDG_CACHE_HOME") or os.path.join(os.path.expanduser("~"), ".cache")
        log_dir = os.path.join(cache_dir, "custodia")
        os.makedirs(log_dir, exist_ok=True)
        log_path = os.path.join(log_dir, "nautilus-extension.log")
        if os.path.exists(log_path) and os.path.getsize(log_path) > 262_144:
            os.replace(log_path, log_path + ".old")
        with open(log_path, "a", encoding="utf-8") as fh:
            fh.write(f"{time.strftime('%Y-%m-%d %H:%M:%S')} {message}\n")
    except Exception:
        pass


def _detect_system_lang():
    lang = ""
    try:
        loc = locale.getlocale()[0]
        if loc:
            lang = loc
    except Exception:
        lang = ""
    if not lang:
        lang = os.environ.get("LC_ALL") or os.environ.get("LANG") or ""
    return "en" if lang.lower().startswith("en") else "pt"


class _CustodiaIpcClient:
    def __init__(self):
        self._lock = threading.Lock()
        self._ping_data = None
        self._ping_at = 0.0
        self._offline_until = 0.0
        self._status_cache = {}

    def _request_raw(self, payload, timeout_seconds):
        sock_path = _resolve_socket_path()
        if not os.path.exists(sock_path):
            return None

        sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        try:
            sock.settimeout(timeout_seconds)
            sock.connect(sock_path)
            raw = (json.dumps(payload, separators=(",", ":")) + "\n").encode("utf-8")
            sock.sendall(raw)

            chunks = []
            while True:
                data = sock.recv(4096)
                if not data:
                    break
                nl = data.find(b"\n")
                if nl >= 0:
                    chunks.append(data[:nl])
                    break
                chunks.append(data)

            text = b"".join(chunks).decode("utf-8", errors="replace").strip()
            if not text:
                return None
            return json.loads(text)
        except Exception:
            return None
        finally:
            try:
                sock.close()
            except Exception:
                pass

    def get_ping(self):
        now = time.monotonic()
        with self._lock:
            if now < self._offline_until:
                return None
            if self._ping_data is not None and (now - self._ping_at) < PING_CACHE_TTL_SECONDS:
                return self._ping_data

        response = self._request_raw({"cmd": "ping"}, QUERY_SOCKET_TIMEOUT_SECONDS)
        now = time.monotonic()
        with self._lock:
            if response and response.get("ok"):
                self._ping_data = response
                self._ping_at = now
                self._offline_until = 0.0
                return response
            self._ping_data = None
            self._offline_until = now + OFFLINE_BACKOFF_SECONDS
            return None

    def get_status(self, path):
        if not path:
            return None
        now = time.monotonic()
        with self._lock:
            if now < self._offline_until:
                return None
            cached = self._status_cache.get(path)
            if cached is not None and (now - cached[0]) < STATUS_CACHE_TTL_SECONDS:
                return cached[1]

        response = self._request_raw({"cmd": "status", "path": path}, QUERY_SOCKET_TIMEOUT_SECONDS)
        now = time.monotonic()
        with self._lock:
            if response and response.get("ok"):
                status = response.get("status")
                if len(self._status_cache) >= MAX_STATUS_CACHE_SIZE:
                    self._status_cache.clear()
                self._status_cache[path] = (now, status)
                return status
            if response is None:
                self._offline_until = now + OFFLINE_BACKOFF_SECONDS
            return None

    def get_status_batch(self, paths):
        clean_paths = [p for p in paths if p]
        if not clean_paths:
            return {}
        if len(clean_paths) == 1:
            single = self.get_status(clean_paths[0])
            return {clean_paths[0]: single} if single else {}

        now = time.monotonic()
        with self._lock:
            if now < self._offline_until:
                return {}

        response = self._request_raw(
            {"cmd": "status_batch", "paths": clean_paths},
            QUERY_SOCKET_TIMEOUT_SECONDS * 2,
        )
        now = time.monotonic()
        with self._lock:
            if response and response.get("ok"):
                results = response.get("results") or {}
                if len(self._status_cache) >= MAX_STATUS_CACHE_SIZE:
                    self._status_cache.clear()
                for key, val in results.items():
                    self._status_cache[key] = (now, val)
                return results
            if response is None:
                self._offline_until = now + OFFLINE_BACKOFF_SECONDS
            return {}

    def trigger_action(self, action, paths):
        def _worker():
            try:
                response = self._request_raw(
                    {"cmd": "action", "action": action, "paths": list(paths)},
                    ACTION_SOCKET_TIMEOUT_SECONDS,
                )
                if response is not None:
                    _log_debug(f"action={action} paths={len(paths)} response={response}")
                    with self._lock:
                        self._status_cache.clear()
                        self._ping_at = 0.0
                    return

                exe = _resolve_custodia_executable()
                if exe:
                    _log_debug(f"action={action} fallback_exe={exe}")
                    subprocess.Popen(
                        [exe, "--shell-action", action, *paths],
                        stdout=subprocess.DEVNULL,
                        stderr=subprocess.DEVNULL,
                        stdin=subprocess.DEVNULL,
                        start_new_session=True,
                    )
                    return

                _log_debug(f"action={action} no_ipc_no_exe")
                if action == "show_in_app":
                    subprocess.Popen(
                        ["gtk-launch", "custodia"],
                        stdout=subprocess.DEVNULL,
                        stderr=subprocess.DEVNULL,
                        stdin=subprocess.DEVNULL,
                        start_new_session=True,
                    )
            except Exception as exc:
                _log_debug(f"trigger_action error action={action}: {exc}")

        thread = threading.Thread(target=_worker, daemon=True)
        thread.start()


if not getattr(sys, "_custodia_nautilus_registered", False):
    sys._custodia_nautilus_registered = True

    class CustodiaNautilusExtension(
        GObject.GObject, Nautilus.MenuProvider, Nautilus.InfoProvider
    ):
        """Provides Custodia context menu entries and emblems for Nautilus."""

        def __init__(self):
            super().__init__()
            self._ipc = _CustodiaIpcClient()

        @staticmethod
        def _extract_local_paths(file_infos):
            paths = []
            for item in file_infos:
                try:
                    if item.get_uri_scheme() != "file":
                        continue
                    location = item.get_location()
                    if location is None:
                        continue
                    local_path = location.get_path()
                    if local_path:
                        paths.append(local_path)
                except Exception:
                    continue
            return paths

        def _build_submenu(self, paths, is_background=False):
            if not paths:
                return []

            ping = self._ipc.get_ping()
            if ping is not None and not ping.get("nautilusEnabled", True):
                return []

            if ping is not None:
                raw_lang = (ping.get("language") or "").lower()
                lang_key = "en" if raw_lang.startswith("en") else "pt"
                statuses_map = self._ipc.get_status_batch(paths)
            else:
                lang_key = _detect_system_lang()
                statuses_map = {}

            text = LABELS[lang_key]
            submenu = Nautilus.Menu()
            suffix = "Bg" if is_background else "File"

            def add_action(item_id, label, action_name):
                item = Nautilus.MenuItem(
                    name=f"Custodia::{suffix}::{item_id}",
                    label=label,
                    tip=label,
                )
                item.connect(
                    "activate",
                    lambda _menu, act=action_name, target=tuple(paths): self._ipc.trigger_action(
                        act, target
                    ),
                )
                submenu.append_item(item)

            if ping is None:
                has_dirs = any(os.path.isdir(p) for p in paths)
                has_files = any(os.path.isfile(p) for p in paths)
                if has_dirs:
                    add_action("AddFolderOffline", text["add_folder"], "add_folder")
                if has_files:
                    add_action("UploadOffline", text["upload_file"], "upload")
                add_action("OpenAppOffline", text["open_app"], "show_in_app")
            else:
                statuses = [statuses_map.get(p) for p in paths if statuses_map.get(p)]
                synced_items = [s for s in statuses if s.get("canSyncNow")]

                if synced_items:
                    add_action("SyncNow", text["sync_now"], "sync")
                    if len(paths) == 1 and synced_items[0].get("canOpenDrive"):
                        add_action("OpenDrive", text["open_drive"], "open_drive")
                    if len(paths) == 1 and synced_items[0].get("canCopyLink"):
                        add_action("CopyLink", text["copy_link"], "copy_link")
                    if all(s.get("canTogglePause") for s in synced_items):
                        all_paused = all(s.get("isPaused") for s in synced_items)
                        pause_label = (
                            text["resume_sync"] if all_paused else text["pause_sync"]
                        )
                        add_action("TogglePause", pause_label, "toggle_pause")
                    add_action("ShowInApp", text["show_in_app"], "show_in_app")
                else:
                    can_add = any(s.get("canAddFolder") for s in statuses) or any(
                        os.path.isdir(p) for p in paths
                    )
                    can_upload = any(s.get("canUpload") for s in statuses) or any(
                        os.path.isfile(p) for p in paths
                    )
                    if can_add:
                        add_action("AddFolder", text["add_folder"], "add_folder")
                    if can_upload:
                        add_action("UploadFile", text["upload_file"], "upload")
                    add_action("ShowInApp", text["show_in_app"], "show_in_app")

            root_item = Nautilus.MenuItem(
                name=f"Custodia::{suffix}::Root",
                label="Custódia",
                tip=text["root_tip"],
                icon="custodia",
            )
            root_item.set_submenu(submenu)
            return [root_item]

        def get_file_items(self, *args):
            files = args[-1] if args else []
            paths = self._extract_local_paths(files)
            return self._build_submenu(paths, is_background=False)

        def get_background_items(self, *args):
            folder = args[-1] if args else None
            if folder is None:
                return []
            paths = self._extract_local_paths([folder])
            return self._build_submenu(paths, is_background=True)

        def update_file_info(self, file_info):
            op_complete = (
                getattr(Nautilus.OperationResult, "COMPLETE", 0)
                if hasattr(Nautilus, "OperationResult")
                else 0
            )
            try:
                if file_info.get_uri_scheme() != "file":
                    return op_complete
                ping = self._ipc.get_ping()
                if ping is None or not ping.get("nautilusEnabled", True):
                    return op_complete

                location = file_info.get_location()
                if location is None:
                    return op_complete
                local_path = location.get_path()
                if not local_path:
                    return op_complete

                status = self._ipc.get_status(local_path)
                if status:
                    emblem = status.get("emblem")
                    if emblem:
                        file_info.add_emblem(emblem)
            except Exception:
                pass
            return op_complete
