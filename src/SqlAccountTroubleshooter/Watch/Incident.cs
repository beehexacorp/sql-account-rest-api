using SqlAccountTroubleshooter.Core;

namespace SqlAccountTroubleshooter.Watch;

/// <summary>Small 30-second sample kept in the ring buffer. Only ids, counts, states and times.</summary>
public sealed record Sample(
    DateTimeOffset Time,
    bool? ApiRunning,
    int? ApiPid,
    List<int>? SqlaccPids,
    int? SqlaccEstablishedToFirebird,
    bool? FirebirdRunning,
    int? FirebirdPid,
    DateTimeOffset? FirebirdStart,
    double? MemoryAvailablePercent,
    bool ApiUninstalled = false,
    bool FirebirdUninstalled = false)
{
    public static Sample From(Snapshot s) => new(
        s.Time,
        s.ApiProcessRunning.Known ? s.ApiProcessRunning.Value : null,
        s.ApiPid.Known ? s.ApiPid.Value : null,
        s.Sqlacc.Known ? s.Sqlacc.Value!.Select(p => p.Pid).OrderBy(p => p).ToList() : null,
        s.SqlaccTcp.Known ? s.SqlaccTcp.Value!.Count(c => c.IsEstablished && c.RemotePort == s.FirebirdPort) : null,
        s.FirebirdServices.Known && s.FirebirdServices.Value!.Count > 0 ? s.FirebirdServices.Value.Any(f => f.State == ServiceRunState.Running) : null,
        s.FirebirdServices.Known ? s.FirebirdServices.Value!.Select(f => f.Pid).FirstOrDefault(p => p is not null) : null,
        s.FirebirdStartTime,
        s.MemoryAvailablePercent.Known ? s.MemoryAvailablePercent.Value : null,
        s.ApiServiceUninstalled,
        s.FirebirdServices.Known && s.FirebirdServices.Value!.Count == 0);
}

public sealed record TimelineEntry(DateTimeOffset Time, string Text);

public sealed class Incident
{
    public string Id { get; set; } = "";
    public string Reason { get; set; } = "";
    /// <summary>First failure of the streak (first connection error, or first sample with the process missing).</summary>
    public DateTimeOffset StartedAt { get; set; }
    /// <summary>When the threshold was reached and the incident was opened.</summary>
    public DateTimeOffset OpenedAt { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    public string? CloseReason { get; set; }
    /// <summary>Post-incident recording runs until this time (opened + 15 min), and longer while still open.</summary>
    public DateTimeOffset RecordUntil { get; set; }
    public Diagnosis? Diagnosis { get; set; }
    public Snapshot? OpenSnapshot { get; set; }
    public List<Sample> Samples { get; set; } = new();
    public List<ApiEvent> ApiEvents { get; set; } = new();
    public List<TimelineEntry> Timeline { get; set; } = new();
    public List<string> Changes { get; set; } = new();
    public List<string> Notes { get; set; } = new();
    public DateTimeOffset LastWritten { get; set; }
    /// <summary>True while the incident's connection-error failure is unresolved (cleared by a successful data query).</summary>
    public bool ConnectionFailure { get; set; }
    /// <summary>Every cause seen during the incident, each once; Reason is these joined.</summary>
    public List<string> Causes { get; set; } = new();
    /// <summary>Required processes currently counted as missing for this incident.</summary>
    public List<string> MissingProcesses { get; set; } = new();
    /// <summary>Samples/events at the head of the lists that belong to the hour before opening; kept when capping.</summary>
    public int PreSampleCount { get; set; }
    public int PreEventCount { get; set; }
    public int DroppedSamples { get; set; }
    public int DroppedApiEvents { get; set; }

    public bool IsOpen => ClosedAt is null;
}
