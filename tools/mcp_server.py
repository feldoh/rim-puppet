# /// script
# requires-python = ">=3.10"
# dependencies = [
#   "mcp[cli]>=1.0",
#   "httpx>=0.27",
#   "pyautogui>=0.9.54",
#   "pywin32>=308",
#   "Pillow>=11.0.0",
# ]
# ///
"""
rim-puppet MCP server — gives Claude Code native tool access to RimWorld.

Wraps the rim-puppet HTTP API (localhost:19876) as MCP tools so Claude can
query game state and fire actions with structured parameters and responses
instead of parsing bash output.

Configure in ~/.claude/settings.json:
{
  "mcpServers": {
    "rim-puppet": {
      "command": "uv",
      "args": ["--directory", "<RimWorld>/Mods/rim-puppet/tools", "run", "mcp_server.py"]
    }
  }
}
"""

import asyncio
import json
import os
import subprocess
import sys
import tempfile
import time
from pathlib import Path
from typing import Optional

import httpx
from mcp.server.fastmcp import FastMCP

# ===========================================================================
# Config
# ===========================================================================

BASE_URL = os.environ.get("PUPPET_URL", "http://localhost:19876")
RIMWORLD_WINDOW_TITLE = "RimWorld by Ludeon Studios"

mcp = FastMCP(
    "rim-puppet",
    instructions=(
        "RimWorld game state introspection and control. "
        "Use puppet_snapshot to see visible buttons/labels, "
        "puppet_click to click buttons by label, "
        "puppet_windows to see open dialogs. "
        "Prefer puppet_snapshot over puppet_screenshot for figuring out what's on screen."
    ),
)

# ===========================================================================
# HTTP helpers
# ===========================================================================


async def _get(path: str, timeout: float = 5) -> dict:
    async with httpx.AsyncClient() as c:
        r = await c.get(f"{BASE_URL}{path}", timeout=timeout)
        r.raise_for_status()
        return r.json()


async def _post(path: str, body: dict, timeout: float = 5) -> dict:
    async with httpx.AsyncClient() as c:
        r = await c.post(f"{BASE_URL}{path}", json=body, timeout=timeout)
        r.raise_for_status()
        return r.json()


async def _is_alive() -> bool:
    try:
        await _get("/status", timeout=2)
        return True
    except Exception:
        return False


# ===========================================================================
# Desktop helpers (lazy imports)
# ===========================================================================

_desktop_ready = False


def _ensure_desktop():
    global _desktop_ready
    if _desktop_ready:
        return
    import pyautogui
    pyautogui.FAILSAFE = False
    pyautogui.PAUSE = 0.05
    _desktop_ready = True


def _find_window():
    _ensure_desktop()
    import win32gui
    return win32gui.FindWindow(None, RIMWORLD_WINDOW_TITLE)


def _window_rect(hwnd):
    import win32gui
    x0, y0, x1, y1 = win32gui.GetWindowRect(hwnd)
    return x0, y0, x1 - x0, y1 - y0


def _focus():
    import win32con
    import win32gui
    _ensure_desktop()
    hwnd = _find_window()
    if not hwnd:
        return False
    try:
        win32gui.ShowWindow(hwnd, win32con.SW_RESTORE)
        win32gui.SetForegroundWindow(hwnd)
    except Exception:
        pass
    time.sleep(0.3)
    return True


def _grab():
    from PIL import ImageGrab
    _ensure_desktop()
    hwnd = _find_window()
    if hwnd:
        x, y, w, h = _window_rect(hwnd)
        return ImageGrab.grab(bbox=(x, y, x + w, y + h), all_screens=True)
    return ImageGrab.grab(all_screens=True)


# ===========================================================================
# Read-only tools (GET endpoints)
# ===========================================================================


@mcp.tool()
async def puppet_status() -> dict:
    """Check if the rim-puppet server is running inside RimWorld.

    Returns server status including program_state (Entry=main menu, Playing=in game).
    """
    try:
        return await _get("/status")
    except Exception:
        return {"running": False, "error": "Cannot reach rim-puppet server on localhost:19876"}


