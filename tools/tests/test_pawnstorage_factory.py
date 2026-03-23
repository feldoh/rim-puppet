# test_pawnstorage_factory.py
# Tests the Homebound (PawnStorages) Factory's searchable Add Bill dialog.

import time
from urllib.request import Request, urlopen
import json as _json

def set_search(text):
    """Set QuickSearchWidget text via puppet server."""
    data = _json.dumps({"type": "key_press", "text": text}).encode()
    req = Request("http://localhost:19876/action", data=data, headers={"Content-Type": "application/json"})
    with urlopen(req, timeout=5) as r:
        return _json.loads(r.read().decode())

def get_dialog_window():
    """Get Dialog_AddBill window bounds."""
    for w in windows():
        if w["type"] == "Dialog_AddBill":
            return w
    return None

def get_recipe_labels():
    """Get labels that are within the Dialog_AddBill bounds."""
    dialog = get_dialog_window()
    if not dialog:
        return []
    dx, dy = dialog["x"], dialog["y"]
    dw, dh = dialog["width"], dialog["height"]
    snap = snapshot()
    # Filter labels within dialog bounds, excluding UI chrome
    skip_texts = {"Add Bill", "Close", "Add bill", "Nutrition", "Bills"}
    results = []
    for l in snap.get("labels", []):
        if l["text"] in skip_texts:
            continue
        if "bills queued" in l["text"]:
            continue
        # Label coords are in GUI space - within the dialog these should be relative
        # But actually Widgets.Label gets absolute coords after GUI group transforms
        # Just look for known recipe-like labels
        if any(kw in l["text"].lower() for kw in ["meal", "burn", "butcher", "cook", "smelt", "destroy",
                                                      "cremate", "make", "convert", "craft", "tailor",
                                                      "stone", "incubat", "refine"]):
            results.append(l["text"])
    return results

# -- Setup: get into a game if not already --
st = status()
if st.get("program_state") != "Playing":
    click_label("Dev quicktest")
    wait_state("Playing", timeout=120)
    do_sleep(2)

# Spawn and select factory
spawned = spawn_thing("PS_Factory")
do_sleep(0.5)
select_thing(thing_id=spawned["thingId"])
do_sleep(1)

# -- Test 1: Open Bills tab --
assert_button("Bills")
click_label("Bills")
do_sleep(1)

# Verify Add bill button (may need a second click if tab wasn't already selected)
btns = find_button("Add bill")
if not btns:
    click_label("Bills")
    do_sleep(1)
assert_button("Add bill")

# -- Test 2: Open Add Bill dialog --
click_label("Add bill")
do_sleep(0.5)
wait_window("Dialog_AddBill", timeout=5)

# -- Test 3: Verify recipes are listed --
recipes = get_recipe_labels()
assert len(recipes) > 5, f"Expected many recipes, got {len(recipes)}: {recipes[:5]}"

# -- Test 4: Search for "lavish" --
sr = set_search("lavish")
assert sr.get("ok"), f"set_search failed: {sr}"
do_sleep(0.5)

filtered = get_recipe_labels()
lavish_count = sum(1 for r in filtered if "lavish" in r.lower())
non_lavish = [r for r in filtered if "lavish" not in r.lower()]

assert lavish_count > 0, f"Expected lavish recipes, got {filtered}"
assert len(non_lavish) == 0, f"Expected only lavish recipes, but also found: {non_lavish}"

# -- Test 5: Search for "simple" --
set_search("simple")
do_sleep(0.5)

simple_filtered = get_recipe_labels()
simple_count = sum(1 for r in simple_filtered if "simple" in r.lower())
assert simple_count > 0, f"Expected simple recipes, got {simple_filtered}"

# -- Test 6: Close dialog --
click_label("Close")
do_sleep(0.5)
wait_no_window("Dialog_AddBill", timeout=5)

# Take a verification screenshot
shot = screenshot()

result = {
    "passed": True,
    "total_recipes": len(recipes),
    "lavish_filtered": lavish_count,
    "simple_filtered": simple_count,
    "screenshot": shot,
}
