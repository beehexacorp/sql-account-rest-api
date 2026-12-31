using SqlAccountTroubleshooter.Cli;
using SqlAccountTroubleshooter.Core;
using SqlAccountTroubleshooter.Watch;
using Xunit;

namespace SqlAccountTroubleshooter.Tests;

/// <summary>Regressions for review round 1 (item numbers in test names).</summary>
public class ReviewRound1Tests
{
    private static Diagnosis Diagnose(Snapshot s, IReadOnlyList<ApiEvent> events, bool tcpSeen = false) =>
        Rules.Diagnose(new DiagnosisInput { Snapshot = s, ApiEvents = events, ApiLogRead = true, SqlaccTcpSeenEarlier = tcpSeen });

    private static Snapshot StaleSnapshot(DateTimeOffset t)
    {
        var s = Fx.Healthy(t);
        s.FirebirdServices = Fact<List<FirebirdServiceInfo>>.Of(new() { new("FirebirdServerDefaultInstance", ServiceRunState.Running, 901, Fx.At(8, 57), null) });
        s.SqlaccTcp = Fact<List<TcpConnection>>.Of(new());
        return s;
    }

    // ---- 2: a trailing non-connection error must not hide an unresolved connection failure ----

    [Fact]
    public void Item2_trailing_404_after_many_connection_errors_keeps_the_connection_diagnosis()
    {
        var events = new List<ApiEvent> { Fx.Ok(Fx.At(8, 50)) };
        for (var i = 0; i < 119; i++) events.Add(Fx.Conn(Fx.At(8, 58).AddSeconds(i * 30)));
        events.Add(Fx.Other(Fx.At(10, 0)) with { Status = 404, Error = "OTHER_ERROR (HTTP 404)" });
        var d = Diagnose(StaleSnapshot(Fx.At(10, 1)), events);
        Assert.Equal(DiagnosisCode.DB_SESSION_STALE, d.Primary.Code);
        Assert.Equal(Fx.At(8, 58), d.FailureStart);
    }

    [Fact]
    public void Item2_other_errors_say_requests_still_succeed_only_when_a_data_success_is_later()
    {
        var before = Diagnose(Fx.Healthy(Fx.At(9, 10)), new[] { Fx.Ok(Fx.At(9, 0)), Fx.Other(Fx.At(9, 5)) });
        Assert.Equal(DiagnosisCode.REQUEST_ERROR_ONLY, before.Primary.Code);
        Assert.Equal(Confidence.Unclear, before.Primary.Confidence);
        Assert.DoesNotContain("later data query succeeded", before.Primary.Evidence.Single());

        var after = Diagnose(Fx.Healthy(Fx.At(9, 10)), new[] { Fx.Other(Fx.At(9, 0)), Fx.Ok(Fx.At(9, 5)) });
        Assert.Equal(Confidence.Likely, after.Primary.Confidence);
        Assert.Contains("later data query succeeded", after.Primary.Evidence.Single());
    }

    [Fact]
    public async Task Item2_streak_is_not_reset_by_a_non_connection_error()
    {
        var store = new MemoryStore();
        var d = new IncidentDetector(new WatchOptions(), store, _ => Task.FromResult(StaleSnapshot(Fx.At(9, 3))));
        await d.OnApiEventsAsync(new[] { Fx.Conn(Fx.At(9, 0)), Fx.Conn(Fx.At(9, 1)), Fx.Other(Fx.At(9, 2)), Fx.Conn(Fx.At(9, 3)) }, default);
        Assert.True(d.Current is { IsOpen: true, ConnectionFailure: true });
        Assert.Equal(Fx.At(9, 0), d.Current!.StartedAt);
    }

    // ---- 3: throttled saves and caps ----

