# /// script
# requires-python = ">=3.9"
# dependencies = [
#   "pyautogui>=0.9.54",
#   "mss>=9.0.1",
#   "psutil>=5.9.0",
#   "pywin32>=308",
#   "Pillow>=11.0.0",
# ]
# ///
"""
puppet.py -- RimWorld mod testing CLI.

Unified tool for game-state introspection (via the rim-puppet HTTP server)
and desktop automation (screenshots, clicks, key presses).

Usage: uv run tools/puppet.py <command> [args]

Puppet commands (HTTP, no heavy deps):
  status                          Check if puppet server is running
  snapshot                        Print current UI snapshot (buttons + labels)
  windows                         Print open window list
  mods                            Print loaded mod list
  click-label <text>              Click button by label (fires next frame)
  find-button <text>              Search snapshot; exit 1 if not found
  wait-window <TypeName>          Block until window of that type opens
  wait-no-window <TypeName>       Block until window of that type closes
  wait-state <state>              Block until program_state matches
  god-mode [--on|--off]           Toggle or set god mode
  spawn-thing <DefName>           Spawn a ThingDef on the map
  select-thing --def|--thing-id   Select a thing on the map

Desktop commands (requires pyautogui/PIL/win32gui):
  launch                          Start RimWorld
  screenshot [--scale F]          Capture window, print path
  peek x0 y0 x1 y1 [--zoom N]    Crop region, print path
  focus                           Bring RimWorld window to foreground
  click <x> <y>                   Left-click at screen coords
  rclick / dclick / move          Right/double click, move mouse
  key <name>                      Press key (escape, return, space, f5...)
  type <text>                     Type a string
  scroll <x> <y> <up|down> [amt] Scroll wheel
  wait-window-desktop [--timeout] Wait for RimWorld window (no HTTP)
  wait-load [--timeout N]         Wait for loading to finish (screen stable)
  window-info                     Print window JSON

Test runner:
  run-test --file path | --code   Execute test with all helpers injected
  run-script --file | --code      Execute pixel-analysis script
"""

import argparse
import json
import os
import sys
import tempfile
import time
import traceback
import urllib.error
import urllib.request
from pathlib import Path

# ===========================================================================
# Config
# ===========================================================================

BASE_URL = "http://localhost:19876"
RIMWORLD_WINDOW_TITLE = "RimWorld by Ludeon Studios"


def _find_rimworld_exe():
    """Auto-detect the RimWorld executable."""
    env = os.environ.get("RIMWORLD_EXE")
    if env:
        return env
    # Infer from mod folder: tools/puppet.py -> ../../.. = RimWorld dir
    here = Path(__file__).resolve().parent
    candidate = here.parent.parent.parent / "RimWorldWin64.exe"
    if candidate.exists():
        return str(candidate)
    # Common Steam library paths
    for steam in [
        Path(r"C:\Program Files (x86)\Steam\steamapps\common\RimWorld"),
        Path(r"C:\Program Files\Steam\steamapps\common\RimWorld"),
        Path(r"D:\SteamLibrary\steamapps\common\RimWorld"),
        Path(r"E:\SteamLibrary\steamapps\common\RimWorld"),
    ]:
        exe = steam / "RimWorldWin64.exe"
        if exe.exists():
            return str(exe)
    return None  # caller handles missing exe


_RIMWORLD_EXE = None  # lazy


def _get_rimworld_exe():
    global _RIMWORLD_EXE
    if _RIMWORLD_EXE is None:
        _RIMWORLD_EXE = _find_rimworld_exe()
    if _RIMWORLD_EXE is None:
        print("ERROR: Cannot find RimWorldWin64.exe. Set RIMWORLD_EXE env var.", file=sys.stderr)
        sys.exit(1)
    return _RIMWORLD_EXE


# ===========================================================================
# HTTP helpers (stdlib only -- no heavy deps needed)
# ===========================================================================

def _get(path, timeout=5):
    with urllib.request.urlopen(BASE_URL + path, timeout=timeout) as r:
        return json.loads(r.read().decode())


