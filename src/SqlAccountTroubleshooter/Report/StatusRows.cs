using SqlAccountTroubleshooter.Core;

namespace SqlAccountTroubleshooter.Report;

public enum RowStatus { Ok, Warn, Fail, Unknown, NotApplicable }

/// <summary>One layer of the check: built once, shown by both the HTML report and the console.</summary>
public sealed record StatusRow(string Name, RowStatus Status, string Text);

/// <summary>
/// Layer rows from the snapshot and the diagnosis. Meanings come from Rules: a fact that was not collected is always
/// Unknown, never Ok; things that are normal (SQLACC not running while the API is healthy, no cloudflared, no local
/// Firebird service when the database is elsewhere) are not failures. Thresholds are only those Rules already uses.
/// </summary>
public static class StatusRows
{
    public static string Label(RowStatus s) => s switch
    {
        RowStatus.Ok => "[ OK ]",
        RowStatus.Warn => "[WARN]",
        RowStatus.Fail => "[FAIL]",
        RowStatus.Unknown => "[ ?? ]",
        _ => "[ -- ]",
    };

    private static string T(DateTimeOffset? t) => t is null ? "-" : Rules.Fmt(t.Value);
    private static StatusRow Unknown<T>(string name, Fact<T> f) => new(name, RowStatus.Unknown, $"không rõ / unknown: {f.UnknownReason}");

    public static List<StatusRow> Build(CheckResult r)
    {
        var s = r.Snapshot;
        var d = r.Diagnosis;
        var code = d.Primary.Code;
        var rows = new List<StatusRow>();
        void Add(string name, RowStatus st, string text) => rows.Add(new(name, st, text));

        // API → database, from the diagnosis over real requests; agrees with the primary code.
        if (d.FailureStart is not null)
            Add("API → database", RowStatus.Fail, $"failing since {(d.FailureStartIsLowerBound ? "before " : "")}{T(d.FailureStart)} ({code})");
        else if (code == DiagnosisCode.REQUEST_ERROR_ONLY)
            Add("API → database", RowStatus.Warn, "some requests fail; others succeed" + (d.LastSuccess is null ? "" : $", last success {T(d.LastSuccess)}"));
        else if (code == DiagnosisCode.HEALTHY)
            Add("API → database", RowStatus.Ok, $"succeeding, last success {T(d.LastSuccess)}");
        else if (!r.ApiLogFound)
            Add("API → database", RowStatus.Unknown, "API log not found: requests cannot be judged");
        else
            Add("API → database", RowStatus.Unknown, d.LastSuccess is null ? "no data query in the window (no traffic)" : $"no failing request; last success {T(d.LastSuccess)}");

        // Tunnel: not installed is normal (the API may not be exposed through cloudflared); stopped is TUNNEL_DOWN.
        if (!s.Tunnel.Known) rows.Add(Unknown("Tunnel (cloudflared)", s.Tunnel));
        else Add("Tunnel (cloudflared)", s.Tunnel.Value switch
            {
                ServiceRunState.Running => RowStatus.Ok,
                ServiceRunState.Stopped => RowStatus.Fail,
                _ => RowStatus.NotApplicable,
            }, s.Tunnel.Value switch
            {
                ServiceRunState.Running => "running",
                ServiceRunState.Stopped => "installed but NOT running",
                _ => "not installed on this machine",
            });

        if (!s.ApiDeployment.Known) rows.Add(Unknown("API install", s.ApiDeployment));
        else Add("API install", RowStatus.Ok, s.ApiDeployment.Value!);

        if (!s.ApiProcessRunning.Known) rows.Add(Unknown("API process", s.ApiProcessRunning));
        else Add("API process", s.ApiProcessRunning.Value ? RowStatus.Ok : RowStatus.Fail, s.ApiProcessRunning.Value ? "running" : "NOT running");

        if (!s.ApiResponds.Known) rows.Add(Unknown("API endpoint (GET /swagger)", s.ApiResponds));
        else if (s.ApiResponds.Value) Add("API endpoint (GET /swagger)", RowStatus.Ok, "answers");
        else Add("API endpoint (GET /swagger)", s.ApiPortFromEvidence ? RowStatus.Fail : RowStatus.Warn,
            s.ApiPortFromEvidence ? "NO answer" : "NO answer on the default ports; the real port was not found");

        if (!s.ComRegistered.Known) rows.Add(Unknown("COM SQLAcc.BizApp", s.ComRegistered));
        else Add("COM SQLAcc.BizApp", s.ComRegistered.Value ? RowStatus.Ok : RowStatus.Fail, s.ComRegistered.Value ? "registered (object not created)" : "NOT registered");

        // SQLACC not running is normal: the API starts it when needed. It fails only with SQLACC_NOT_RUNNING / hung.
        if (!s.Sqlacc.Known) rows.Add(Unknown("SQLACC", s.Sqlacc));
        else if (s.Sqlacc.Value!.Any(p => p.Responding == false))
            Add("SQLACC", RowStatus.Fail, string.Join(", ", s.Sqlacc.Value!.Select(p =>
                $"PID {p.Pid} since {T(p.StartTime)}{(p.Responding == false ? " NOT responding" : "")}")));
        else if (s.Sqlacc.Value!.Count == 0)
            Add("SQLACC", code == DiagnosisCode.SQLACC_NOT_RUNNING ? RowStatus.Fail : RowStatus.Ok,
                code == DiagnosisCode.SQLACC_NOT_RUNNING ? "not running while the API reports connection errors" : "not running (the API starts it when needed)");
        else Add("SQLACC", RowStatus.Ok, string.Join(", ", s.Sqlacc.Value!.Select(p => $"PID {p.Pid} since {T(p.StartTime)}")));

        AddFirebird(r, rows);

        if (!s.ProbeQuerySucceeded.Known)
        {
            if (s.ProbeQuerySucceeded.UnknownReason == Snapshot.ProbeNotUsed) Add("Probe query", RowStatus.NotApplicable, "not requested (--probe-query)");
            else rows.Add(Unknown("Probe query", s.ProbeQuerySucceeded));
        }
        else Add("Probe query", s.ProbeQuerySucceeded.Value ? RowStatus.Ok : RowStatus.Fail, s.ProbeQuerySucceeded.Value ? "succeeded" : "FAILED");

        if (!s.BootTime.Known) rows.Add(Unknown("Windows boot", s.BootTime));
        else Add("Windows boot", RowStatus.Ok, T(s.BootTime.Value));

        // Rules' DISK_FULL threshold: less than 500 MB or 1% free on a drive.
        if (!s.Disks.Known) rows.Add(Unknown("Disks", s.Disks));
        else Add("Disks", s.Disks.Value!.Any(x => x.TotalBytes > 0 && (x.FreeBytes < 500L * 1024 * 1024 || x.FreeBytes * 100 < x.TotalBytes)) ? RowStatus.Warn : RowStatus.Ok,
            string.Join(", ", s.Disks.Value!.Select(x => $"{x.Drive} {x.FreeBytes / (1024 * 1024 * 1024.0):0.0} GB free")));

        // Rules' MEMORY_LOW threshold: under 5% physical memory available.
        if (!s.MemoryAvailablePercent.Known) rows.Add(Unknown("Memory available", s.MemoryAvailablePercent));
        else Add("Memory available", s.MemoryAvailablePercent.Value < 5 ? RowStatus.Warn : RowStatus.Ok, $"{s.MemoryAvailablePercent.Value:0.#}%");
        return rows;
    }

