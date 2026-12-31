using SqlAccountTroubleshooter.Core;

namespace SqlAccountTroubleshooter.Watch;

public sealed class WatchOptions
{
    public TimeSpan SampleInterval { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan LogPollInterval { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan PreWindow { get; init; } = TimeSpan.FromMinutes(60);
    public TimeSpan PostWindow { get; init; } = TimeSpan.FromMinutes(15);
    public int ConnectionErrorThreshold { get; init; } = 3;
    public TimeSpan MissingThreshold { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>A missing process whose state stays unknown this long is no longer counted as missing.</summary>
    public TimeSpan UnknownResolveAfter { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>Routine changes are written at most this often; open, close and diagnosis are written at once.</summary>
    public TimeSpan SaveInterval { get; init; } = TimeSpan.FromSeconds(30);
    public int MaxApiEventsPerIncident { get; init; } = 5000;
    public int MaxSamplesPerIncident { get; init; } = 3000;
}

public interface IIncidentStore
{
    void Save(Incident incident);
    /// <summary>Incidents that were open, or still inside their post-recording window, when the tool stopped.</summary>
    List<Incident> LoadUnfinished(DateTimeOffset now);
}

/// <summary>
/// Keeps the last hour of samples and API responses. Opens an incident on 3 connection errors without a successful
/// data query between them, or a required process missing for over 60 s. One incident can carry both causes; it closes
/// when every cause is resolved: a successful data query for the connection failure, the process running again (or
/// becoming unobservable, said so) for a missing process. Material changes are saved at once, routine ones at most
/// every 30 s, so a reboot or service restart loses at most 30 s.
/// </summary>
public sealed class IncidentDetector
{
    private readonly WatchOptions _o;
    private readonly IIncidentStore _store;
    private readonly Func<CancellationToken, Task<Snapshot>> _fullCollect;
    private readonly Queue<Sample> _samples = new();
    private readonly Queue<ApiEvent> _events = new();
    private readonly Dictionary<string, DateTimeOffset> _missingSince = new();
    private readonly HashSet<string> _seenRunning = new();
    private readonly Dictionary<string, DateTimeOffset> _unknownSince = new();
    private int _streak;
    private DateTimeOffset _streakStart;
    private bool _compareOnNextSample;
    private bool _dirty;
    private DateTimeOffset _lastSave = DateTimeOffset.MinValue;

    public IncidentDetector(WatchOptions options, IIncidentStore store, Func<CancellationToken, Task<Snapshot>> fullCollect)
    {
        _o = options; _store = store; _fullCollect = fullCollect;
    }

    /// <summary>The open incident, or the closed one still inside its post window.</summary>
    public Incident? Current { get; private set; }
    public bool TcpSeen { get; set; }

    /// <summary>Continues an incident interrupted by a reboot or service restart.</summary>
    public void Recover(DateTimeOffset now, DateTimeOffset? bootTime)
    {
        var unfinished = _store.LoadUnfinished(now).OrderByDescending(i => i.OpenedAt).ToList();
        if (unfinished.Count == 0) return;
        Current = unfinished[0];
        var gapStart = Current.LastWritten;
        Current.Notes.Add($"Watch was not running from {Rules.Fmt(gapStart)} to {Rules.Fmt(now)}; data in that gap is missing");
        Current.Timeline.Add(new(now, "Watch resumed this incident after a restart"));
        if (bootTime is { } b && b > gapStart)
        {
            Current.Notes.Add($"Windows restarted at {Rules.Fmt(b)} during the incident");
            Current.Timeline.Add(new(b, "Windows started"));
        }
        if (Current.IsOpen)
        {
            if (Current.ConnectionFailure) { _streak = _o.ConnectionErrorThreshold; _streakStart = Current.StartedAt; }
            foreach (var name in Current.MissingProcesses) { _missingSince[name] = Current.StartedAt; _seenRunning.Add(name); }
        }
        SaveNow(now);
    }

    public async Task OnApiEventsAsync(IEnumerable<ApiEvent> events, CancellationToken ct)
    {
        foreach (var e in events)
        {
            _events.Enqueue(e);
            Prune(e.Time);
            if (Recording(e.Time)) AddEvent(Current!, e);

            switch (e.Outcome)
            {
                case ApiOutcome.ConnectionError:
                    if (_streak++ == 0) _streakStart = e.Time;
                    if (_streak < _o.ConnectionErrorThreshold) break;
                    if (Current is not { IsOpen: true })
                        await OpenAsync(connection: true, Array.Empty<string>(), _streakStart, e.Time, ct);
                    else if (!Current.ConnectionFailure)
                    {
                        // A process-missing incident now also has connection errors: record and diagnose them.
                        Current.ConnectionFailure = true;
                        UpdateReason(Current);
                        Current.Timeline.Add(new(e.Time, "Connection errors started during this incident"));
                        await DiagnoseAsync(Current, ct);
                    }
                    break;
                case ApiOutcome.Success when e.IsDataQuery:
                    _streak = 0;
                    if (Current is { IsOpen: true, ConnectionFailure: true })
                    {
                        Current.ConnectionFailure = false;
                        Current.Timeline.Add(new(e.Time, $"Successful {e.Method} {e.Path ?? "data query"} ({e.Status})"));
                        TryClose(e.Time, $"successful {e.Method} {e.Path ?? "data query"} ({e.Status})");
                    }
                    break;
                // Non-data successes and other errors (404, validation) neither resolve nor reset a connection failure.
            }
        }
        FlushIfDue(events.LastOrDefault()?.Time ?? DateTimeOffset.MinValue);
    }

    public async Task OnSampleAsync(Sample s, CancellationToken ct)
    {
        _samples.Enqueue(s);
        Prune(s.Time);
        if (s.SqlaccEstablishedToFirebird > 0) TcpSeen = true;

        if (Recording(s.Time))
        {
            AddSample(Current!, s);
            if (_compareOnNextSample && Current!.ClosedAt is { } closed && s.Time >= closed)
            {
                Current.Changes.AddRange(Compare(Current.Samples.LastOrDefault(x => x.Time <= Current.OpenedAt) ?? Current.Samples[0], s));
                _compareOnNextSample = false;
                SaveNow(s.Time);
            }
        }

        // Required processes: the API, and a local Firebird service once it has been seen running.
        Track("API", s.ApiRunning, s.ApiUninstalled, s.Time);
        Track("Firebird", s.FirebirdRunning, s.FirebirdUninstalled, s.Time);
        if (_compareOnNextSample && Current?.ClosedAt == s.Time)
        {
            // Closed by this very sample (process back): it already shows the new state.
            Current.Changes.AddRange(Compare(Current.Samples.LastOrDefault(x => x.Time <= Current.OpenedAt) ?? Current.Samples[0], s));
            _compareOnNextSample = false;
            SaveNow(s.Time);
        }

        var missing = _missingSince.Where(kv => s.Time - kv.Value >= _o.MissingThreshold).Select(kv => kv.Key).OrderBy(k => k).ToList();
        if (Current is { IsOpen: true })
        {
            var added = missing.Except(Current.MissingProcesses).ToList();
            if (added.Count > 0)
            {
                Current.MissingProcesses.AddRange(added);
                UpdateReason(Current);
                Current.Timeline.Add(new(s.Time, $"Required process missing: {string.Join(", ", added)}"));
                SaveNow(s.Time);
            }
        }
        else if (missing.Count > 0)
            await OpenAsync(connection: false, missing, missing.Min(m => _missingSince[m]), s.Time, ct);

        if (Current is not null)
        {
            FlushIfDue(s.Time);
            if (!Current.IsOpen && s.Time > Current.RecordUntil)
            {
                if (_dirty) SaveNow(s.Time);
                Current = null; // post window finished
            }
        }
    }

    /// <summary>Writes routine changes if the last write is at least SaveInterval old. Called once per watch tick.</summary>
    public void FlushIfDue(DateTimeOffset now)
    {
        if (Current is not null && _dirty && now - _lastSave >= _o.SaveInterval) SaveNow(now);
    }

    private bool Recording(DateTimeOffset t) => Current is not null && (Current.IsOpen || t <= Current.RecordUntil);

    private void Track(string name, bool? running, bool uninstalled, DateTimeOffset time)
    {
        if (running == true)
        {
            _seenRunning.Add(name);
            _missingSince.Remove(name);
            _unknownSince.Remove(name);
            Resolve(name, time, $"{name} running again");
            return;
        }
        if (running == false)
        {
            _unknownSince.Remove(name);
            if (name == "API" || _seenRunning.Contains(name)) _missingSince.TryAdd(name, time);
            return;
        }
        // Unknown: keep the missing-since time so one unreadable sample does not split an outage.
        if (!_missingSince.ContainsKey(name)) return;
        if (uninstalled)
        {
            _missingSince.Remove(name); _unknownSince.Remove(name);
            Resolve(name, time, $"{name} service was uninstalled");
            return;
        }
        _unknownSince.TryAdd(name, time);
        if (time - _unknownSince[name] >= _o.UnknownResolveAfter)
        {
            _missingSince.Remove(name); _unknownSince.Remove(name);
            Resolve(name, time, $"{name} state could not be observed for {_o.UnknownResolveAfter.TotalMinutes:0} minutes; no longer counted as missing");
        }
    }

    private void Resolve(string name, DateTimeOffset time, string why)
    {
        if (Current is not { IsOpen: true } || !Current.MissingProcesses.Remove(name)) return;
        Current.Timeline.Add(new(time, why));
        TryClose(time, why);
        if (Current.IsOpen) SaveNow(time);
    }

    private void TryClose(DateTimeOffset at, string why)
    {
        if (Current is not { IsOpen: true } || Current.ConnectionFailure || Current.MissingProcesses.Count > 0) { _dirty = true; return; }
        Current.ClosedAt = at;
        Current.CloseReason = why;
        Current.Timeline.Add(new(at, $"Incident closed: {why}"));
        // Keep recording at least two more samples so "what changed" (e.g. a new SQLACC PID) can be seen.
        var minUntil = at + 2 * _o.SampleInterval;
        if (Current.RecordUntil < minUntil) Current.RecordUntil = minUntil;
        _compareOnNextSample = true;
        SaveNow(at);
    }

    private async Task OpenAsync(bool connection, IReadOnlyList<string> missing, DateTimeOffset startedAt, DateTimeOffset openedAt, CancellationToken ct)
    {
        var incident = new Incident
        {
            Id = openedAt.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture),
            StartedAt = startedAt,
            OpenedAt = openedAt,
            RecordUntil = openedAt + _o.PostWindow,
            ConnectionFailure = connection,
            MissingProcesses = missing.ToList(),
            Samples = _samples.TakeLast(_o.MaxSamplesPerIncident / 2).ToList(),
            ApiEvents = _events.TakeLast(_o.MaxApiEventsPerIncident / 2).ToList(),
        };
        incident.PreSampleCount = incident.Samples.Count;
        incident.PreEventCount = incident.ApiEvents.Count;
        UpdateReason(incident);
        incident.Timeline.Add(new(startedAt, "First failure"));
        incident.Timeline.Add(new(openedAt, $"Incident opened: {incident.Reason}"));
        Current = incident;
        _compareOnNextSample = false;
        SaveNow(openedAt); // persist before the slow full collection
        await DiagnoseAsync(incident, ct);
    }

    private async Task DiagnoseAsync(Incident incident, CancellationToken ct)
    {
        var snapshot = await _fullCollect(ct);
        incident.OpenSnapshot = snapshot;
        incident.Diagnosis = Rules.Diagnose(new DiagnosisInput
        {
            Snapshot = snapshot,
            ApiEvents = _events.ToList(),
            ApiLogRead = true,
            SqlaccTcpSeenEarlier = TcpSeen,
        });
        incident.Timeline.Add(new(snapshot.Time, $"All layers captured: {incident.Diagnosis.Primary.Code} ({incident.Diagnosis.Primary.Confidence})"));
        SaveNow(snapshot.Time);
    }

    /// <summary>Adds the current causes to the incident's cause list (each once) and rebuilds Reason from it.</summary>
    private static void UpdateReason(Incident i)
    {
        foreach (var name in i.MissingProcesses)
            if (!i.Causes.Contains($"required process missing: {name}")) i.Causes.Add($"required process missing: {name}");
        const string conn = "3 connection-error responses without a successful data query";
        if (i.ConnectionFailure && !i.Causes.Contains(conn)) i.Causes.Add(conn);
        i.Reason = string.Join("; then ", i.Causes);
    }

    private void AddEvent(Incident i, ApiEvent e)
    {
        if (i.ApiEvents.Count > 0 && i.ApiEvents[^1] == e) return;
        i.ApiEvents.Add(e);
        if (i.ApiEvents.Count > _o.MaxApiEventsPerIncident) { i.ApiEvents.RemoveAt(Math.Min(i.PreEventCount, i.ApiEvents.Count - 1)); i.DroppedApiEvents++; }
        _dirty = true;
    }

    private void AddSample(Incident i, Sample s)
    {
        i.Samples.Add(s);
        if (i.Samples.Count > _o.MaxSamplesPerIncident) { i.Samples.RemoveAt(Math.Min(i.PreSampleCount, i.Samples.Count - 1)); i.DroppedSamples++; }
        _dirty = true;
    }

    private void SaveNow(DateTimeOffset at)
    {
        if (Current is null) return;
        if (at > Current.LastWritten) Current.LastWritten = at;
        _store.Save(Current);
        _lastSave = at;
        _dirty = false;
    }

    /// <summary>What changed between the start and the end of an incident, e.g. SQLACC got a new PID.</summary>
    public static List<string> Compare(Sample before, Sample after)
    {
        var changes = new List<string>();
        static string Pids(List<int>? p) => p is null ? "unknown" : p.Count == 0 ? "none" : string.Join(",", p);
        if (before.SqlaccPids is not null && after.SqlaccPids is not null && !before.SqlaccPids.SequenceEqual(after.SqlaccPids))
            changes.Add($"SQLACC PID changed {Pids(before.SqlaccPids)} → {Pids(after.SqlaccPids)}");
        if (before.ApiPid is not null && after.ApiPid is not null && before.ApiPid != after.ApiPid)
            changes.Add($"API PID changed {before.ApiPid} → {after.ApiPid}");
        if (before.FirebirdStart is not null && after.FirebirdStart is not null && before.FirebirdStart != after.FirebirdStart)
            changes.Add($"Firebird restarted at {Rules.Fmt(after.FirebirdStart.Value)}");
        if (changes.Count == 0) changes.Add("No change seen in API, SQLACC or Firebird processes");
        return changes;
    }

    private void Prune(DateTimeOffset now)
    {
        while (_samples.Count > 0 && now - _samples.Peek().Time > _o.PreWindow) _samples.Dequeue();
        while (_events.Count > 0 && now - _events.Peek().Time > _o.PreWindow) _events.Dequeue();
    }
}
