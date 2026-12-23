"""Native Windows implementations of Skydive's desktop contracts."""

import asyncio
import ctypes
from ctypes import wintypes
from io import BytesIO
import os
from pathlib import Path
import shlex
import time
from urllib.parse import urlencode, urlsplit

from PIL import ImageGrab

from skydive.hypr.apps import AppEntry, AppIndex, normalize
from skydive.protocol import DesktopSnapshot, ExecutionResult, MonitorInfo, WindowInfo
from skydive.vision.capture import CapturedFrame, _encode


user = ctypes.WinDLL("user32", use_last_error=True)
user.GetForegroundWindow.restype = wintypes.HWND
WNDPROC = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
MONPROC = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HMONITOR, wintypes.HDC, ctypes.POINTER(wintypes.RECT), wintypes.LPARAM)


class WindowsApps(AppIndex):
    def scan(self):
        self.entries.clear()
        self.names.clear()
        targets = {"Notepad": "notepad.exe", "Calculator": "ms-calculator:", "File Explorer": "explorer.exe",
                   "Settings": "ms-settings:", "Task Manager": "taskmgr.exe"}
        for variable in ("APPDATA", "PROGRAMDATA"):
            if base := os.environ.get(variable):
                for path in sorted((Path(base) / "Microsoft/Windows/Start Menu/Programs").rglob("*.lnk")):
                    targets.setdefault(path.stem, str(path))
        for name, target in targets.items():
            key = normalize(name)
            entry = AppEntry(key, name, (target,), Path(target).stem)
            self.entries[key] = entry
            self.names[key] = entry
        for alias, key in {"files": "file explorer", "explorer": "file explorer", "calc": "calculator"}.items():
            self.names[alias] = self.entries[key]


class WindowsDesktop:
    async def start(self):
        user.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))

    async def stop(self):
        pass

    @staticmethod
    def monitors():
        rows = []

        @MONPROC
        def visit(handle, dc, rect, data):
            r = rect.contents
            rows.append(MonitorInfo(len(rows), str(handle), r.left, r.top, r.right-r.left,
                                    r.bottom-r.top, 1, r.left <= 0 < r.right and r.top <= 0 < r.bottom))
            return True

        if not user.EnumDisplayMonitors(None, None, visit, 0):
            raise ctypes.WinError(ctypes.get_last_error())
        return tuple(rows)

    async def snapshot(self):
        active = user.GetForegroundWindow()
        windows = []

        @WNDPROC
        def visit(hwnd, data):
            if not user.IsWindowVisible(wintypes.HWND(hwnd)):
                return True
            title = ctypes.create_unicode_buffer(512)
            if not user.GetWindowTextW(wintypes.HWND(hwnd), title, len(title)):
                return True
            rect = wintypes.RECT()
            if user.GetWindowRect(wintypes.HWND(hwnd), ctypes.byref(rect)):
                pid = wintypes.DWORD()
                user.GetWindowThreadProcessId(wintypes.HWND(hwnd), ctypes.byref(pid))
                cls = ctypes.create_unicode_buffer(256)
                user.GetClassNameW(wintypes.HWND(hwnd), cls, len(cls))
                windows.append(WindowInfo(hex(hwnd), cls.value, title.value, 1, rect.left, rect.top,
                                          rect.right-rect.left, rect.bottom-rect.top, pid=pid.value))
            return True

        user.EnumWindows(visit, 0)
        return DesktopSnapshot(1, hex(active) if active else None, self.monitors(), tuple(windows))

    async def focus_address(self, address):
        handle = wintypes.HWND(int(address, 16))
        if user.IsIconic(handle):
            user.ShowWindow(handle, 9)
        if not user.SetForegroundWindow(handle):
            raise RuntimeError("Windows refused to focus that window")

    async def workspace(self, number):
        if number != 1:
            raise RuntimeError("Numbered workspaces are unavailable on Windows")

    async def launch_exec(self, command, workspace=None):
        args = shlex.split(command)
        if len(args) != 1:
            raise RuntimeError("Expected one installed application")
        os.startfile(args[0])

    async def dispatch_action(self, dispatcher, args=""):
        handle = wintypes.HWND(user.GetForegroundWindow())
        if not handle:
            raise RuntimeError("No active window")
        if dispatcher == "killactive":
            user.PostMessageW(handle, 0x0010, 0, 0)
        elif dispatcher == "fullscreen":
            user.ShowWindow(handle, 9 if user.IsZoomed(handle) else 3)
        elif dispatcher == "workspace":
            await self.workspace(int(args))
        else:
            raise RuntimeError(f"Unsupported desktop action on Windows: {dispatcher}")
        return "ok"


