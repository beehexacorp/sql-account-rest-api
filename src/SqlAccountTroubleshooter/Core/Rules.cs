namespace SqlAccountTroubleshooter.Core;

public enum DiagnosisCode
{
    HEALTHY, TUNNEL_DOWN, API_PROCESS_DOWN, API_NOT_RESPONDING, COM_NOT_REGISTERED, SQLACC_NOT_RUNNING, SQLACC_HUNG,
    LOGIN_INVALID, DB_SESSION_STALE, FIREBIRD_DOWN, FIREBIRD_PORT_UNREACHABLE, REQUEST_ERROR_ONLY, NO_TRAFFIC, UNKNOWN,
}

public enum TriggerCode
{
    FIREBIRD_RESTARTED, HOST_REBOOTED, HOST_SLEPT, WINDOWS_UPDATE, APP_POOL_RECYCLED, DISK_FULL, MEMORY_LOW, TRIGGER_UNKNOWN,
}

public sealed record Trigger(TriggerCode Code, Confidence Confidence, string Evidence);

public sealed record Finding(DiagnosisCode Code, Confidence Confidence, string Layer, List<string> Evidence);

public sealed class Diagnosis
{
    public required Finding Primary { get; init; }
    public List<Finding> Others { get; init; } = new();
    public List<Trigger> Triggers { get; init; } = new();
    public DateTimeOffset? FailureStart { get; init; }
    /// <summary>True when no successful query precedes the failure in the readable log: the failure began before FailureStart.</summary>
    public bool FailureStartIsLowerBound { get; init; }
    public DateTimeOffset? FailureEnd { get; init; }
    public DateTimeOffset? LastSuccess { get; init; }
    public List<string> NotChecked { get; init; } = new();
    public int ResponsesInWindow { get; init; }
}

public sealed class DiagnosisInput
{
    public required Snapshot Snapshot { get; init; }
    /// <summary>API responses in the window being judged, oldest first.</summary>
    public IReadOnlyList<ApiEvent> ApiEvents { get; init; } = Array.Empty<ApiEvent>();
    /// <summary>True when the API log was found and read; false means log-based layers are unknown.</summary>
    public bool ApiLogRead { get; init; }
    /// <summary>True when an ESTABLISHED SQLACC→Firebird TCP connection was observed earlier in this watch.</summary>
    public bool SqlaccTcpSeenEarlier { get; init; }
}