    [Fact]
    public async Task Item3_a_burst_of_responses_is_saved_once_per_tick_and_capped()
    {
        var store = new MemoryStore();
        var d = new IncidentDetector(new WatchOptions { MaxApiEventsPerIncident = 100 }, store, _ => Task.FromResult(StaleSnapshot(Fx.At(9, 2))));
        await d.OnApiEventsAsync(new[] { Fx.Conn(Fx.At(9, 0)), Fx.Conn(Fx.At(9, 1)), Fx.Conn(Fx.At(9, 2)) }, default);
        var afterOpen = store.SaveCount; // open + diagnosis

        var burst = Enumerable.Range(1, 1000).Select(i => Fx.Conn(Fx.At(9, 2).AddMilliseconds(i * 20))).ToList(); // 20 s
        await d.OnApiEventsAsync(burst, default);
        Assert.Equal(afterOpen, store.SaveCount);

        await d.OnSampleAsync(Fx.SampleAt(Fx.At(9, 2, 40)), default);
        Assert.Equal(afterOpen + 1, store.SaveCount);
        Assert.Equal(100, d.Current!.ApiEvents.Count);
        Assert.True(d.Current.DroppedApiEvents > 0);
        Assert.Equal(Fx.At(9, 0), d.Current.ApiEvents[0].Time); // the head (before/at opening) is kept
        Assert.Equal(burst[^1].Time, d.Current.ApiEvents[^1].Time);
    }

    // ---- 4: process-missing incidents must not swallow connection failures or stay open forever ----

    [Fact]
    public async Task Item4_connection_errors_during_a_process_incident_are_recorded_diagnosed_and_must_resolve()
    {
        var store = new MemoryStore();
        var collects = 0;
        var d = new IncidentDetector(new WatchOptions(), store, _ => { collects++; return Task.FromResult(StaleSnapshot(Fx.At(9, 5))); });
        await d.OnSampleAsync(Fx.SampleAt(Fx.At(9, 0)) with { ApiRunning = false }, default);
        await d.OnSampleAsync(Fx.SampleAt(Fx.At(9, 1)) with { ApiRunning = false }, default);
        Assert.Equal(new[] { "API" }, d.Current!.MissingProcesses);

        await d.OnApiEventsAsync(new[] { Fx.Conn(Fx.At(9, 2)), Fx.Conn(Fx.At(9, 3)), Fx.Conn(Fx.At(9, 4)) }, default);
        Assert.True(d.Current.ConnectionFailure);
        Assert.Contains("connection-error", d.Current.Reason);
        Assert.Equal(2, collects);
        Assert.Equal(DiagnosisCode.DB_SESSION_STALE, d.Current.Diagnosis!.Primary.Code);

        await d.OnSampleAsync(Fx.SampleAt(Fx.At(9, 5)), default); // API back, connection still failing
        Assert.True(d.Current.IsOpen);
        await d.OnApiEventsAsync(new[] { Fx.Ok(Fx.At(9, 6)) }, default);
        Assert.Equal(Fx.At(9, 6), d.Current.ClosedAt);
        Assert.Single(store.Saved);
    }

    [Fact]
    public async Task Item4_process_that_becomes_unobservable_closes_with_an_honest_reason_also_after_recovery()
    {
        var dir = Fx.TempDir();
        try
        {
            var d1 = new IncidentDetector(new WatchOptions(), new FileIncidentStore(dir), _ => Task.FromResult(Fx.Healthy(Fx.At(9, 1))));
            await d1.OnSampleAsync(Fx.SampleAt(Fx.At(9, 0)), default);
            await d1.OnSampleAsync(Fx.SampleAt(Fx.At(9, 1)) with { FirebirdRunning = false }, default);
            await d1.OnSampleAsync(Fx.SampleAt(Fx.At(9, 2)) with { FirebirdRunning = false }, default);
            Assert.Equal(new[] { "Firebird" }, d1.Current!.MissingProcesses);

            var d2 = new IncidentDetector(new WatchOptions(), new FileIncidentStore(dir), _ => throw new InvalidOperationException());
            d2.Recover(Fx.At(9, 10), null);
            await d2.OnSampleAsync(Fx.SampleAt(Fx.At(9, 11)) with { FirebirdRunning = null }, default); // unknown: still missing
            Assert.True(d2.Current!.IsOpen);
            await d2.OnSampleAsync(Fx.SampleAt(Fx.At(9, 16)) with { FirebirdRunning = null }, default); // 5 minutes unknown
            Assert.Equal(Fx.At(9, 16), d2.Current!.ClosedAt);
            Assert.Contains("could not be observed for 5 minutes", d2.Current.CloseReason);
        }
        finally { Directory.Delete(dir, true); }
    }