class WindowsCapture:
    def __init__(self):
        self._last = None

    @staticmethod
    def _capture(x, y, width, height, limit):
        start = time.perf_counter()
        with ImageGrab.grab(bbox=(x, y, x+width, y+height), all_screens=True) as source:
            ppm = BytesIO()
            source.convert("RGB").save(ppm, "PPM")
        captured = time.perf_counter()
        jpeg, w, h, digest = _encode(ppm.getvalue(), limit)
        return CapturedFrame(jpeg, w, h, x, y, width, height,
                             (captured-start)*1000, (time.perf_counter()-captured)*1000, digest, True)

    async def grab(self, monitor=None, max_width=960):
        from dataclasses import replace

        monitor = monitor or next(m for m in WindowsDesktop.monitors() if m.focused)
        frame = await asyncio.to_thread(self._capture, monitor.x, monitor.y, monitor.phys_width,
                                        monitor.phys_height, max_width)
        changed = self._last != frame.frame_hash
        self._last = frame.frame_hash
        return replace(frame, changed=changed)

    async def grab_crop(self, monitor, x, y, width, height):
        monitor = monitor or next(m for m in WindowsDesktop.monitors() if m.focused)
        right = min(x+width, monitor.x+monitor.phys_width)
        bottom = min(y+height, monitor.y+monitor.phys_height)
        x, y = max(x, monitor.x), max(y, monitor.y)
        if right <= x or bottom <= y:
            raise ValueError("Crop must overlap the selected monitor")
        return await asyncio.to_thread(self._capture, x, y, right-x, bottom-y, None)


class _Keyboard(ctypes.Structure):
    _fields_ = [("vk", wintypes.WORD), ("scan", wintypes.WORD), ("flags", wintypes.DWORD),
                ("time", wintypes.DWORD), ("extra", ctypes.c_size_t)]


class _Mouse(ctypes.Structure):
    _fields_ = [("x", wintypes.LONG), ("y", wintypes.LONG), ("data", wintypes.DWORD),
                ("flags", wintypes.DWORD), ("time", wintypes.DWORD), ("extra", ctypes.c_size_t)]


class _InputData(ctypes.Union):
    _fields_ = [("keyboard", _Keyboard), ("mouse", _Mouse)]


class _Input(ctypes.Structure):
    _fields_ = [("kind", wintypes.DWORD), ("data", _InputData)]


class WindowsInput:
    async def connect(self):
        pass

    async def release_all(self):
        pass

    @staticmethod
    def _send(*events):
        array = (_Input * len(events))(*events)
        if user.SendInput(len(events), array, ctypes.sizeof(_Input)) != len(events):
            raise RuntimeError("Windows blocked desktop input")

    @staticmethod
    def _key(vk, *, scan=0, flags=0):
        return _Input(1, _InputData(keyboard=_Keyboard(vk, scan, flags, 0, 0)))

    @staticmethod
    def _mouse(flags, data=0):
        return _Input(0, _InputData(mouse=_Mouse(0, 0, data, flags, 0, 0)))

    async def move(self, x, y):
        if not user.SetCursorPos(round(x), round(y)):
            raise ctypes.WinError(ctypes.get_last_error())

    async def click(self, x, y, button="left", count=1):
        await self.move(x, y)
        down, up = {"left": (2, 4), "right": (8, 16), "middle": (32, 64)}[button]
        self._send(*([self._mouse(down), self._mouse(up)] * count))

    async def drag(self, x, y, end_x, end_y):
        await self.move(x, y)
        self._send(self._mouse(2))
        try:
            for step in range(1, 11):
                await self.move(x+(end_x-x)*step/10, y+(end_y-y)*step/10)
                await asyncio.sleep(0.018)
        finally:
            self._send(self._mouse(4))

    async def scroll(self, dy, x=None, y=None):
        if x is not None and y is not None:
            await self.move(x, y)
        if dy:
            detents = max(1, min(20, round(abs(dy)/120)))
            self._send(self._mouse(0x800, -120*detents if dy > 0 else 120*detents))

    async def type_text(self, text):
        raw = text.encode("utf-16-le")
        events = []
        for i in range(0, len(raw), 2):
            unit = int.from_bytes(raw[i:i+2], "little")
            events.extend((self._key(0, scan=unit, flags=4), self._key(0, scan=unit, flags=6)))
        if events:
            self._send(*events)

    async def key_combo(self, combo):
        names = {"CTRL": 0x11, "CONTROL": 0x11, "ALT": 0x12, "SHIFT": 0x10, "WIN": 0x5B,
                 "SUPER": 0x5B, "ENTER": 0x0D, "RETURN": 0x0D, "ESC": 0x1B, "ESCAPE": 0x1B,
                 "BACKSPACE": 8, "TAB": 9, "SPACE": 32, "DELETE": 0x2E, "UP": 0x26, "DOWN": 0x28,
                 "LEFT": 0x25, "RIGHT": 0x27, "HOME": 0x24, "END": 0x23, "PAGEUP": 0x21, "PAGEDOWN": 0x22}
        keys = []
        for token in combo.upper().split("+"):
            if token in names:
                keys.append(names[token])
            elif len(token) == 1 and token.isascii() and token.isalnum():
                keys.append(ord(token))
            elif token.startswith("F") and token[1:].isdigit() and 1 <= int(token[1:]) <= 24:
                keys.append(0x6F + int(token[1:]))
            else:
                raise ValueError(f"Unsupported Windows key: {token}")
        self.press(*keys)

    def press(self, *keys):
        self._send(*(self._key(key) for key in keys), *(self._key(key, flags=2) for key in reversed(keys)))


