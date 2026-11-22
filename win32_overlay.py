"""Win32 topmost, toolwindow, click-through, and GetAsyncKeyState hotkey helpers for Windows."""

from __future__ import annotations

import ctypes
from ctypes import wintypes
import tkinter as tk
from typing import Dict, List, Tuple

user32 = ctypes.windll.user32

# Explicit 64-bit safe ctypes signatures
user32.GetAncestor.argtypes = [wintypes.HWND, wintypes.UINT]
user32.GetAncestor.restype = wintypes.HWND

user32.SetWindowPos.argtypes = [
    wintypes.HWND,
    wintypes.HWND,
    ctypes.c_int,
    ctypes.c_int,
    ctypes.c_int,
    ctypes.c_int,
    wintypes.UINT,
]
user32.SetWindowPos.restype = wintypes.BOOL

user32.GetWindowLongW.argtypes = [wintypes.HWND, ctypes.c_int]
user32.GetWindowLongW.restype = ctypes.c_long

user32.SetWindowLongW.argtypes = [wintypes.HWND, ctypes.c_int, ctypes.c_long]
user32.SetWindowLongW.restype = ctypes.c_long

user32.GetAsyncKeyState.argtypes = [ctypes.c_int]
user32.GetAsyncKeyState.restype = ctypes.c_short

user32.GetWindow.argtypes = [wintypes.HWND, wintypes.UINT]
user32.GetWindow.restype = wintypes.HWND

GA_ROOT = 2
HWND_TOPMOST = wintypes.HWND(-1)
HWND_NOTOPMOST = wintypes.HWND(-2)

SWP_NOSIZE = 0x0001
SWP_NOMOVE = 0x0002
SWP_NOACTIVATE = 0x0010
SWP_SHOWWINDOW = 0x0040
SWP_FRAMECHANGED = 0x0020

GWL_EXSTYLE = -20
WS_EX_TRANSPARENT = 0x00000020
WS_EX_TOOLWINDOW = 0x00000080
WS_EX_TOPMOST = 0x00000008
WS_EX_LAYERED = 0x00080000

# Virtual-Key map for non-conflicting LoL overlay hotkeys
VK_MAP: Dict[str, Tuple[int, ...]] = {
    "F8": (0x77,),          # VK_F8 (unbound in LoL)
    "Insert": (0x2D,),      # VK_INSERT
    "F10": (0x79,),         # VK_F10
    "Alt+M": (0x12, 0x4D),  # VK_MENU + 'M'
    "Ctrl+Shift+O": (0x11, 0x10, 0x4F),  # VK_CONTROL + VK_SHIFT + 'O'
    "F7": (0x76,),          # VK_F7 (Click-through toggle)
}

AVAILABLE_HOTKEYS: List[str] = ["F8", "Insert", "F10", "Alt+M", "Ctrl+Shift+O"]


def get_root_hwnd(widget: tk.Misc) -> int:
    widget.update_idletasks()
    wid = int(widget.winfo_id())
    root = user32.GetAncestor(wintypes.HWND(wid), GA_ROOT)
    return int(root) if root else wid


def apply_overlay_styles(widget: tk.Misc, topmost: bool = True, click_through: bool = False) -> None:
    """Apply WS_EX_TOOLWINDOW (+ optional WS_EX_TRANSPARENT) and assert HWND_TOPMOST."""
    hwnd = get_root_hwnd(widget)
    ex_style = user32.GetWindowLongW(wintypes.HWND(hwnd), GWL_EXSTYLE)
    ex_style |= WS_EX_TOOLWINDOW | WS_EX_LAYERED
    if topmost:
        ex_style |= WS_EX_TOPMOST
    else:
        ex_style &= ~WS_EX_TOPMOST

    if click_through:
        ex_style |= WS_EX_TRANSPARENT
    else:
        ex_style &= ~WS_EX_TRANSPARENT

    user32.SetWindowLongW(wintypes.HWND(hwnd), GWL_EXSTYLE, ex_style)
    enforce_topmost(widget, topmost=topmost, show=False)


def enforce_topmost(widget: tk.Misc, topmost: bool = True, show: bool = False) -> None:
    """Re-assert Win32 Z-order above borderless game windows without stealing focus."""
    hwnd = get_root_hwnd(widget)
    flags = SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE
    if show:
        flags |= SWP_SHOWWINDOW
    target = HWND_TOPMOST if topmost else HWND_NOTOPMOST
    user32.SetWindowPos(wintypes.HWND(hwnd), target, 0, 0, 0, 0, flags)


def ensure_topmost_if_needed(widget: tk.Misc) -> None:
    """Only call SetWindowPos if the overlay lost topmost or slipped behind another topmost window."""
    hwnd = get_root_hwnd(widget)
    ex_style = user32.GetWindowLongW(wintypes.HWND(hwnd), GWL_EXSTYLE)
    if (ex_style & WS_EX_TOPMOST) == 0:
        enforce_topmost(widget, topmost=True, show=False)
        return
    # GW_HWNDPREV == 3; if previous window exists and is also topmost, re-raise once
    prev_hwnd = user32.GetWindow(wintypes.HWND(hwnd), 3)
    if prev_hwnd:
        prev_ex = user32.GetWindowLongW(prev_hwnd, GWL_EXSTYLE)
        if (prev_ex & WS_EX_TOPMOST) != 0:
            enforce_topmost(widget, topmost=True, show=False)


def set_below_normal_priority() -> None:
    """Lower overlay process CPU priority so League of Legends always gets first CPU slice."""
    try:
        kernel32 = ctypes.windll.kernel32
        BELOW_NORMAL_PRIORITY_CLASS = 0x00004000
        handle = kernel32.GetCurrentProcess()
        kernel32.SetPriorityClass(handle, BELOW_NORMAL_PRIORITY_CLASS)
    except Exception:
        pass


class HotkeyPoller:
    """Edge-triggered GetAsyncKeyState poller (works over games without low-level hooks)."""

    def __init__(self) -> None:
        self._was_down: Dict[str, bool] = {}

    def check_triggered(self, hotkey_name: str) -> bool:
        vks = VK_MAP.get(hotkey_name)
        if not vks:
            return False
        is_down = all((user32.GetAsyncKeyState(vk) & 0x8000) != 0 for vk in vks)
        prev = self._was_down.get(hotkey_name, False)
        self._was_down[hotkey_name] = is_down
        return is_down and not prev