    // ---- 6: local Firebird facts only when the database is known to be local ----

    [Fact]
    public void Item6_assumed_local_target_never_confirms()
    {
        var down = Fx.Healthy(Fx.At(9, 10));
        down.FirebirdTarget = FirebirdTargetSource.DefaultLocal;
        down.FirebirdIsLocal = Fact<bool>.Unknown("assumed");
        down.FirebirdAnswers = Fact<bool>.Of(false);
        down.FirebirdServices = Fact<List<FirebirdServiceInfo>>.Of(new() { new("FirebirdServerDefaultInstance", ServiceRunState.Stopped, null, null, null) });
        var d = Diagnose(down, new[] { Fx.Conn(Fx.At(9, 0)) });
        Assert.NotEqual(Confidence.Confirmed, d.Primary.Confidence);
        Assert.Contains(d.NotChecked, n => n.StartsWith("Database server address"));

        var restarted = StaleSnapshot(Fx.At(9, 10));
        restarted.FirebirdTarget = FirebirdTargetSource.DefaultLocal;
        restarted.FirebirdIsLocal = Fact<bool>.Unknown("assumed");
        var d2 = Diagnose(restarted, new[] { Fx.Conn(Fx.At(9, 0)) });
        Assert.False(d2.Primary.Code == DiagnosisCode.DB_SESSION_STALE && d2.Primary.Confidence == Confidence.Confirmed);
    }

    [Fact]
    public void Item6_remote_database_ignores_a_local_firebird_restart()
    {
        var s = StaleSnapshot(Fx.At(9, 10));
        s.FirebirdIsLocal = Fact<bool>.Of(false);
        var d = Diagnose(s, new[] { Fx.Ok(Fx.At(8, 50)), Fx.Conn(Fx.At(9, 0)) });
        Assert.NotEqual(Confidence.Confirmed, d.Primary.Confidence);
        Assert.DoesNotContain(d.Triggers, t => t.Code == TriggerCode.FIREBIRD_RESTARTED);
    }

    // ---- 7: a failure older than the window keeps its real start ----

    private static DateTimeOffset L(int h, int m) { var dt = new DateTime(2026, 3, 10, h, m, 0); return new DateTimeOffset(dt, TimeZoneInfo.Local.GetUtcOffset(dt)); }

    private static void WriteHours(string dir, bool withSuccess)
    {
        for (var h = 8; h <= 23; h++)
        {
            var text = "";
            if (h == 8 && withSuccess) text += Fx.Request(L(8, 10), "POST", "/api/sales-invoices") + Fx.Response(L(8, 10).AddSeconds(1), 200, "{}");
            var first = h == 8 ? L(8, 58) : L(h, 5);
            text += Fx.Request(first, "POST", "/api/sales-invoices") + Fx.Response(first.AddSeconds(1), 400, Fx.ErrorBody(Fx.ConnError));
            File.WriteAllText(Path.Combine(dir, Fx.LogFileName(first)), text);
        }
    }

