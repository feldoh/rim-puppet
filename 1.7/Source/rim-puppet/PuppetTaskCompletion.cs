using System.Threading;

namespace rim_puppet;

/// <summary>
/// Thin wrapper around ManualResetEventSlim for synchronising HTTP-thread requests
/// that need a main-thread response. Avoids a dependency on System.Threading.Tasks.
/// </summary>
public class PuppetTaskCompletion
{
    readonly ManualResetEventSlim _event = new ManualResetEventSlim(false);

    public void SetComplete() => _event.Set();

    /// <returns>true if completed within the timeout; false on timeout.</returns>
    public bool Wait(int timeoutMs = 2000) => _event.Wait(timeoutMs);
}