def _post(path, body, timeout=5):
    data = json.dumps(body).encode()
    req = urllib.request.Request(
        BASE_URL + path, data=data,
        headers={"Content-Type": "application/json"}
    )
    with urllib.request.urlopen(req, timeout=timeout) as r:
        return json.loads(r.read().decode())


def _is_running():
    try:
        _get("/status", timeout=2)
        return True
    except Exception:
        return False


# ===========================================================================
# Desktop helpers (lazy-imported)
# ===========================================================================

_pyautogui = None
_win32gui = None
_win32con = None
_ImageGrab = None
_Image = None
_ImageChops = None


def _ensure_desktop():
    """Lazy-import heavy desktop deps on first use."""
    global _pyautogui, _win32gui, _win32con, _ImageGrab, _Image, _ImageChops
    if _pyautogui is not None:
        return
    import pyautogui
    import win32con
    import win32gui
    from PIL import Image, ImageChops, ImageGrab

    pyautogui.FAILSAFE = False
    pyautogui.PAUSE = 0.05

    _pyautogui = pyautogui
    _win32gui = win32gui
    _win32con = win32con
    _ImageGrab = ImageGrab
    _Image = Image
    _ImageChops = ImageChops


def _find_window():
    _ensure_desktop()
    return _win32gui.FindWindow(None, RIMWORLD_WINDOW_TITLE)


def _window_rect(hwnd):
    _ensure_desktop()
    x0, y0, x1, y1 = _win32gui.GetWindowRect(hwnd)
    return x0, y0, x1 - x0, y1 - y0


def _focus_rimworld():
    _ensure_desktop()
    hwnd = _find_window()
    if not hwnd:
        print("WARN: RimWorld window not found -- skipping focus", file=sys.stderr)
        return False
    try:
        _win32gui.ShowWindow(hwnd, _win32con.SW_RESTORE)
        _win32gui.SetForegroundWindow(hwnd)
    except Exception as e:
        print(f"WARN: Could not focus window: {e}", file=sys.stderr)
    time.sleep(0.3)
    return True


def _grab_image():
    _ensure_desktop()
    hwnd = _find_window()
    if hwnd:
        x, y, w, h = _window_rect(hwnd)
        return _ImageGrab.grab(bbox=(x, y, x + w, y + h), all_screens=True)
    return _ImageGrab.grab(all_screens=True)


def _save_image(img, prefix="rw"):
    path = os.path.join(tempfile.gettempdir(), f"{prefix}_{int(time.time() * 1000)}.png")
    img.save(path)
    return path


# ===========================================================================
# Puppet commands (HTTP-based, lightweight)
# ===========================================================================

def cmd_status(_args):
    try:
        data = _get("/status")
        print(json.dumps(data))
    except Exception:
        print(json.dumps({"running": False}))


def cmd_snapshot(_args):
    print(json.dumps(_get("/snapshot"), indent=2))


def cmd_windows(_args):
    print(json.dumps(_get("/windows"), indent=2))


def cmd_mods(_args):
    print(json.dumps(_get("/mods"), indent=2))


def cmd_click_label(args):
    result = _post("/action", {"type": "click_label", "label": args.label})
    print(json.dumps(result))
    if not result.get("ok", False):
        sys.exit(1)


def cmd_request_signal(args):
    timeout_ms = int(args.timeout * 1000)
    result = _post("/action", {
        "type": "await_signal",
        "prompt": args.prompt,
        "timeout": timeout_ms
    }, timeout=args.timeout + 5)
    print(json.dumps(result, indent=2))
    if not result.get("ok", False):
        sys.exit(1)


def cmd_find_button(args):
    snap = _get("/snapshot")
    matches = [b for b in snap.get("buttons", []) if args.text in b.get("label", "")]
    if not matches:
        print(json.dumps({"found": False, "text": args.text}))
        sys.exit(1)
    print(json.dumps({"found": True, "buttons": matches}))