/// <summary>Pure diagnosis rules (spec section 3 and 4.3). No I/O.</summary>
public static class Rules
{
    public static Diagnosis Diagnose(DiagnosisInput input)
    {
        var s = input.Snapshot;
        var findings = new List<Finding>();
        var notChecked = CollectNotChecked(s, input.ApiLogRead);
        var events = input.ApiEvents;

        // The failure is the run of connection/login errors after the last successful data query.
        // Other errors (404, validation) neither resolve nor hide it.
        var lastSuccess = events.LastOrDefault(e => e.Outcome == ApiOutcome.Success && e.IsDataQuery);
        var streakErrors = events.Where(e => (lastSuccess is null || e.Time > lastSuccess.Time)
                                             && e.Outcome is ApiOutcome.ConnectionError or ApiOutcome.LoginError).ToList();
        var latestError = streakErrors.LastOrDefault();
        var failureStart = streakErrors.FirstOrDefault()?.Time;

        // Process and endpoint layers.
        if (s.Tunnel.Is(t => t == ServiceRunState.Stopped))
            findings.Add(new(DiagnosisCode.TUNNEL_DOWN, Confidence.Confirmed, "Tunnel", new() { "cloudflared is installed but not running" }));
        if (s.ApiProcessRunning.Is(r => !r))
            findings.Add(new(DiagnosisCode.API_PROCESS_DOWN, Confidence.Confirmed, "API", new() { "API process/service/app pool is not running" }));
        else if (s.ApiResponds.Is(r => !r))
            findings.Add(new(DiagnosisCode.API_NOT_RESPONDING, s.ApiPortFromEvidence ? Confidence.Confirmed : Confidence.Likely, "API",
                new() { s.ApiPortFromEvidence ? "GET /swagger/index.html did not answer" : "GET /swagger/index.html did not answer on the default ports (5280, 5000); the real port was not found" }));
        if (s.ComRegistered.Is(r => !r))
            findings.Add(new(DiagnosisCode.COM_NOT_REGISTERED, Confidence.Confirmed, "COM", new() { "SQLAcc.BizApp is not registered in the registry" }));
        if (s.Sqlacc.Is(l => l.Any(p => p.Responding == false)))
            findings.Add(new(DiagnosisCode.SQLACC_HUNG, Confidence.Likely, "SQLACC", new() { "Windows reports an SQLACC process as not responding" }));

        // Log-based layers.
        if (latestError?.Outcome == ApiOutcome.LoginError)
            findings.Add(new(DiagnosisCode.LOGIN_INVALID, Confidence.Confirmed, "Login",
                new() { $"Latest failure at {Fmt(latestError.Time)}: {latestError.Error}" }));
        else if (latestError?.Outcome == ApiOutcome.ConnectionError)
            findings.Add(ConnectionBranch(input, streakErrors, notChecked));

        var otherErrors = events.Where(e => e.Outcome == ApiOutcome.OtherError).ToList();
        if (findings.Count == 0 && otherErrors.Count > 0)
        {
            var successAfter = lastSuccess is not null && lastSuccess.Time > otherErrors[^1].Time;
            findings.Add(new(DiagnosisCode.REQUEST_ERROR_ONLY, successAfter ? Confidence.Likely : Confidence.Unclear, "Request",
                new() { $"{otherErrors.Count} request(s) failed with a non-connection error; " +
                        (successAfter ? $"a later data query succeeded at {Fmt(lastSuccess!.Time)}" : "no data query succeeded after the last of them") }));
        }
        // Connection errors that already recovered are request-level noise, not a broken session.
        if (findings.Count == 0 && events.Any(e => e.Outcome == ApiOutcome.ConnectionError))
            findings.Add(new(DiagnosisCode.REQUEST_ERROR_ONLY, Confidence.Likely, "Request",
                new() { $"Connection errors occurred but a later data query succeeded at {Fmt(lastSuccess!.Time)}" }));

        if (findings.Count == 0)
        {
            if (!input.ApiLogRead)
                findings.Add(new(DiagnosisCode.UNKNOWN, Confidence.Unclear, "API log", new() { "The API log could not be read, so real requests cannot be judged" }));
            else if (events.Count == 0)
                findings.Add(new(DiagnosisCode.NO_TRAFFIC, Confidence.Unclear, "API log", new() { "No API responses in the window: the passive check cannot say the API is healthy" }));
            else if (notChecked.Count > 0 && lastSuccess is null)
                findings.Add(new(DiagnosisCode.UNKNOWN, Confidence.Unclear, "API", new() { "No successful data query in the window" }));
            else if (lastSuccess is null)
                findings.Add(new(DiagnosisCode.NO_TRAFFIC, Confidence.Unclear, "API log", new() { "Only non-data requests (app, history, hub) in the window: they do not prove the database session works" }));
            else
                findings.Add(new(DiagnosisCode.HEALTHY, Confidence.Confirmed, "API", new() { $"Last successful data query at {Fmt(lastSuccess.Time)}" }));
        }

        var primary = findings.OrderBy(Severity).First();
        var isFailure = primary.Code is not (DiagnosisCode.HEALTHY or DiagnosisCode.NO_TRAFFIC or DiagnosisCode.REQUEST_ERROR_ONLY);
        return new Diagnosis
        {
            Primary = primary,
            Others = findings.Where(f => f != primary).ToList(),
            Triggers = isFailure ? FindTriggers(s, failureStart, lastSuccess?.Time) : new(),
            FailureStart = isFailure ? failureStart : null,
            FailureStartIsLowerBound = isFailure && failureStart is not null && lastSuccess is null,
            LastSuccess = lastSuccess?.Time,
            NotChecked = notChecked,
            ResponsesInWindow = events.Count,
        };
    }