@mcp.tool()
async def puppet_snapshot() -> dict:
    """Get all visible UI elements from the current RimWorld frame.

    Returns buttons (clickable via puppet_click) and labels (text on screen).
    Use this instead of screenshots to understand what's on screen.
    """
    return await _get("/snapshot")


@mcp.tool()
async def puppet_windows() -> dict:
    """List all open dialog windows in RimWorld.

    Returns window types (e.g. Dialog_Options, Dialog_AddBill) with positions.
    """
    return await _get("/windows")


@mcp.tool()
async def puppet_mods() -> dict:
    """List all loaded mods in the current RimWorld instance."""
    return await _get("/mods")


# ===========================================================================
# Action tools (POST /action)
# ===========================================================================


@mcp.tool()
async def puppet_click(label: str) -> dict:
    """Click a button by its label text.

    The click fires on the next frame the button renders. Use puppet_wait_window
    or puppet_snapshot after clicking to verify the result.

    Args:
        label: Exact button label text (e.g. "Options", "Close", "New colony")
    """
    return await _post("/action", {"type": "click_label", "label": label})


@mcp.tool()
async def puppet_spawn(def_name: str) -> dict:
    """Spawn a ThingDef on the current map near the center.

    Args:
        def_name: The ThingDef defName (e.g. "PS_Factory", "MealSimple")
    """
    return await _post("/action", {"type": "spawn_thing", "def": def_name})


@mcp.tool()
async def puppet_select(def_name: Optional[str] = None, thing_id: Optional[str] = None) -> dict:
    """Select a thing on the current map. Opens its inspect panel.

    Args:
        def_name: Select first thing matching this ThingDef defName
        thing_id: Select by exact ThingID (from puppet_spawn result)
    """
    body = {"type": "select_thing"}
    if def_name:
        body["def"] = def_name
    if thing_id:
        body["thing_id"] = thing_id
    return await _post("/action", body)


@mcp.tool()
async def puppet_god_mode(enable: Optional[bool] = None) -> dict:
    """Toggle or set god mode (build without resources).

    Args:
        enable: True to enable, False to disable, omit to toggle
    """
    body = {"type": "god_mode"}
    if enable is not None:
        body["enable"] = enable
    return await _post("/action", body)


@mcp.tool()
async def puppet_search(text: str) -> dict:
    """Set the search/filter text in the topmost dialog's QuickSearchWidget.

    Useful for filtering recipe lists, item lists, etc.

    Args:
        text: Search text to set (empty string clears the filter)
    """
    return await _post("/action", {"type": "key_press", "text": text})


@mcp.tool()
async def puppet_ideo_report() -> dict:
    """Dump ideology state: all ideos, every faction's primary/minor ideos and leader,
    plus kind/faction/ideo for humanlike pawns on the current map.

    Requires a game in progress. The go-to tool for verifying ideology-related mod behavior.
    """
    return await _post("/action", {"type": "ideo_report"}, timeout=15)


@mcp.tool()
async def puppet_incident(incident: str = "RaidEnemy", faction: Optional[str] = None,
                          points: Optional[float] = None) -> dict:
    """Fire an incident on the current map (e.g. trigger a raid from a specific faction).

    Args:
        incident: IncidentDef defName (default "RaidEnemy")
        faction: FactionDef defName to source the incident from (e.g. "Pirate")
        points: Threat points (omit for storyteller default)
    """
    body = {"type": "incident", "incident": incident}
    if faction:
        body["faction"] = faction
    if points is not None:
        body["points"] = points
    return await _post("/action", body, timeout=30)


@mcp.tool()
async def puppet_inspect(path: str) -> dict:
    """Reflectively read a static member path from any loaded assembly (read-only).

    Walks "Some.Namespace.Type.StaticMember.field.prop"; dictionary keys and list
    indices can appear as path segments (e.g. "Mod.Registry.Entries.SomeKey.Field").
    Dictionaries/lists are expanded up to 100 entries, other values ToString'd.
    Ideal for diagnosing mod state without a rebuild.

    Args:
        path: Dotted static path, e.g. "FactionLoadout.FactionEdit.ActiveFactionEdits"
    """
    return await _post("/action", {"type": "inspect", "path": path}, timeout=15)


