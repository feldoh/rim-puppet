using System.Collections.Concurrent;

namespace rim_puppet;

/// <summary>
/// Thread-safe store of pending synthetic button-click requests.
/// The HTTP thread enqueues clicks by label; the Harmony prefix on
/// Widgets.ButtonText consumes them on the main thread each frame.
/// </summary>
public static class PendingClicks
{
    // label → remaining click count (usually 1)
    static readonly ConcurrentDictionary<string, int> _pending =
        new ConcurrentDictionary<string, int>();

    /// <summary>Called from the HTTP thread to request a click.</summary>
    public static void Enqueue(string label)
        => _pending.AddOrUpdate(label, 1, (_, n) => n + 1);

    /// <summary>
    /// Called from the Harmony prefix (main thread). Returns true and
    /// decrements the counter if a click is pending for this label.
    /// </summary>
    public static bool TryConsume(string label)
    {
        if (!_pending.TryGetValue(label, out int count) || count <= 0)
            return false;

        if (count == 1)
            _pending.TryRemove(label, out _);
        else
            _pending[label] = count - 1;

        return true;
    }

    public static void Clear() => _pending.Clear();
}
