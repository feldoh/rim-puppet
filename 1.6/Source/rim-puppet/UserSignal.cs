using System.Collections.Generic;
using System.Linq;
using System.Threading;
using UnityEngine;
using Verse;

namespace rim_puppet;

/// <summary>
/// Captures a "show me" signal from the user while they stay in-game.
///
/// Flow:
///   1. HTTP handler calls StartWaiting("prompt text")
///   2. PuppetUpdater.OnGUI draws an overlay banner with the prompt
///   3. PuppetUpdater.Update calls PollInput each frame
///   4. When user presses Ctrl+Shift+P, CaptureSignal fires
///   5. HTTP handler blocks on WaitForSignal until data arrives (or timeout)
///
/// Hotkey: Ctrl+Shift+P (configurable via HotkeyCode)
/// </summary>
[StaticConstructorOnStartup]
public static class UserSignal
{
    public static KeyCode HotkeyCode = KeyCode.P;

    // ── State ────────────────────────────────────────────────────────────
    static volatile string _prompt;       // null = not waiting
    static SignalData _lastSignal;
    static readonly ManualResetEventSlim _signalEvent = new ManualResetEventSlim(false);
    static readonly object _lock = new object();

    // ── Data model ───────────────────────────────────────────────────────

    public class ThingInfo
    {
        public string thingId;
        public string defName;
        public string label;
        public int x, z;
    }

    public class SignalData
    {
        public float mouseScreenX, mouseScreenY;
        public int cellX, cellZ;
        public ThingInfo thingUnderCursor;
        public List<ThingInfo> selectedThings = new List<ThingInfo>();
        public List<object> windows = new List<object>();
    }

    // ── Public API ───────────────────────────────────────────────────────

    /// <summary>Start waiting for the user to signal. Shows overlay.</summary>
    public static void StartWaiting(string prompt)
    {
        lock (_lock)
        {
            _prompt = prompt ?? "Signal when ready (Ctrl+Shift+P)";
            _lastSignal = null;
            _signalEvent.Reset();
        }
    }

    /// <summary>Block the calling thread until signal arrives or timeout.</summary>
    public static SignalData WaitForSignal(int timeoutMs = 30000)
    {
        _signalEvent.Wait(timeoutMs);
        lock (_lock)
        {
            var result = _lastSignal;
            // Auto-clear waiting state
            _prompt = null;
            _lastSignal = null;
            return result; // null if timed out
        }
    }

    /// <summary>Cancel waiting without capturing.</summary>
    public static void Cancel()
    {
        lock (_lock)
        {
            _prompt = null;
            _lastSignal = null;
            _signalEvent.Set(); // unblock any waiter
        }
    }

    /// <summary>Whether we're currently waiting for a signal.</summary>
    public static bool IsWaiting => _prompt != null;

    // ── Called from PuppetUpdater.Update() ────────────────────────────────

    public static void PollInput()
    {
        if (_prompt == null) return;

        bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
        bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);

        if (ctrl && shift && Input.GetKeyDown(HotkeyCode))
        {
            CaptureSignal();
        }
    }

    // ── Called from PuppetUpdater.OnGUI() ─────────────────────────────────

    static Texture2D _bgTex;

    public static void DrawOverlay()
    {
        if (_prompt == null) return;
        if (Event.current.type != EventType.Repaint) return;

        if (_bgTex == null)
        {
            _bgTex = new Texture2D(1, 1);
            _bgTex.SetPixel(0, 0, new Color(0.08f, 0.08f, 0.12f, 0.85f));
            _bgTex.Apply();
        }

        float sw = UI.screenWidth;
        float bannerH = 64f;
        Rect bannerRect = new Rect(0, 0, sw, bannerH);

        // Background
        GUI.DrawTexture(bannerRect, _bgTex);

        // Accent line at bottom
        GUI.color = new Color(0.3f, 0.6f, 1f, 0.8f);
        GUI.DrawTexture(new Rect(0, bannerH - 2f, sw, 2f), Texture2D.whiteTexture);
        GUI.color = Color.white;

        // Prompt text (use RimWorld's text system)
        Text.Font = GameFont.Small;
        Text.Anchor = TextAnchor.MiddleCenter;
        Widgets.Label(new Rect(20, 4, sw - 40, 34), _prompt);

        // Hint in gray
        GUI.color = new Color(0.7f, 0.7f, 0.7f, 1f);
        Text.Font = GameFont.Tiny;
        Widgets.Label(new Rect(20, 34, sw - 40, 24), "Press  Ctrl + Shift + P  to signal");
        GUI.color = Color.white;
        Text.Font = GameFont.Small;
        Text.Anchor = TextAnchor.UpperLeft;
    }

    // ── Capture ──────────────────────────────────────────────────────────

    static void CaptureSignal()
    {
        var data = new SignalData();

        // Mouse screen position
        Vector2 mouseUI = UI.MousePositionOnUIInverted;
        data.mouseScreenX = mouseUI.x;
        data.mouseScreenY = mouseUI.y;

        // Map cell + things under cursor (only if we have a map)
        var map = Find.CurrentMap;
        if (map != null)
        {
            try
            {
                IntVec3 cell = UI.MouseCell();
                data.cellX = cell.x;
                data.cellZ = cell.z;

                if (cell.InBounds(map))
                {
                    var things = map.thingGrid.ThingsAt(cell);
                    // Pick the most interesting thing (building > item > plant)
                    Thing best = null;
                    foreach (var t in things)
                    {
                        if (best == null ||
                            t.def.category == ThingCategory.Building ||
                            (t.def.category == ThingCategory.Pawn && best.def.category != ThingCategory.Building))
                        {
                            best = t;
                        }
                    }

                    if (best != null)
                    {
                        data.thingUnderCursor = MakeThingInfo(best);
                    }
                }
            }
            catch
            {
                // UI.MouseCell can throw if mouse is off-map
            }
        }

        // Currently selected things
        if (Find.Selector != null)
        {
            foreach (var obj in Find.Selector.SelectedObjects)
            {
                if (obj is Thing t)
                    data.selectedThings.Add(MakeThingInfo(t));
            }
        }

        // Open windows
        data.windows = WindowInspector.GetWindows();

        lock (_lock)
        {
            _lastSignal = data;
            _signalEvent.Set();
        }

        ModLog.Log("User signal captured!");
    }

    static ThingInfo MakeThingInfo(Thing t)
    {
        return new ThingInfo
        {
            thingId = t.ThingID,
            defName = t.def.defName,
            label = t.LabelCap,
            x = t.Position.x,
            z = t.Position.z,
        };
    }
}