    /// <summary>Section 3: the API reports a connection error. Decide between stale session, Firebird down and unknown.</summary>
    private static Finding ConnectionBranch(DiagnosisInput input, List<ApiEvent> streakErrors, List<string> notChecked)
    {
        var s = input.Snapshot;
        var ev = new List<string>
        {
            $"{streakErrors.Count(e => e.Outcome == ApiOutcome.ConnectionError)} connection error(s) since {Fmt(streakErrors.First().Time)}, latest at {Fmt(streakErrors.Last().Time)}",
        };
        const string layer = "DB session";

        if (s.Sqlacc.Is(l => l.Count == 0))
            return new(DiagnosisCode.SQLACC_NOT_RUNNING, Confidence.Likely, "SQLACC", ev.Append("No SQLACC process is running").ToList());

        if (s.IsEmbedded)
            // No server, port or session to go stale: FIREBIRD_DOWN, PORT_UNREACHABLE and DB_SESSION_STALE do not apply.
            return new(DiagnosisCode.UNKNOWN, Confidence.Unclear, layer, ev
                .Append("The database runs inside SQL Account (embedded Firebird: engine DLL loaded in SQLACC, no TCP connection to a Firebird port)")
                .Append("This error text normally comes from a client/server connection, so its cause here is not known").ToList());

        if (!s.FirebirdAnswers.Known)
            return new(DiagnosisCode.UNKNOWN, Confidence.Unclear, layer, ev.Append($"Firebird handshake not available: {s.FirebirdAnswers.UnknownReason}").ToList());

        var assumedTarget = s.FirebirdTarget == FirebirdTargetSource.DefaultLocal;
        if (assumedTarget)
        {
            ev.Add("The database server address is not known; 127.0.0.1 was tried, so Firebird results below may describe a different server");
            notChecked.Add("Database server address: no SQLACC connection observed and no FirebirdHost setting");
        }
        var local = s.LocalFirebirdIsTheServer;

        if (s.FirebirdAnswers.Value == false)
        {
            ev.Add($"Firebird did not answer on port {s.FirebirdPort}");
            var conf = assumedTarget ? Confidence.Likely : Confidence.Confirmed;
            if (local && s.FirebirdServices.Is(l => l.Count > 0 && l.All(x => x.State != ServiceRunState.Running)))
                return new(DiagnosisCode.FIREBIRD_DOWN, conf, "Firebird", ev.Append("The Firebird service on this machine is stopped").ToList());
            if (local && s.FirebirdServices.Is(l => l.Any(x => x.State == ServiceRunState.Running)))
                return new(DiagnosisCode.FIREBIRD_PORT_UNREACHABLE, Confidence.Likely, "Firebird", ev.Append("The Firebird service runs but its port does not answer").ToList());
            if (assumedTarget)
                return new(DiagnosisCode.UNKNOWN, Confidence.Unclear, layer, ev);
            return new(s.FirebirdIsLocal.Is(l => !l) ? DiagnosisCode.FIREBIRD_PORT_UNREACHABLE : DiagnosisCode.FIREBIRD_DOWN, Confidence.Likely, "Firebird", ev);
        }

        ev.Add("Firebird answers the handshake (this proves the server responds, not that the database file opens)");
        var fbStart = local ? s.FirebirdStartTime : null;
        var sqlaccStart = s.SqlaccStartTime;
        var established = s.SqlaccTcp.Known
            ? s.SqlaccTcp.Value!.Where(c => c.IsEstablished && c.RemotePort == s.FirebirdPort).ToList()
            : null;
        if (fbStart is not null && sqlaccStart is not null && fbStart > sqlaccStart)
        {
            var restartFact = $"Firebird started at {Fmt(fbStart.Value)}, after SQLACC started at {Fmt(sqlaccStart.Value)}";
            if (established is { Count: > 0 })
                // Rows 1 and 4 both match: SQLACC may already have reconnected to the new process.
                return new(DiagnosisCode.DB_SESSION_STALE, Confidence.Likely, layer,
                    ev.Append(restartFact).Append($"but SQLACC has {established.Count} established TCP connection(s) to port {s.FirebirdPort} now, possibly a new one").ToList());
            return new(DiagnosisCode.DB_SESSION_STALE, Confidence.Confirmed, layer,
                ev.Append(restartFact + ": SQLACC holds a connection to the old Firebird process").ToList());
        }
        if (fbStart is null)
            notChecked.Add("Firebird start time (the database is on another machine, its location is unknown, or the service could not be read), so \"Firebird restarted after SQLACC\" cannot be tested");

        if (established is null)
        {
            ev.Add($"SQLACC TCP table not available: {s.SqlaccTcp.UnknownReason}");
            return new(DiagnosisCode.UNKNOWN, Confidence.Unclear, layer, ev);
        }
        if (established.Count > 0)
            return new(DiagnosisCode.UNKNOWN, Confidence.Unclear, layer,
                ev.Append($"SQLACC still has {established.Count} established TCP connection(s) to port {s.FirebirdPort}; not enough evidence").ToList());
        if (input.SqlaccTcpSeenEarlier)
            return new(DiagnosisCode.DB_SESSION_STALE, Confidence.Likely, layer,
                ev.Append($"SQLACC had a TCP connection to port {s.FirebirdPort} earlier in this watch and now has none: look at network, sleep, firewall").ToList());
        notChecked.Add("Whether SQLACC lost its TCP connection: no SQLACC→Firebird TCP connection was observed earlier (local/embedded connection or watch not running)");
        return new(DiagnosisCode.UNKNOWN, Confidence.Unclear, layer, ev.Append("SQLACC has no TCP connection to Firebird now, but none was seen earlier either").ToList());
    }