def cmd_wait_window_puppet(args):
    deadline = time.time() + args.timeout
    while time.time() < deadline:
        try:
            data = _get("/windows")
            for w in data.get("windows", []):
                if w["type"] == args.type_name:
                    print(json.dumps({"found": True, "window": w}))
                    return
        except Exception as e:
            print(f"[wait-window] error: {e}", file=sys.stderr)
        remaining = deadline - time.time()
        print(f"[wait-window] waiting for {args.type_name}... ({remaining:.0f}s left)", file=sys.stderr)
        time.sleep(0.5)
    print(f"ERROR: timed out waiting for window {args.type_name!r}", file=sys.stderr)
    sys.exit(1)


def cmd_wait_no_window(args):
    deadline = time.time() + args.timeout
    while time.time() < deadline:
        try:
            data = _get("/windows")
            types = {w["type"] for w in data.get("windows", [])}
            if args.type_name not in types:
                print(json.dumps({"gone": True}))
                return
        except Exception as e:
            print(f"[wait-no-window] error: {e}", file=sys.stderr)
        time.sleep(0.5)
    print(f"ERROR: timed out waiting for {args.type_name!r} to close", file=sys.stderr)
    sys.exit(1)


def cmd_wait_state(args):
    deadline = time.time() + args.timeout
    while time.time() < deadline:
        try:
            data = _get("/status")
            if data.get("program_state") == args.state:
                print(json.dumps(data))
                return
        except Exception as e:
            print(f"[wait-state] error: {e}", file=sys.stderr)
        time.sleep(1)
    print(f"ERROR: timed out waiting for state {args.state!r}", file=sys.stderr)
    sys.exit(1)


def cmd_god_mode(args):
    body = {"type": "god_mode"}
    if args.enable is not None:
        body["enable"] = args.enable
    print(json.dumps(_post("/action", body), indent=2))


def cmd_spawn_thing(args):
    result = _post("/action", {"type": "spawn_thing", "def": args.def_name})
    print(json.dumps(result, indent=2))
    if not result.get("ok", False):
        sys.exit(1)


def cmd_select_thing(args):
    body = {"type": "select_thing"}
    if args.def_name:
        body["def"] = args.def_name
    if args.thing_id:
        body["thing_id"] = args.thing_id
    result = _post("/action", body)
    print(json.dumps(result, indent=2))
    if not result.get("ok", False):
        sys.exit(1)


# ===========================================================================
# Desktop commands (require pyautogui/PIL/win32gui)
# ===========================================================================

def cmd_launch(_args):
    import subprocess
    exe = _get_rimworld_exe()
    subprocess.Popen([exe, "-popupwindow"], creationflags=subprocess.DETACHED_PROCESS)
    print(f"Launched: {exe}")


def cmd_screenshot(args):
    img = _grab_image()
    if getattr(args, "scale", 1.0) != 1.0:
        w, h = img.size
        img = img.resize((int(w * args.scale), int(h * args.scale)), _Image.LANCZOS)
    out = getattr(args, "output", None) or _save_image(img, "rw_ss")
    if getattr(args, "output", None):
        img.save(out)
    print(out)


def cmd_peek(args):
    img = _grab_image()
    crop = img.crop((args.x0, args.y0, args.x1, args.y1))
    if getattr(args, "zoom", 1) > 1:
        cw, ch = crop.size
        crop = crop.resize((cw * args.zoom, ch * args.zoom), _Image.NEAREST)
    out = getattr(args, "output", None) or _save_image(crop, "rw_peek")
    if getattr(args, "output", None):
        crop.save(out)
    print(out)


def cmd_focus(_args):
    if not _focus_rimworld():
        sys.exit(1)


def cmd_click(args):
    _focus_rimworld()
    _pyautogui.click(args.x, args.y)


def cmd_rclick(args):
    _focus_rimworld()
    _pyautogui.rightClick(args.x, args.y)


def cmd_dclick(args):
    _focus_rimworld()
    _pyautogui.doubleClick(args.x, args.y)


def cmd_move(args):
    _ensure_desktop()
    _pyautogui.moveTo(args.x, args.y)


def cmd_key(args):
    _focus_rimworld()
    _pyautogui.press(args.name)


def cmd_type_text(args):
    _focus_rimworld()
    _pyautogui.write(args.text, interval=0.03)


