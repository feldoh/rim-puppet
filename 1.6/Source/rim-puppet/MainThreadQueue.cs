using System;
using System.Collections.Concurrent;
using UnityEngine;

namespace rim_puppet;

/// <summary>
/// Thread-safe queue of actions to be executed on Unity's main thread.
/// Drained by PuppetUpdater.Update() every frame — works at the main menu,
/// during loading, and in-game (unlike GameComponent which requires an active save).
/// </summary>
public static class MainThreadQueue
{
    static readonly ConcurrentQueue<Action> _queue = new ConcurrentQueue<Action>();

    /// <summary>Enqueue an action to run on the main thread next frame.</summary>
    public static void Enqueue(Action action) => _queue.Enqueue(action);

    /// <summary>
    /// Enqueue a main-thread action and block the calling thread until it completes
    /// (or times out). Used by HTTP route handlers that need main-thread data.
    /// </summary>
    public static bool EnqueueAndWait(Action action, int timeoutMs = 2000)
    {
        var completion = new PuppetTaskCompletion();
        _queue.Enqueue(() =>
        {
            try { action(); }
            finally { completion.SetComplete(); }
        });
        return completion.Wait(timeoutMs);
    }

    // Drained each frame by PuppetUpdater — internal so only PuppetUpdater calls it.
    internal static void Drain(int maxPerFrame = 20)
    {
        for (int i = 0; i < maxPerFrame && _queue.TryDequeue(out var action); i++)
        {
            try { action(); }
            catch (Exception e) { ModLog.Error("MainThreadQueue action threw", e); }
        }
    }
}

/// <summary>
/// MonoBehaviour attached to a persistent DontDestroyOnLoad GameObject.
/// Runs every Unity frame regardless of game state (menu, loading, playing).
/// Drains MainThreadQueue and flips the UISnapshot double-buffer.
/// </summary>
public class PuppetUpdater : MonoBehaviour
{
    void Update()
    {
        MainThreadQueue.Drain();
        UISnapshot.Flip();
        UserSignal.PollInput();
    }

    void OnGUI()
    {
        UserSignal.DrawOverlay();
    }
}
