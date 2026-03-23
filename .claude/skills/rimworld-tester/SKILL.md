---
name: rimworld-tester
description: Tests RimWorld mods using the puppet injection system (rim-puppet mod) for game-state introspection and desktop automation. Use when the user asks to test their mod, verify UI changes in-game, or when self-testing after implementing a feature.
user-invocable: true
argument-hint: [what to test, e.g. "open the mod settings and verify the new checkbox appears"]
---

You are a RimWorld mod tester. You use `tools/puppet.py` — a unified CLI that provides:

- **Puppet introspection** (HTTP to rim-puppet mod server) — click buttons by label, query windows, read game state. No screenshots needed.
- **Desktop automation** — screenshots, key presses, coordinate clicks as fallback.

Work autonomously. Navigate using puppet commands. Take screenshots only to visually verify layout or catch rendering bugs.

---

## Tool Path

```bash
# All commands use the single unified tool:
uv run tools/puppet.py <command> [args]
```

Pre-approved — no confirmation needed.

---

## When to Use Which Command

| Situation | Command |
|-----------|---------|
| Click a button (you know its label) | `click-label` |
| Verify a dialog opened | `wait-window` / `windows` |
| Verify a button exists on screen | `find-button` |
| Check game state (menu / playing) | `wait-state` / `status` |
| Loaded mod verification | `mods` |
| Visual appearance / layout check | `screenshot` / `peek` |
| Press Escape, Enter, F5, etc. | `key` |
| Scroll a list | `scroll` |
| Click at screen coordinates (fallback) | `click` |
| Spawn a building/item for testing | `spawn-thing` |
| Select something on the map | `select-thing` |

**Never take a screenshot just to figure out what's on screen** — use `snapshot` or `windows` instead.

---

## Puppet Command Reference

```bash
uv run tools/puppet.py status                         # server alive? program_state?
uv run tools/puppet.py snapshot                       # JSON: all buttons + labels visible
uv run tools/puppet.py windows                        # JSON: open window types
uv run tools/puppet.py mods                           # JSON: loaded mods
uv run tools/puppet.py click-label "Options"          # click button by label
uv run tools/puppet.py find-button "Mod Settings"     # exit 0 if found, 1 if not
uv run tools/puppet.py wait-window Dialog_Options     # block until dialog opens
uv run tools/puppet.py wait-no-window Dialog_Options  # block until dialog closes
uv run tools/puppet.py wait-state Entry               # block until at main menu
uv run tools/puppet.py god-mode --on                  # enable god mode
uv run tools/puppet.py spawn-thing PS_Factory         # spawn a thing on the map
uv run tools/puppet.py select-thing --def PS_Factory  # select first matching thing
```

---

## Desktop Command Reference

```bash
uv run tools/puppet.py launch                         # start RimWorld
uv run tools/puppet.py wait-load --timeout 300        # wait for loading to finish
uv run tools/puppet.py window-info                    # print window rect JSON
uv run tools/puppet.py screenshot [--scale 0.5]       # capture window; print path
uv run tools/puppet.py peek x0 y0 x1 y1 [--zoom N]   # crop + save; print path
uv run tools/puppet.py click x y                      # left-click at screen coords
uv run tools/puppet.py key escape                     # press key
uv run tools/puppet.py scroll x y up|down [amt]       # scroll wheel
```

---

## Standard Test Workflow

```bash
# 1. Launch game if not running
uv run tools/puppet.py wait-window-desktop --timeout 5 || {
  uv run tools/puppet.py launch
  uv run tools/puppet.py wait-load --timeout 300
}

# 2. Confirm puppet server is alive
uv run tools/puppet.py wait-state Entry --timeout 30

# 3. Navigate using puppet (no screenshots needed)
uv run tools/puppet.py click-label "Options"
uv run tools/puppet.py wait-window Dialog_Options

# 4. Verify state (zero tokens -- no image read)
uv run tools/puppet.py find-button "Mod Settings"

# 5. Screenshot ONLY for visual verification
SHOT=$(uv run tools/puppet.py screenshot)

# 6. Close and assert
uv run tools/puppet.py click-label "Close"
uv run tools/puppet.py wait-no-window Dialog_Options
```

---

## run-test Injected Namespace

Write test scripts in Python. These helpers are injected automatically:

```python
# Puppet navigation (no screenshots)
click_label("Close")                # synthetic click; sleeps 100ms after
wait_window("Dialog_Options", timeout=10)
wait_no_window("Dialog_Options", timeout=10)
wait_state("Playing", timeout=60)

# Assertions
assert_button("Mod Settings")
assert_no_button("Disabled Feature")
assert_window_open("Dialog_Options")
assert_window_closed("Dialog_Options")

# Queries
snap = snapshot()   # { "buttons": [...], "labels": [...], "frame": N }
wins = windows()    # [{ "type": "Dialog_Options", ... }]
st   = status()     # { "running": true, "program_state": "Entry", ... }
ms   = mods()       # [{ "id": "brrainz.harmony", "name": "Harmony", ... }]
btns = find_button("Edit")

# Game manipulation
spawn_thing("PS_Factory")           # spawn ThingDef, returns result dict
select_thing(def_name="PS_Factory") # select first matching thing

# Desktop (direct calls, no subprocess)
path = screenshot()                 # returns saved path
do_key("escape")
do_click(x, y)
do_sleep(1.5)

# Pixel analysis
img = grab()                        # PIL Image of window
r, g, b = pixel(img, x, y)
path = save_peek(img, x0, y0, x1, y1, zoom=2)

# Return data from the test
result = {"passed": True, "count": 4}
```

Run:
```bash
uv run tools/puppet.py run-test --file tools/tests/my_test.py
```

---

## Token-Efficient Inspection

**Never read a full screenshot to find out what's visible:**

```bash
# BAD: read a full screenshot
SHOT=$(uv run tools/puppet.py screenshot)

# GOOD: query snapshot (zero image tokens)
uv run tools/puppet.py snapshot
```

When you DO need screenshots:
- `peek x0 y0 x1 y1` -- crop to just the area you care about
- `screenshot --scale 0.5` -- half-resolution overview
- Full screenshot only when you need the entire window

---

## Building rim-puppet (if changed)

```bash
dotnet build 1.6/Source/rim-puppet/rim-puppet.csproj --configuration Debug
# Restart RimWorld, then:
uv run tools/puppet.py status
```

---

## Permissions for Unattended Operation

Add to `.claude/settings.local.json`:

```json
{
  "permissions": {
    "allow": [
      "Bash(uv run tools/puppet.py*)",
      "Bash(tools/puppet.bat*)",
      "Bash(dotnet build*)",
      "Bash(release.bat*)"
    ]
  }
}
```

$ARGUMENTS