def cmd_scroll(args):
    _focus_rimworld()
    direction = args.direction.lower()
    amount = args.amount if direction == "up" else -args.amount
    _pyautogui.scroll(amount, x=args.x, y=args.y)


def cmd_wait_window_desktop(args):
    deadline = time.time() + args.timeout
    while time.time() < deadline:
        if _find_window():
            print("RimWorld window found.")
            sys.exit(0)
        remaining = deadline - time.time()
        print(f"Waiting for RimWorld... ({remaining:.0f}s remaining)", file=sys.stderr)
        time.sleep(2)
    print("ERROR: Timed out waiting for RimWorld window.", file=sys.stderr)
    sys.exit(1)


def cmd_wait_load(args):
    deadline = time.time() + args.timeout

    # Phase 1: wait for window
    hwnd = None
    while time.time() < deadline:
        hwnd = _find_window()
        if hwnd:
            print("Window found -- waiting for loading to finish...", file=sys.stderr)
            break
        remaining = deadline - time.time()
        print(f"Waiting for RimWorld window... ({remaining:.0f}s remaining)", file=sys.stderr)
        time.sleep(2)

    if not hwnd:
        print("ERROR: Timed out waiting for RimWorld window.", file=sys.stderr)
        sys.exit(1)

    # Phase 2: wait for screen to stabilise
    STABLE_REQUIRED = 3
    CHECK_INTERVAL = 4
    MIN_CHANGE_SEEN = 2

    prev_img = None
    stable_count = 0
    change_count = 0

    while time.time() < deadline:
        hwnd = _find_window()
        if not hwnd:
            time.sleep(2)
            continue
        try:
            x, y, w, h = _window_rect(hwnd)
            img = _ImageGrab.grab(bbox=(x, y, x + w, y + h), all_screens=True)
            img = img.resize((160, 90), _Image.LANCZOS).convert("RGB")
        except Exception as e:
            print(f"WARN: Screenshot failed: {e}", file=sys.stderr)
            time.sleep(CHECK_INTERVAL)
            continue

        if prev_img is not None:
            diff = _ImageChops.difference(prev_img, img)
            pixels = list(diff.getdata())
            avg = sum(max(r, g, b) for r, g, b in pixels) / len(pixels)
            changed = avg > 6.0

            if changed:
                change_count += 1
                if stable_count > 0:
                    print("Screen changed -- resetting stable counter.", file=sys.stderr)
                stable_count = 0
            else:
                if change_count >= MIN_CHANGE_SEEN:
                    stable_count += 1
                    print(f"Screen stable {stable_count}/{STABLE_REQUIRED}...", file=sys.stderr)
                    if stable_count >= STABLE_REQUIRED:
                        print("Game loaded.")
                        sys.exit(0)

        prev_img = img
        time.sleep(CHECK_INTERVAL)

    print("ERROR: Timed out waiting for game to load.", file=sys.stderr)
    sys.exit(1)


def cmd_window_info(_args):
    hwnd = _find_window()
    if hwnd:
        x, y, w, h = _window_rect(hwnd)
        info = {"exists": True, "x": x, "y": y, "width": w, "height": h}
    else:
        info = {"exists": False, "x": 0, "y": 0, "width": 0, "height": 0}
    print(json.dumps(info))


# ===========================================================================
# run-test: puppet + desktop helpers injected (the main test runner)
# ===========================================================================

def cmd_run_test(args):
    code = open(args.file).read() if args.file else args.code
    ns = _build_test_namespace()
    try:
        exec(compile(code, args.file or "<run-test>", "exec"), ns)
        print(json.dumps({"ok": True, "result": ns.get("result", {})}))
    except Exception as exc:
        print(json.dumps({
            "ok":        False,
            "error":     str(exc),
            "traceback": traceback.format_exc()
        }))
        sys.exit(1)


