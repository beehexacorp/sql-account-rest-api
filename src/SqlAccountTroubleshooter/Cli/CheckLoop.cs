namespace SqlAccountTroubleshooter.Cli;

/// <summary>
/// Double-click mode: check, show, wait 60 s after the check ended, repeat until cancelled. A failing check shows an
/// error line and the loop goes on. Returns the exit code of the last check that completed (Failed if none did).
/// </summary>
public static class CheckLoop
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);

    /// <param name="check">One check; returns its exit code after drawing its screen.</param>
    /// <param name="showError">Draws the error line for a failed check (exception type only, never its message).</param>
    /// <param name="delay">Waiting between checks; injected so tests need no real time.</param>
    public static async Task<int> RunAsync(Func<CancellationToken, Task<int>> check, Action<Exception> showError,
        Func<TimeSpan, CancellationToken, Task> delay, CancellationToken ct)
    {
        var last = ExitCodes.Failed;
        while (!ct.IsCancellationRequested)
        {
            try { last = await check(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception e) { showError(e); }
            try { await delay(Interval, ct); }
            catch (OperationCanceledException) { break; }
        }
        return last;
    }
}
