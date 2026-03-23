# rim-puppet

A RimWorld testing mod that exposes an HTTP API for automated mod testing. Lets
external test runners (Claude Code, CI scripts, Python test suites) introspect
and control a running RimWorld instance without screenshots.

**Primary use**: Drive the `rimworld-tester` Claude Code skill with game-state
awareness instead of pixel guessing.

---

## Quick Start

### 1. Install

```powershell
cd <RimWorld>/Mods/rim-puppet
.\install.ps1            # installs uv, builds mod, checks dependencies
.\install.ps1 -Doorstop  # also install Doorstop for hot-reload (optional)
```

Or manually:
```bash
# Build the C# mod
dotnet build 1.6/Source/rim-puppet/rim-puppet.csproj --configuration Release
```

### 2. Enable the mod in RimWorld

Enable `rim-puppet` in the mod manager (depends on Harmony). Restart RimWorld.

### 3. Verify

```bash
uv run tools/puppet.py status
# {"running": true, "version": "1.0", "program_state": "Entry"}
```

### 4. Run a test

```bash
uv run tools/puppet.py run-test --code "
click_label('Options')
wait_window('Dialog_Options')
assert_button('Mod Settings')
click_label('Close')
wait_no_window('Dialog_Options')
result = {'passed': True}
"
```

---

## How It Works

The mod starts an HTTP server on `localhost:19876` when RimWorld loads. Harmony
patches intercept `Widgets.ButtonText` and `Widgets.Label` each frame to build
a catalog of visible UI elements. External tools query this catalog and fire
synthetic clicks by label.

```
tools/puppet.py --HTTP JSON--> rim-puppet mod (inside RimWorld)
                               |- GET /status    -> program state
                               |- GET /snapshot  -> visible buttons + labels
                               |- GET /windows   -> open dialogs
                               |- GET /mods      -> loaded mods
                               '- POST /action   -> click, spawn, select, etc.
```

---

## Using from Other Mods (Claude Code)

rim-puppet is a **project-scoped skill**. To use it from another mod project:

### Option A: Symlink the skill (recommended)

Create a symlink in your mod's `.claude/skills/` pointing to rim-puppet's skill:

```powershell
# From your mod directory:
mkdir -p .claude\skills\rimworld-tester
# Windows symlink (run as admin, or enable developer mode):
New-Item -ItemType SymbolicLink `
  -Path ".claude\skills\rimworld-tester\SKILL.md" `
  -Target "<RimWorld>\Mods\rim-puppet\.claude\skills\rimworld-tester\SKILL.md"
```

Then add the puppet permissions to your mod's `.claude/settings.local.json`:

```json
{
  "permissions": {
    "allow": [
      "Bash(uv run \"<RimWorld>/Mods/rim-puppet/tools/puppet.py\"*)",
      "Bash(dotnet build*)"
    ]
  }
}
```

### Option B: Reference with absolute paths

In your mod's `.claude/settings.local.json`, add the full paths:

```json
{
  "permissions": {
    "allow": [
      "Bash(uv run \"E:/Epic/RimWorld/Mods/rim-puppet/tools/puppet.py\"*)"
    ]
  }
}
```

Then in a `CLAUDE.md` at your mod's root, tell Claude how to use it:

```markdown
## Testing
Run tests with the rim-puppet testing system:
    uv run "E:/Epic/RimWorld/Mods/rim-puppet/tools/puppet.py" <command>
```

### Option C: Add to PATH

Add `<RimWorld>/Mods/rim-puppet/tools/` to your system PATH, then use:

```bash
puppet.bat status
puppet.bat run-test --file my_test.py
```

---

## Environment Variables

| Variable | Purpose | Default |
|----------|---------|---------|
| `RIMWORLD_EXE` | Path to RimWorldWin64.exe | Auto-detected from mod location |
| `UV_EXE` | Path to uv binary | Auto-detected from PATH |

Auto-detection works when the mod is installed at `<RimWorld>/Mods/rim-puppet/`.

---

## API Reference

All responses are JSON. Port: **19876**.

| Endpoint | Method | Description |
|----------|--------|-------------|
| `/status` | GET | `{ running, version, port, program_state }` |
| `/snapshot` | GET | `{ frame, screen_w, screen_h, buttons[], labels[] }` |
| `/windows` | GET | `{ windows[{type, x, y, width, height}] }` |
| `/mods` | GET | `{ mods[{id, name, version}] }` |
| `/action` | POST | Actions: `click_label`, `spawn_thing`, `select_thing`, `god_mode`, `key_press`, `exec` |

---

## tools/puppet.py Commands

Single unified CLI for both HTTP introspection and desktop automation.

### Puppet Commands (HTTP)
```
status                          Server alive? Program state?
snapshot                        All visible buttons + labels (JSON)
windows                         Open dialog windows (JSON)
mods                            Loaded mods (JSON)
click-label <text>              Click button by label
find-button <text>              Search snapshot; exit 1 if absent
wait-window <TypeName>          Block until window opens
wait-no-window <TypeName>       Block until window closes
wait-state <state>              Block until program_state matches
god-mode [--on|--off]           Toggle god mode
spawn-thing <DefName>           Spawn a ThingDef on the map
select-thing --def|--thing-id   Select a thing
```

### Desktop Commands
```
launch                          Start RimWorld
screenshot [--scale F]          Capture window, print path
peek x0 y0 x1 y1 [--zoom N]    Crop region, print path
click/rclick/dclick x y         Mouse clicks
key <name>                      Press key
type <text>                     Type text
scroll x y up|down [amt]        Scroll wheel
wait-window-desktop [--timeout] Wait for RimWorld window (no HTTP)
wait-load [--timeout N]         Wait for loading to finish
window-info                     Window rect JSON
```

### Test Runners
```
run-test --file path | --code   Full test with puppet + desktop helpers
run-script --file | --code      Pixel-analysis script
```

---

## run-test Injected Helpers

```python
# Puppet navigation
click_label("Close")
wait_window("Dialog_Options", timeout=10)
wait_no_window("Dialog_Options")
wait_state("Playing", timeout=60)
assert_button("Mod Settings")
spawn_thing("ThingDefName")
select_thing(def_name="ThingDefName")

# Desktop
screenshot()           # returns path
do_key("escape")
do_click(x, y)
do_sleep(1.5)

# Pixel analysis
img = grab()
r, g, b = pixel(img, x, y)
path = save_peek(img, x0, y0, x1, y1, zoom=2)

# Return data
result = {"passed": True}
```

---

## Troubleshooting

**`puppet.py status` returns `{"running": false}`**
- Is rim-puppet enabled in the mod list?
- Check `Player.log` for `[rim-puppet]` errors (port conflict, etc.)

**Port conflict** — Another process on 19876. Check `netstat -ano | findstr 19876`

**Button click not firing** — Click fires on the next frame the button renders.
Use `wait_window` / `wait_no_window` rather than fixed sleeps.

---

## Optional: Doorstop (Hot-Reload + Debugger)

```powershell
.\install.ps1 -Doorstop
```

Enables C# debugger attachment and `[Reloadable]` hot-reload.

---

## Disclaimer

Portions of the materials used to create this content/mod are trademarks and/or
copyrighted works of Ludeon Studios Inc. All rights reserved by Ludeon.