def _build_test_namespace():
    """Build the combined puppet + desktop namespace for run-test scripts."""

    def snapshot():
        return _get("/snapshot")

    def windows():
        return _get("/windows").get("windows", [])

    def status():
        return _get("/status")

    def mods():
        return _get("/mods").get("mods", [])

    def click_label(label, wait_s=0.1):
        result = _post("/action", {"type": "click_label", "label": label})
        if not result.get("ok", False):
            raise RuntimeError(f"click_label failed: {result.get('error')}")
        time.sleep(wait_s)

    def wait_window(type_name, timeout=10):
        deadline = time.time() + timeout
        while time.time() < deadline:
            for w in windows():
                if w["type"] == type_name:
                    return w
            time.sleep(0.25)
        raise TimeoutError(f"Window {type_name!r} did not appear in {timeout}s")

    def wait_no_window(type_name, timeout=10):
        deadline = time.time() + timeout
        while time.time() < deadline:
            types = {w["type"] for w in windows()}
            if type_name not in types:
                return True
            time.sleep(0.25)
        raise TimeoutError(f"Window {type_name!r} did not close in {timeout}s")

    def wait_state(state, timeout=60):
        deadline = time.time() + timeout
        while time.time() < deadline:
            s = status()
            if s.get("program_state") == state:
                return s
            time.sleep(1)
        raise TimeoutError(f"Game did not reach state {state!r} in {timeout}s")

    def find_button(text):
        return [b for b in snapshot().get("buttons", []) if text in b.get("label", "")]

    def assert_button(text, msg=None):
        matches = find_button(text)
        if not matches:
            raise AssertionError(msg or f"Button containing {text!r} not found in snapshot")
        return matches

    def assert_no_button(text, msg=None):
        matches = find_button(text)
        if matches:
            raise AssertionError(msg or f"Button {text!r} found but should not be visible")

    def assert_window_open(type_name, msg=None):
        types = {w["type"] for w in windows()}
        if type_name not in types:
            raise AssertionError(msg or f"Window {type_name!r} is not open")

    def assert_window_closed(type_name, msg=None):
        types = {w["type"] for w in windows()}
        if type_name in types:
            raise AssertionError(msg or f"Window {type_name!r} is open but should be closed")

    def spawn_thing(def_name):
        result = _post("/action", {"type": "spawn_thing", "def": def_name})
        if not result.get("ok", False):
            raise RuntimeError(f"spawn_thing failed: {result.get('error')}")
        return result

    def select_thing(def_name=None, thing_id=None):
        body = {"type": "select_thing"}
        if def_name: body["def"] = def_name
        if thing_id: body["thing_id"] = thing_id
        result = _post("/action", body)
        if not result.get("ok", False):
            raise RuntimeError(f"select_thing failed: {result.get('error')}")
        return result

    # Desktop helpers (direct calls, no subprocess)
    def screenshot():
        img = _grab_image()
        return _save_image(img, "rw_ss")

    def do_key(name):
        _focus_rimworld()
        _pyautogui.press(name)

    def do_click(x, y):
        _focus_rimworld()
        _pyautogui.click(x, y)

    def do_rclick(x, y):
        _focus_rimworld()
        _pyautogui.rightClick(x, y)

    def do_type(text):
        _focus_rimworld()
        _pyautogui.write(text, interval=0.03)

    def do_sleep(s):
        time.sleep(s)

    # Pixel helpers
    def grab():
        return _grab_image()

    def pixel(img, x, y):
        return img.getpixel((x, y))[:3]

    def pixel_rel(img, rx, ry):
        w, h = img.size
        return img.getpixel((int(rx * w), int(ry * h)))[:3]

    def region_avg(img, x0, y0, x1, y1):
        crop = img.crop((x0, y0, x1, y1))
        px = list(crop.getdata())
        n = len(px)
        if n == 0:
            return (0, 0, 0)
        return (sum(p[0] for p in px) / n, sum(p[1] for p in px) / n, sum(p[2] for p in px) / n)

    def save_peek(img, x0, y0, x1, y1, zoom=1):
        crop = img.crop((x0, y0, x1, y1))
        if zoom > 1:
            cw, ch = crop.size
            crop = crop.resize((cw * zoom, ch * zoom), _Image.NEAREST)
        return _save_image(crop, "rw_peek")

    return {
        # puppet
        "snapshot": snapshot, "windows": windows, "status": status, "mods": mods,
        "click_label": click_label, "wait_window": wait_window,
        "wait_no_window": wait_no_window, "wait_state": wait_state,
        "find_button": find_button,
        "assert_button": assert_button, "assert_no_button": assert_no_button,
        "assert_window_open": assert_window_open, "assert_window_closed": assert_window_closed,
        "spawn_thing": spawn_thing, "select_thing": select_thing,
        # desktop
        "screenshot": screenshot, "do_key": do_key, "do_click": do_click,
        "do_rclick": do_rclick, "do_type": do_type, "do_sleep": do_sleep,
        # pixel
        "grab": grab, "pixel": pixel, "pixel_rel": pixel_rel,
        "region_avg": region_avg, "save_peek": save_peek,
        # stdlib
        "time": time, "json": json, "result": {},
    }


