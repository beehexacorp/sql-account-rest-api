using SqlAccountTroubleshooter.Collectors;
using SqlAccountTroubleshooter.Core;

namespace SqlAccountTroubleshooter.Watch;

/// <summary>The watch loop: tail the API log every 5 s, sample every 30 s, feed the detector, save state.</summary>
public sealed class Watcher
{
    private readonly ISystemCollector _collector;
    private readonly FileIncidentStore _store;
    private readonly WatchOptions _options;
    private readonly Action<string> _log;

    public Watcher(ISystemCollector collector, FileIncidentStore store, WatchOptions options, Action<string> log)
    {
        _collector = collector; _store = store; _options = options; _log = log;
    }

    /// <summary>
    /// A faulted watch loop must end the service with a failure (exit code 1), so Windows shows it stopped and the
    /// recovery actions restart it, instead of it showing Running while recording nothing.
    /// </summary>
    public static Task ExitOnFault(Task run, Action<int> exit) =>
        run.ContinueWith(t => { if (t.IsFaulted) exit(1); }, TaskScheduler.Default);

    public async Task RunAsync(CancellationToken ct)
    {
        _store.EnsureCreated();
        var detector = new IncidentDetector(_options, _store,
            c => _collector.FullAsync(DateTimeOffset.Now - TimeSpan.FromHours(2), c));
        var state = _store.LoadState();
        detector.TcpSeen = state?.TcpSeen ?? false;
        var endpoint = state?.FirebirdEndpoint;
        _collector.RememberedEndpoint = endpoint;
        _collector.RememberedApi = state?.Api;
        var api = state?.Api; // a hand-run API seen before a watch restart

        var first = await _collector.SampleAsync(ct);
        detector.Recover(DateTimeOffset.Now, first.BootTime.Known ? first.BootTime.Value : null);
        if (detector.Current is not null) _log($"resumed incident {detector.Current.Id}");

        ApiLogReader? reader = null;
        var nextDiscovery = DateTimeOffset.MinValue;
        var nextSample = DateTimeOffset.MinValue;
        var nextRetention = DateTimeOffset.MinValue;

        while (!ct.IsCancellationRequested)
        {
            var now = DateTimeOffset.Now;
            try
            {
                // Re-resolve the log folder every 10 minutes: the API may move (reinstall, service vs. startup) and the
                // folder with the newest log wins.
                if (now >= nextDiscovery)
                {
                    var dir = ApiInstall.PickLogDir(_collector.CandidateLogDirs());
                    if (dir is not null && !string.Equals(dir, reader?.Directory, StringComparison.OrdinalIgnoreCase))
                    {
                        var firstReader = reader is null;
                        reader = new ApiLogReader(dir);
                        if (firstReader) reader.Restore(state?.LogFile, state?.Position ?? 0);
                        else reader.SeekToEnd();
                        _log("API log found");
                    }
                    nextDiscovery = now.AddMinutes(reader is null ? 5 : 10);
                }
                if (reader is not null) await detector.OnApiEventsAsync(reader.Poll(), ct);

                if (now >= nextSample)
                {
                    var snap = await _collector.SampleAsync(ct);
                    await detector.OnSampleAsync(Sample.From(snap), ct);
                    if (_collector.LastObservedEndpoint is { } seen) endpoint = _collector.RememberedEndpoint = seen;
                    api = _collector.RememberedApi; // set, kept or cleared by the sample
                    nextSample = now + _options.SampleInterval;
                }
                detector.FlushIfDue(now);
                _store.SaveState(new WatchState(reader?.CurrentFile, reader?.Position ?? 0, detector.TcpSeen, endpoint, api));

                if (now >= nextRetention)
                {
                    _store.ApplyRetention(DateTime.UtcNow, detector.Current?.Id);
                    nextRetention = now.AddHours(1);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception e) { _log($"watch step failed: {e.GetType().Name}"); } // keep watching

            try { await Task.Delay(_options.LogPollInterval, ct); }
            catch (OperationCanceledException) { break; }
        }
    }
}