@mcp.tool()
async def puppet_save_game(name: str) -> dict:
    """Save the current game to a named save file.

    Args:
        name: Save file name (no extension)
    """
    return await _post("/action", {"type": "save_game", "name": name}, timeout=60)


@mcp.tool()
async def puppet_load_game(name: str) -> dict:
    """Load a saved game by name. Works from the main menu or in game.

    Returns immediately once the load is queued — follow with puppet_wait_state("Playing").

    Args:
        name: Save file name (no extension)
    """
    return await _post("/action", {"type": "load_game", "name": name}, timeout=30)


# ===========================================================================
# User signal tools
# ===========================================================================


@mcp.tool()
async def puppet_request_signal(prompt: str = "Signal when ready", timeout: float = 30) -> dict:
    """Ask the user to point at something in RimWorld and press Ctrl+Shift+P.

    Shows an in-game overlay banner with your prompt text. Blocks until the user
    presses the hotkey or timeout expires. Returns what's under the cursor:
    the thing, map cell, selected objects, and open windows.

    Use this when you can't find a specific thing and need the user to show you.

    Args:
        prompt: Message shown to the user in the overlay (e.g. "Point at the factory")
        timeout: Max seconds to wait (default 30)
    """
    return await _post("/action", {
        "type": "await_signal",
        "prompt": prompt,
        "timeout": int(timeout * 1000)
    }, timeout=timeout + 5)


@mcp.tool()
async def puppet_cancel_signal() -> dict:
    """Cancel a pending signal request and hide the overlay."""
    return await _post("/action", {"type": "cancel_signal"})


# ===========================================================================
# Wait/poll tools
# ===========================================================================


@mcp.tool()
async def puppet_wait_window(type_name: str, timeout: float = 10) -> dict:
    """Wait until a window of the given type opens.

    Args:
        type_name: Window type name (e.g. "Dialog_Options", "Dialog_AddBill")
        timeout: Maximum seconds to wait (default 10)
    """
    deadline = time.time() + timeout
    while time.time() < deadline:
        try:
            data = await _get("/windows")
            for w in data.get("windows", []):
                if w["type"] == type_name:
                    return {"found": True, "window": w}
        except Exception:
            pass
        await asyncio.sleep(0.5)
    return {"found": False, "error": f"Window {type_name!r} did not appear in {timeout}s"}


@mcp.tool()
async def puppet_wait_state(state: str, timeout: float = 60) -> dict:
    """Wait until the game reaches a specific program state.

    Args:
        state: Target state - "Entry" (main menu), "MapInitializing", or "Playing"
        timeout: Maximum seconds to wait (default 60)
    """
    deadline = time.time() + timeout
    while time.time() < deadline:
        try:
            data = await _get("/status")
            if data.get("program_state") == state:
                return data
        except Exception:
            pass
        await asyncio.sleep(1)
    return {"error": f"Game did not reach state {state!r} in {timeout}s"}


@mcp.tool()
async def puppet_find_button(text: str) -> dict:
    """Search the current frame's snapshot for buttons containing the given text.

    Args:
        text: Text to search for in button labels (substring match)
    """
    snap = await _get("/snapshot")
    matches = [b for b in snap.get("buttons", []) if text in b.get("label", "")]
    return {"found": len(matches) > 0, "count": len(matches), "buttons": matches}


# ===========================================================================
# Desktop tools
# ===========================================================================