    [Fact]
    public void Item7_check_late_in_the_day_reports_the_real_failure_start()
    {
        var dir = Fx.TempDir();
        try
        {
            WriteHours(dir, withSuccess: true);
            var r = Program.BuildResult(new Settings { DataDir = Path.Combine(dir, "d") }, null, StaleSnapshot(L(23, 17)), new[] { dir }, L(21, 17), L(23, 17));
            Assert.Equal(L(8, 58).AddSeconds(1), r.Diagnosis.FailureStart);
            Assert.False(r.Diagnosis.FailureStartIsLowerBound);
            Assert.Equal(L(8, 10).AddSeconds(1), r.Diagnosis.LastSuccess);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Item7_without_any_success_the_start_is_reported_as_before_the_first_readable_entry()
    {
        var dir = Fx.TempDir();
        try
        {
            WriteHours(dir, withSuccess: false);
            var r = Program.BuildResult(new Settings { DataDir = Path.Combine(dir, "d") }, null, StaleSnapshot(L(23, 17)), new[] { dir }, L(21, 17), L(23, 17));
            Assert.True(r.Diagnosis.FailureStartIsLowerBound);
            Assert.Contains(r.Warnings, w => w.StartsWith("The failure began before " + Rules.Fmt(L(8, 58).AddSeconds(1))));
            Assert.Contains("trước / before", Report.ReportBuilder.Html(r));
        }
        finally { Directory.Delete(dir, true); }
    }

    // ---- 10, 17, 18 ----

    [Fact]
    public void Item10_only_non_data_successes_are_no_traffic()
    {
        var d = Diagnose(Fx.Healthy(Fx.At(9, 10)), new[] { Fx.Ok(Fx.At(9, 0), "/api/app/info") with { IsDataQuery = false } });
        Assert.Equal(DiagnosisCode.NO_TRAFFIC, d.Primary.Code);
    }

    [Fact]
    public void Item17_unrecognised_messages_keep_no_text_at_all()
    {
        Assert.Equal("OTHER_ERROR (HTTP 400)", Scrubber.Scrub("customer cash sales not found in branch north", 400));
        Assert.Equal("OTHER_ERROR (HTTP 500)", Scrubber.Scrub(null, 500));
        Assert.Equal("Login failed", Scrubber.Scrub("Login failed for someone", 400));
        Assert.Equal(("startup", "OTHER (startup)"), FirebirdLogParser.Classify("server restarting for branch north office"));
        Assert.Equal(("other", "OTHER (other)"), FirebirdLogParser.Classify("database file for cash sales opened by someone"));
    }

    [Fact]
    public void Item18_restart_after_SQLACC_with_a_live_connection_is_at_most_likely_and_lists_both_facts()
    {
        var s = Fx.Healthy(Fx.At(9, 10));
        s.FirebirdServices = Fact<List<FirebirdServiceInfo>>.Of(new() { new("FirebirdServerDefaultInstance", ServiceRunState.Running, 901, Fx.At(8, 57), null) });
        var d = Diagnose(s, new[] { Fx.Conn(Fx.At(9, 0)) });
        Assert.Equal(DiagnosisCode.DB_SESSION_STALE, d.Primary.Code);
        Assert.Equal(Confidence.Likely, d.Primary.Confidence);
        Assert.Contains(d.Primary.Evidence, e => e.StartsWith("Firebird started at"));
        Assert.Contains(d.Primary.Evidence, e => e.Contains("established TCP connection"));
    }

    // ---- 1 (Linux-runnable parts) ----

    [Fact]
    public void Item1_settings_file_cannot_set_data_dir_purge_output_probe_or_no_open()
    {
        var dir = Fx.TempDir();
        try
        {
            var file = Path.Combine(dir, "settings.json");
            File.WriteAllText(file, "{\"DataDir\":\"/tmp/victim\",\"PurgeData\":true,\"OutputPath\":\"/tmp/x\",\"ProbeQuery\":true,\"NoOpen\":true,\"ApiPort\":5301}");
            var (s, err) = Settings.Load(new[] { "check", "--data-dir", dir }, _ => null);
            Assert.Null(err);
            Assert.Equal(5301, s.ApiPort);
            Assert.Equal(dir, s.DataDir); // from the command line only
            Assert.False(s.PurgeData || s.ProbeQuery || s.NoOpen);
            Assert.Null(s.OutputPath);

            var (ignored, why) = Settings.Load(new[] { "check", "--data-dir", dir }, _ => "owned by another account");
            Assert.Null(ignored.ApiPort);
            Assert.Contains("not trusted", why);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Item1_links_are_refused_and_never_followed_when_deleting()
    {
        var root = Fx.TempDir();
        try
        {
            var victim = Path.Combine(root, "victim");
            Directory.CreateDirectory(victim);
            File.WriteAllText(Path.Combine(victim, "keep.txt"), "x");
            var linkedData = Path.Combine(root, "data-link");
            Directory.CreateSymbolicLink(linkedData, victim);

            Assert.Contains("link", FolderTrust.Problem(linkedData));
            Assert.Throws<UntrustedFolderException>(() => new FileIncidentStore(linkedData).EnsureCreated());

            var data = Path.Combine(root, "data");
            Directory.CreateDirectory(Path.Combine(data, "incidents"));
            Directory.CreateSymbolicLink(Path.Combine(data, "incidents", "evil"), victim);
            FolderTrust.DeleteTreeNoFollow(data);
            Assert.False(Directory.Exists(data));
            Assert.True(File.Exists(Path.Combine(victim, "keep.txt")));

            Assert.False(new Settings { DataDir = data }.IsDefaultDataDir);
            Assert.True(new Settings().IsDefaultDataDir);
        }
        finally { Directory.Delete(root, true); }
    }

    // ---- 9, 11, 15/16 ----

    [Fact]
    public void Item9_probe_query_is_impossible_outside_check()
    {
        foreach (var command in new[] { "watch", "export", "install" })
        {
            var s = new Settings { ProbeQuery = true };
            Program.ApplyCommandRules(command, s);
            Assert.False(s.ProbeQuery);
        }
        var check = new Settings { ProbeQuery = true };
        Program.ApplyCommandRules("check", check);
        Assert.True(check.ProbeQuery);
    }

    [Fact]
    public void Item11_app_pool_recycle_counts_only_for_the_APIs_own_pool()
    {
        static string Was(string pool) =>
            "<Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><Provider Name='Microsoft-Windows-WAS'/><EventID>5074</EventID><TimeCreated SystemTime='2026-03-10T00:50:00.000Z'/></System>" +
            $"<EventData><Data Name='AppPoolID'>{pool}</Data><Data Name='ProcessID'>123</Data></EventData></Event>";
        var none = new HashSet<string>();
        Assert.Empty(EventXmlParser.Parse(Was("OtherPool"), none, none, "SQLACC.exe", "ApiPool"));
        Assert.Empty(EventXmlParser.Parse(Was("ApiPool"), none, none, "SQLACC.exe", null)); // not deployed on IIS
        Assert.Equal(HostEventKind.AppPoolRecycled, EventXmlParser.Parse(Was("ApiPool"), none, none, "SQLACC.exe", "ApiPool").Single().Kind);
    }

    [Fact]
    public void Item15_16_firebird_25_headers_parse_and_lines_caused_by_our_handshake_are_skipped()
    {
        var lines = new[]
        {
            "SOMEHOST (Server)\tTue Mar 10 08:57:01 2026",
            "\tINET/inet_error: read errno = 10054",
            "SOMEHOST (Server)\tTue Mar 10 09:30:00 2026",
            "\tINET/inet_error: read errno = 10054",
        };
        var since = new DateTimeOffset(new DateTime(2026, 3, 10), TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 3, 10)));
        Assert.Equal(2, FirebirdLogParser.Parse(lines, since).Count);
        var dt = new DateTime(2026, 3, 10, 9, 29, 59);
        var ours = new[] { new DateTimeOffset(dt, TimeZoneInfo.Local.GetUtcOffset(dt)) };
        var kept = Assert.Single(FirebirdLogParser.Parse(lines, since, ours));
        Assert.Equal(8, kept.Time.Hour);
    }
}
