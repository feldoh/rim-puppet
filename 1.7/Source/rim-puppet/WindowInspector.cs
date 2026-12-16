using System.Collections.Generic;
using Verse;

namespace rim_puppet;

/// <summary>
/// Utilities for querying the RimWorld WindowStack and game state.
/// All methods MUST be called on the main thread.
/// </summary>
public static class WindowInspector
{
    public static List<object> GetWindows()
    {
        var result = new List<object>();
        if (Find.WindowStack == null) return result;

        foreach (var w in Find.WindowStack.Windows)
        {
            result.Add(new
            {
                type   = w.GetType().Name,
                x      = w.windowRect.x,
                y      = w.windowRect.y,
                width  = w.windowRect.width,
                height = w.windowRect.height
            });
        }
        return result;
    }

    public static bool IsWindowOpen(string typeName)
    {
        if (Find.WindowStack == null) return false;
        foreach (var w in Find.WindowStack.Windows)
            if (w.GetType().Name == typeName) return true;
        return false;
    }

    public static string GetProgramState()
        => Current.ProgramState.ToString();

    public static List<object> GetLoadedMods()
    {
        var result = new List<object>();
        foreach (var mod in LoadedModManager.RunningMods)
            result.Add(new { id = mod.PackageId, name = mod.Name, version = mod.ModMetaData?.ModVersion?.ToString() ?? "" });
        return result;
    }
}