    private static void AddFirebird(CheckResult r, List<StatusRow> rows)
    {
        var s = r.Snapshot;
        var code = r.Diagnosis.Primary.Code;
        void Add(string name, RowStatus st, string text) => rows.Add(new(name, st, text));
        const string na = "not applicable: the database runs inside SQL Account (embedded Firebird)";
        var connected = s.SqlaccTcp.Is(l => l.Any(c => c.IsEstablished && c.RemotePort == s.FirebirdPort));

        if (s.IsEmbedded) Add("Firebird location", RowStatus.Ok, "embedded in SQL Account (engine DLL loaded, no TCP to a Firebird port)");
        else if (s.FirebirdEmbedded.Known || connected) Add("Firebird location", RowStatus.Ok, "server (client/server)");
        else rows.Add(Unknown("Firebird location", s.FirebirdEmbedded));

        if (s.IsEmbedded)
        {
            foreach (var n in new[] { "SQLACC → Firebird TCP", "Firebird service", "Firebird answers", "Database on this machine" })
                Add(n, RowStatus.NotApplicable, na);
            return;
        }

        if (!s.SqlaccTcp.Known) rows.Add(Unknown("SQLACC → Firebird TCP", s.SqlaccTcp));
        else
        {
            // Each connection: PID, remote port, state (never the remote address).
            var list = s.SqlaccTcp.Value!.Count == 0 ? "no TCP connection now"
                : string.Join(", ", s.SqlaccTcp.Value!.Select(c => $"PID {c.OwnerPid} → port {c.RemotePort} {c.State}"));
            var st = code == DiagnosisCode.DB_SESSION_STALE ? RowStatus.Fail
                : !connected && r.Diagnosis.FailureStart is not null ? RowStatus.Warn
                : !connected ? RowStatus.NotApplicable
                : RowStatus.Ok;
            if (st == RowStatus.NotApplicable)
                list = (s.SqlaccTcp.Value!.Count == 0 ? "" : list + "; ") +
                       "no TCP connection now (normal with embedded Firebird or when SQLACC is not running)";
            Add("SQLACC → Firebird TCP", st, code == DiagnosisCode.DB_SESSION_STALE ? $"database session is stale (see verdict); {list}" : list);
        }

        if (!s.FirebirdServices.Known) rows.Add(Unknown("Firebird service", s.FirebirdServices));
        else if (s.FirebirdServices.Value!.Count == 0) Add("Firebird service", RowStatus.NotApplicable, "no Firebird service on this machine (normal when the database is on another machine)");
        else if (s.FirebirdServices.Value!.Any(f => f.State == ServiceRunState.Running))
            Add("Firebird service", RowStatus.Ok, string.Join(", ", s.FirebirdServices.Value!.Select(f => $"{f.Label}: {f.State}{(f.StartTime is null ? "" : " since " + T(f.StartTime))}")));
        else Add("Firebird service", code == DiagnosisCode.FIREBIRD_DOWN ? RowStatus.Fail : s.FirebirdIsLocal.Is(l => !l) ? RowStatus.Ok : RowStatus.Warn,
            string.Join(", ", s.FirebirdServices.Value!.Select(f => $"{f.Label}: {f.State}")) + (s.FirebirdIsLocal.Is(l => !l) ? " (the database is on another machine)" : ""));

        if (!s.FirebirdAnswers.Known) rows.Add(Unknown($"Firebird answers (port {s.FirebirdPort})", s.FirebirdAnswers));
        else Add($"Firebird answers (port {s.FirebirdPort})", s.FirebirdAnswers.Value ? RowStatus.Ok : RowStatus.Fail,
            s.FirebirdAnswers.Value ? "answers (does not prove the database file opens)" : "NO answer");

        if (!s.FirebirdIsLocal.Known) rows.Add(Unknown("Database on this machine", s.FirebirdIsLocal));
        else Add("Database on this machine", RowStatus.Ok, s.FirebirdIsLocal.Value ? "yes" : "no (another machine)");
    }
}