    /// <summary>A Windows or Firebird event is a trigger only when it falls between the last success (or SQLACC start) and the failure.</summary>
    public static List<Trigger> FindTriggers(Snapshot s, DateTimeOffset? failureStart, DateTimeOffset? lastSuccess)
    {
        var triggers = new List<Trigger>();
        var lower = lastSuccess ?? s.SqlaccStartTime;
        var upper = failureStart ?? s.Time;

        if (lower is not null)
        {
            if (s.LocalFirebirdIsTheServer && s.FirebirdStartTime is { } fb && fb > lower && fb <= upper)
                triggers.Add(new(TriggerCode.FIREBIRD_RESTARTED, Confidence.Confirmed, $"Firebird process started at {Fmt(fb)}"));
            if (s.BootTime.Known && s.BootTime.Value > lower && s.BootTime.Value <= upper)
                triggers.Add(new(TriggerCode.HOST_REBOOTED, Confidence.Confirmed, $"Windows booted at {Fmt(s.BootTime.Value)}"));
            if (s.Events.Known)
            {
                foreach (var e in s.Events.Value!.Where(e => e.Time > lower && e.Time <= upper).OrderBy(e => e.Time))
                {
                    TriggerCode? code = e.Kind switch
                    {
                        HostEventKind.HostSlept or HostEventKind.HostResumed => TriggerCode.HOST_SLEPT,
                        HostEventKind.HostRebooted or HostEventKind.UnexpectedShutdown => TriggerCode.HOST_REBOOTED,
                        HostEventKind.WindowsUpdate => TriggerCode.WINDOWS_UPDATE,
                        HostEventKind.AppPoolRecycled => TriggerCode.APP_POOL_RECYCLED,
                        HostEventKind.FirebirdServiceStopped or HostEventKind.FirebirdServiceStarted or HostEventKind.FirebirdServiceCrashed or HostEventKind.FirebirdCrashed => TriggerCode.FIREBIRD_RESTARTED,
                        _ => null,
                    };
                    if (code is { } c && triggers.All(t => t.Code != c))
                        triggers.Add(new(c, Confidence.Likely, $"{e.Kind} ({e.Source} {e.EventId}) at {Fmt(e.Time)}"));
                }
            }
        }

        if (s.Disks.Is(d => d.Any(x => x.TotalBytes > 0 && (x.FreeBytes < 500L * 1024 * 1024 || x.FreeBytes * 100 < x.TotalBytes))))
            triggers.Add(new(TriggerCode.DISK_FULL, Confidence.Likely, "A fixed drive has less than 500 MB or 1% free"));
        if (s.MemoryAvailablePercent.Is(m => m < 5))
            triggers.Add(new(TriggerCode.MEMORY_LOW, Confidence.Likely, $"Only {s.MemoryAvailablePercent.Value:0.#}% physical memory available"));

        if (triggers.Count == 0)
            triggers.Add(new(TriggerCode.TRIGGER_UNKNOWN, Confidence.Unclear,
                lower is null ? "No last success or SQLACC start time to order events against" : "No event between the last success and the failure"));
        return triggers;
    }