class WindowsActions:
    def __init__(self, desktop, apps, desktop_input):
        self.desktop, self.apps, self.input = desktop, apps, desktop_input

    async def open_zen(self, url, workspace=None):
        parsed = urlsplit(url)
        if parsed.scheme not in {"http", "https"} or not parsed.hostname:
            raise ValueError("Expected an HTTP(S) URL")
        os.startfile(url)
        return "Opened in the default browser"

    async def focus_launched(self, app, workspace):
        # Windows launches registered apps with their own activation behavior.
        return None

    async def execute(self, action):
        start = time.perf_counter()
        name, args = action.action, action.args
        try:
            if name in ("app.open", "app.focus"):
                entry = self.apps.resolve(args["app"])
                if not entry:
                    raise ValueError(f"Application not found: {args['app']}")
                await self.desktop.workspace(args.get("workspace", 1))
                snapshot = await self.desktop.snapshot()
                window = next((w for w in snapshot.windows if normalize(w.title).startswith(normalize(entry.name))), None)
                if window:
                    await self.desktop.focus_address(window.address)
                else:
                    os.startfile(entry.argv[0])
                summary = f"{'Focused' if window else 'Opened'} {entry.name}"
            elif name in ("web.open", "web.search"):
                url = args["url"] if name == "web.open" else "https://www.google.com/search?" + urlencode({"q": args["query"]})
                summary = await self.open_zen(url)
            elif name in ("window.close", "window.fullscreen", "workspace.switch"):
                dispatcher = {"window.close": "killactive", "window.fullscreen": "fullscreen",
                              "workspace.switch": "workspace"}[name]
                summary = await self.desktop.dispatch_action(dispatcher, args.get("workspace", ""))
            elif name in ("audio.mute", "audio.adjust", "media.play_pause", "media.next", "media.prev"):
                audio = {"media.play_pause": 0xB3, "media.next": 0xB0, "media.prev": 0xB1}
                if name in audio:
                    self.input.press(audio[name])
                else:
                    if name == "audio.mute" and args.get("state", "toggle") == "toggle":
                        self.input.press(0xAD)
                    elif name == "audio.adjust" and "delta" in args:
                        delta = int(args["delta"])
                        for _ in range(max(1, min(50, round(abs(delta)/2)))) if delta else ():
                            self.input.press(0xAF if delta > 0 else 0xAE)
                    else:
                        raise RuntimeError("Use a relative volume change or toggle mute on Windows")
                summary = name
            elif name in ("keyboard.copy", "keyboard.paste"):
                await self.input.key_combo("CTRL+C" if name == "keyboard.copy" else "CTRL+V")
                summary = name
            else:
                raise RuntimeError(f"{name} is unavailable on Windows")
            return ExecutionResult(True, summary, "local", (time.perf_counter()-start)*1000, action.raw_transcript)
        except (RuntimeError, OSError, ValueError) as exc:
            return ExecutionResult(False, str(exc), "local", (time.perf_counter()-start)*1000, action.raw_transcript)