@mcp.tool()
async def puppet_screenshot(scale: float = 0.5) -> str:
    """Take a screenshot of the RimWorld window.

    Only use this for visual verification — prefer puppet_snapshot for
    understanding what's on screen.

    Args:
        scale: Scale factor (0.5 = half resolution, 1.0 = full)

    Returns:
        Path to the saved screenshot PNG file
    """
    from PIL import Image
    img = _grab()
    if scale != 1.0:
        w, h = img.size
        img = img.resize((int(w * scale), int(h * scale)), Image.LANCZOS)
    path = os.path.join(tempfile.gettempdir(), f"rw_mcp_{int(time.time() * 1000)}.png")
    img.save(path)
    return path


@mcp.tool()
async def puppet_launch() -> str:
    """Launch RimWorld if it's not already running."""
    here = Path(__file__).resolve().parent
    candidate = here.parent.parent.parent / "RimWorldWin64.exe"
    exe = os.environ.get("RIMWORLD_EXE") or (str(candidate) if candidate.exists() else None)
    if not exe:
        return "ERROR: Cannot find RimWorldWin64.exe. Set RIMWORLD_EXE env var."
    subprocess.Popen([exe, "-popupwindow"], creationflags=subprocess.DETACHED_PROCESS)
    return f"Launched: {exe}"


def _window_origin() -> tuple[int, int]:
    """Top-left of the RimWorld window in desktop coordinates. (0,0) if not found.

    Can be negative on multi-monitor setups (game on a monitor left of primary).
    """
    hwnd = _find_window()
    if hwnd:
        import win32gui
        x0, y0, _, _ = win32gui.GetWindowRect(hwnd)
        return x0, y0
    return 0, 0


def _click_desktop(x: int, y: int):
    """Reliable click at desktop coords via ctypes — pyautogui mishandles negative coords."""
    import ctypes
    _focus()
    ctypes.windll.user32.SetCursorPos(int(x), int(y))
    time.sleep(0.15)
    ctypes.windll.user32.mouse_event(0x0002, 0, 0, 0, 0)  # LEFTDOWN
    time.sleep(0.05)
    ctypes.windll.user32.mouse_event(0x0004, 0, 0, 0, 0)  # LEFTUP


@mcp.tool()
async def puppet_window_rect() -> dict:
    """Get the RimWorld window rectangle in desktop coordinates.

    On multi-monitor setups the origin can be NEGATIVE (game on a monitor left of
    the primary). Screenshot pixels are window-relative: desktop = origin + pixel.
    puppet_click_xy already does this conversion for you.
    """
    hwnd = _find_window()
    if not hwnd:
        return {"found": False, "error": "RimWorld window not found"}
    import win32gui
    x0, y0, x1, y1 = win32gui.GetWindowRect(hwnd)
    return {"found": True, "left": x0, "top": y0, "right": x1, "bottom": y1,
            "width": x1 - x0, "height": y1 - y0}


@mcp.tool()
async def puppet_key(name: str) -> str:
    """Press a keyboard key in the RimWorld window.

    Args:
        name: Key name (e.g. "escape", "return", "space", "f5", "tab")
    """
    import pyautogui
    _focus()
    pyautogui.press(name)
    return f"Pressed: {name}"


@mcp.tool()
async def puppet_click_xy(x: int, y: int, window_relative: bool = True) -> str:
    """Click at coordinates (fallback when no button label is available).

    Coordinates are WINDOW-RELATIVE by default — i.e. pixel positions as seen in a
    puppet_screenshot (multiplied back up if the screenshot was scaled). The window's
    desktop origin is added automatically, which matters on multi-monitor setups where
    the game window can start at a negative desktop X. Pass window_relative=False only
    if you already have absolute desktop coordinates.

    Args:
        x: X coordinate (window-relative by default)
        y: Y coordinate (window-relative by default)
        window_relative: Convert from window to desktop coords (default True)
    """
    dx, dy = (x, y)
    if window_relative:
        ox, oy = _window_origin()
        dx, dy = x + ox, y + oy
    _click_desktop(dx, dy)
    return f"Clicked: window ({x}, {y}) -> desktop ({dx}, {dy})"


# ===========================================================================
# Entry point
# ===========================================================================

if __name__ == "__main__":
    mcp.run(transport="stdio")