# ===========================================================================
# run-script: pixel-analysis only (legacy, no puppet helpers)
# ===========================================================================

def cmd_run_script(args):
    if args.file:
        with open(args.file) as f:
            code = f.read()
    else:
        code = args.code

    ns = _build_test_namespace()  # reuse the full namespace
    try:
        exec(compile(code, args.file or "<script>", "exec"), ns)
        print(json.dumps({"ok": True, "result": ns.get("result", {})}))
    except Exception as exc:
        dbg = None
        try:
            img = _grab_image()
            w, h = img.size
            small = img.resize((w // 2, h // 2), _Image.LANCZOS)
            dbg = _save_image(small, "rw_script_err")
        except Exception:
            pass
        print(json.dumps({
            "ok": False, "error": str(exc),
            "traceback": traceback.format_exc(), "debug_peek": dbg,
        }))
        sys.exit(1)


# ===========================================================================
# CLI
# ===========================================================================

def main():
    p = argparse.ArgumentParser(
        prog="puppet",
        description="RimWorld mod testing CLI -- puppet introspection + desktop automation"
    )
    sub = p.add_subparsers(dest="command", required=True)

    # -- Puppet commands --
    sub.add_parser("status",   help="Check if puppet server is running")
    sub.add_parser("snapshot", help="Dump current UI snapshot as JSON")
    sub.add_parser("windows",  help="List open windows")
    sub.add_parser("mods",     help="List loaded mods")

    p_cl = sub.add_parser("click-label", help="Click button by label")
    p_cl.add_argument("label")

    p_fb = sub.add_parser("find-button", help="Find buttons containing text (exit 1 if none)")
    p_fb.add_argument("text")

    p_ww = sub.add_parser("wait-window", help="Block until window type appears (puppet)")
    p_ww.add_argument("type_name", metavar="TypeName")
    p_ww.add_argument("--timeout", type=float, default=10)

    p_nw = sub.add_parser("wait-no-window", help="Block until window type closes")
    p_nw.add_argument("type_name", metavar="TypeName")
    p_nw.add_argument("--timeout", type=float, default=10)

    p_ws = sub.add_parser("wait-state", help="Block until program_state matches")
    p_ws.add_argument("state", choices=["Entry", "MainMenu", "MapInitializing", "Playing"])
    p_ws.add_argument("--timeout", type=float, default=60)

    p_gm = sub.add_parser("god-mode", help="Toggle or set god mode")
    p_gm.add_argument("--on", dest="enable", action="store_true", default=None)
    p_gm.add_argument("--off", dest="enable", action="store_false")

    p_sp = sub.add_parser("spawn-thing", help="Spawn a ThingDef on the map")
    p_sp.add_argument("def_name", metavar="DefName")

    p_sel = sub.add_parser("select-thing", help="Select a thing on the map")
    p_sel.add_argument("--def", dest="def_name")
    p_sel.add_argument("--thing-id", dest="thing_id")

    p_sig = sub.add_parser("request-signal", help="Ask user to point at something (Ctrl+Shift+P)")
    p_sig.add_argument("prompt", nargs="?", default="Signal when ready", help="Message shown in-game")
    p_sig.add_argument("--timeout", type=float, default=30)

    # -- Desktop commands --
    sub.add_parser("launch",  help="Start RimWorld")

    p_ss = sub.add_parser("screenshot", help="Capture window, print path")
    p_ss.add_argument("output", nargs="?", default=None)
    p_ss.add_argument("--scale", type=float, default=1.0)

    p_pk = sub.add_parser("peek", help="Screenshot + crop, print path")
    p_pk.add_argument("x0", type=int)
    p_pk.add_argument("y0", type=int)
    p_pk.add_argument("x1", type=int)
    p_pk.add_argument("y1", type=int)
    p_pk.add_argument("--zoom", type=int, default=1)
    p_pk.add_argument("output", nargs="?", default=None)

    sub.add_parser("focus", help="Bring RimWorld window to foreground")

    p_click = sub.add_parser("click", help="Left-click at screen coords")
    p_click.add_argument("x", type=int)
    p_click.add_argument("y", type=int)

    p_rclick = sub.add_parser("rclick", help="Right-click")
    p_rclick.add_argument("x", type=int)
    p_rclick.add_argument("y", type=int)

    p_dclick = sub.add_parser("dclick", help="Double-click")
    p_dclick.add_argument("x", type=int)
    p_dclick.add_argument("y", type=int)

    p_move = sub.add_parser("move", help="Move mouse")
    p_move.add_argument("x", type=int)
    p_move.add_argument("y", type=int)

    p_key = sub.add_parser("key", help="Press key")
    p_key.add_argument("name")

    p_type = sub.add_parser("type", help="Type text")
    p_type.add_argument("text")

    p_scr = sub.add_parser("scroll", help="Scroll wheel")
    p_scr.add_argument("x", type=int)
    p_scr.add_argument("y", type=int)
    p_scr.add_argument("direction", choices=["up", "down"])
    p_scr.add_argument("amount", type=int, nargs="?", default=3)

    p_wwd = sub.add_parser("wait-window-desktop", help="Wait for RimWorld window (no HTTP)")
    p_wwd.add_argument("--timeout", type=int, default=120)

    p_wl = sub.add_parser("wait-load", help="Wait for loading to finish (screen stable)")
    p_wl.add_argument("--timeout", type=int, default=300)

    sub.add_parser("window-info", help="Print window JSON")

    # -- Test runners --
    p_rt = sub.add_parser("run-test", help="Execute test with all helpers injected")
    g = p_rt.add_mutually_exclusive_group(required=True)
    g.add_argument("--file", type=str)
    g.add_argument("--code", type=str)

    p_rs = sub.add_parser("run-script", help="Execute pixel-analysis script")
    gs = p_rs.add_mutually_exclusive_group(required=True)
    gs.add_argument("--file", type=str)
    gs.add_argument("--code", type=str)

    args = p.parse_args()

    dispatch = {
        # puppet
        "status":        cmd_status,
        "snapshot":      cmd_snapshot,
        "windows":       cmd_windows,
        "mods":          cmd_mods,
        "click-label":   cmd_click_label,
        "find-button":   cmd_find_button,
        "wait-window":   cmd_wait_window_puppet,
        "wait-no-window":cmd_wait_no_window,
        "wait-state":    cmd_wait_state,
        "god-mode":      cmd_god_mode,
        "spawn-thing":   cmd_spawn_thing,
        "select-thing":  cmd_select_thing,
        "request-signal": cmd_request_signal,
        # desktop
        "launch":        cmd_launch,
        "screenshot":    cmd_screenshot,
        "peek":          cmd_peek,
        "focus":         cmd_focus,
        "click":         cmd_click,
        "rclick":        cmd_rclick,
        "dclick":        cmd_dclick,
        "move":          cmd_move,
        "key":           cmd_key,
        "type":          cmd_type_text,
        "scroll":        cmd_scroll,
        "wait-window-desktop": cmd_wait_window_desktop,
        "wait-load":     cmd_wait_load,
        "window-info":   cmd_window_info,
        # test
        "run-test":      cmd_run_test,
        "run-script":    cmd_run_script,
    }
    dispatch[args.command](args)


if __name__ == "__main__":
    main()
