using System;
using System.Collections.Generic;
using System.Threading;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace rim_puppet;

// ---------------------------------------------------------------------------
// Data model
// ---------------------------------------------------------------------------

public class ButtonRecord
{
    public string label;
    public float x, y, w, h;
}

public class LabelRecord
{
    public string text;
    public float x, y, w, h;
}

public class FrameData
{
    public long frame;
    public float screenW, screenH;
    public List<ButtonRecord> buttons = new List<ButtonRecord>();
    public List<LabelRecord> labels = new List<LabelRecord>();
    public HashSet<string> seenButtons = new HashSet<string>();
    public HashSet<string> seenLabels = new HashSet<string>();
}

// ---------------------------------------------------------------------------
// Double-buffered snapshot
// ---------------------------------------------------------------------------

/// <summary>
/// Per-frame catalog of all Widgets.ButtonText calls, exposed to the HTTP
/// thread via a double-buffer swap performed at the end of each Unity frame.
///
/// Write side (main thread only): RecordButton() + Flip().
/// Read side (any thread):        GetSnapshot() — short lock on the swap.
/// </summary>
public static class UISnapshot
{
    static FrameData _write = new FrameData();
    static FrameData _read  = new FrameData();
    static readonly object _swapLock = new object();
    static long _frameCounter;

    // Called from PuppetUpdater.Update() — publishes completed frame.
    public static void Flip()
    {
        _write.frame   = Interlocked.Increment(ref _frameCounter);
        _write.screenW = UI.screenWidth;
        _write.screenH = UI.screenHeight;

        var completed = _write;
        _write = new FrameData();

        lock (_swapLock) { _read = completed; }
    }

    // Called from HTTP thread — returns the last completed frame snapshot.
    public static FrameData GetSnapshot()
    {
        lock (_swapLock) { return _read; }
    }

    // Called from Harmony patches (main thread only).
    public static void RecordButton(string label, Rect r)
    {
        if (string.IsNullOrEmpty(label)) return;
        // Deduplicate: OnGUI may fire multiple times per frame (Layout + Repaint events),
        // and ButtonTextSubtle may call ButtonText internally.
        var key = $"{label}|{(int)r.x},{(int)r.y}";
        if (!_write.seenButtons.Add(key)) return;
        _write.buttons.Add(new ButtonRecord { label = label, x = r.x, y = r.y, w = r.width, h = r.height });
    }
    // Called from Harmony patches (main thread only).
    public static void RecordLabel(string text, Rect r)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 200) return;
        var key = $"{text}|{(int)r.x},{(int)r.y}";
        if (!_write.seenLabels.Add(key)) return;
        _write.labels.Add(new LabelRecord { text = text, x = r.x, y = r.y, w = r.width, h = r.height });
    }
}

// ---------------------------------------------------------------------------
// Harmony patches
// ---------------------------------------------------------------------------

// We patch the most common ButtonText overload:
//   bool ButtonText(Rect butRect, string label, bool drawBackground, bool doMouseoverSound, bool active, TextAnchor? overrideTextAnchor)
// and ButtonTextSubtle which shares the same first two params.
//
// The Prefix returns false (skipping the original) only when a synthetic
// click is pending for this label, setting __result = true so callers
// behave as if the button was clicked.

[HarmonyPatch]
static class Patch_Widgets_ButtonText
{
    static System.Reflection.MethodBase TargetMethod()
    {
        // Pin the exact 6-parameter overload to avoid ambiguity
        return AccessTools.Method(typeof(Widgets), nameof(Widgets.ButtonText),
            new[]
            {
                typeof(Rect),
                typeof(string),
                typeof(bool),
                typeof(bool),
                typeof(bool),
                typeof(TextAnchor?)
            });
    }

    static bool Prefix(Rect rect, string label, ref bool __result)
    {
        UISnapshot.RecordButton(label, rect);

        if (PendingClicks.TryConsume(label))
        {
            __result = true;
            return false; // skip original — synthetic click fires
        }
        return true;
    }
}

[HarmonyPatch]
static class Patch_Widgets_ButtonTextSubtle
{
    static System.Reflection.MethodBase TargetMethod()
    {
        // ButtonTextSubtle(Rect rect, string label, float barPercent, float textLeftMargin, SoundDef mouseoverSound, Rect tooltipRect)
        // First two params are always Rect + string; record label only.
        var m = AccessTools.Method(typeof(Widgets), nameof(Widgets.ButtonTextSubtle));
        return m;
    }

    static void Prefix(Rect rect, string label)
    {
        UISnapshot.RecordButton(label, rect);
        // Note: synthetic clicks via PendingClicks only work on the main ButtonText overload.
        // ButtonTextSubtle can be clicked by coordinates via rimtest.py if needed.
    }
}

[HarmonyPatch(typeof(Widgets), nameof(Widgets.Label), typeof(Rect), typeof(string))]
static class Patch_Widgets_Label
{
    static void Prefix(Rect rect, string label)
    {
        UISnapshot.RecordLabel(label, rect);
    }
}