    private static List<string> CollectNotChecked(Snapshot s, bool apiLogRead)
    {
        var list = new List<string>();
        void Add<T>(string name, Fact<T> f) { if (!f.Known) list.Add($"{name}: {f.UnknownReason}"); }
        if (!apiLogRead) list.Add("API log: not found or not readable (run as Administrator, or pass --log-dir <folder>)");
        Add("Tunnel (cloudflared)", s.Tunnel);
        Add("API process", s.ApiProcessRunning);
        Add("API endpoint", s.ApiResponds);
        Add("COM registration", s.ComRegistered);
        Add("SQLACC processes", s.Sqlacc);
        if (!s.IsEmbedded) // embedded: no server, port or TCP to check (not applicable, not "could not check")
        {
            Add("SQLACC TCP connections", s.SqlaccTcp);
            Add("Firebird services", s.FirebirdServices);
            Add("Firebird handshake", s.FirebirdAnswers);
        }
        // Location matters only when no SQLACC→Firebird connection is visible (else client/server is already shown).
        if (!s.IsEmbedded && !s.SqlaccTcp.Is(l => l.Any(c => c.IsEstablished && c.RemotePort == s.FirebirdPort)))
            Add("Firebird location (embedded or server)", s.FirebirdEmbedded);
        Add("Boot time", s.BootTime);
        Add("Disks", s.Disks);
        Add("Memory", s.MemoryAvailablePercent);
        Add("Windows events", s.Events);
        Add("firebird.log", s.FirebirdLog);
        list.AddRange(s.CollectorNotes);
        return list;
    }

    private static int Severity(Finding f) => f.Code switch
    {
        DiagnosisCode.API_PROCESS_DOWN => 0,
        DiagnosisCode.API_NOT_RESPONDING => 1,
        DiagnosisCode.COM_NOT_REGISTERED => 2,
        DiagnosisCode.FIREBIRD_DOWN => 3,
        DiagnosisCode.FIREBIRD_PORT_UNREACHABLE => 4,
        DiagnosisCode.DB_SESSION_STALE => 5,
        DiagnosisCode.LOGIN_INVALID => 6,
        DiagnosisCode.SQLACC_NOT_RUNNING => 7,
        DiagnosisCode.SQLACC_HUNG => 8,
        DiagnosisCode.UNKNOWN => 9,
        DiagnosisCode.TUNNEL_DOWN => 10,
        DiagnosisCode.REQUEST_ERROR_ONLY => 11,
        DiagnosisCode.NO_TRAFFIC => 12,
        _ => 13,
    };

    public static string Fmt(DateTimeOffset t) => t.ToString("yyyy-MM-dd HH:mm:ss zzz", System.Globalization.CultureInfo.InvariantCulture);
}
