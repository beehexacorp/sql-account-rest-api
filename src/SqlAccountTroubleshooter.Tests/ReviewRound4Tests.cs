using SqlAccountTroubleshooter.Core;
using SqlAccountTroubleshooter.Watch;
using Xunit;

namespace SqlAccountTroubleshooter.Tests;

/// <summary>Round 4: facts from a Windows 11 machine with a hand-run API and Firebird embedded in SQLACC.</summary>
public class ReviewRound4Tests
{
    private static readonly string Dir = Path.Combine("C:", "apps", "api");

    // ---- 1: a hand-run API that disappears ----

    [Fact]
    public void Item1_remembered_manual_install_is_used_only_when_nothing_else_explains_the_api()
    {
        var mem = new ApiMemory(Dir, 5281);
        var r = ApiInstall.ResolveRemembered(null, mem)!;
        Assert.Equal(("Manual", Dir, 5281, true), (r.Deployment, r.InstallDir, r.Port, r.PortFromEvidence));
        var service = new ApiInstall("WindowsService", Dir, 5280, "Api", null, "Api");
        Assert.Same(service, ApiInstall.ResolveRemembered(service, mem));
        Assert.Null(ApiInstall.ResolveRemembered(null, null));
    }

    [Fact]
    public async Task Item1_hand_run_api_disappears_gives_one_API_PROCESS_DOWN_incident_also_after_a_watch_restart()
    {
        var dir = Fx.TempDir();
        try
        {
            var store = new FileIncidentStore(dir);
            store.EnsureCreated();
            var down = Fx.Healthy(Fx.At(9, 5));
            down.ApiDeployment = Fact<string>.Of("Manual");
            down.ApiProcessRunning = Fact<bool>.Of(false); // collector: remembered Manual install, no process
            down.ApiResponds = Fact<bool>.Of(false);
            var d1 = new IncidentDetector(new WatchOptions(), store, _ => Task.FromResult(down));
            await d1.OnSampleAsync(Fx.SampleAt(Fx.At(9, 0)), default);
            await d1.OnSampleAsync(Fx.SampleAt(Fx.At(9, 1), apiRunning: false), default);
            await d1.OnSampleAsync(Fx.SampleAt(Fx.At(9, 3), apiRunning: false), default);
            Assert.True(d1.Current!.IsOpen);
            Assert.Equal(DiagnosisCode.API_PROCESS_DOWN, d1.Current.Diagnosis!.Primary.Code);
            store.SaveState(new WatchState(null, 0, true, null, new ApiMemory(Dir, 5281)));

            // Watch restart: the remembered install survives in state.json and the same incident resumes.
            var store2 = new FileIncidentStore(dir);
            Assert.Equal(new ApiMemory(Dir, 5281), store2.LoadState()!.Api);
            var d2 = new IncidentDetector(new WatchOptions(), store2, _ => Task.FromResult(down));
            d2.Recover(Fx.At(9, 10), null);
            await d2.OnSampleAsync(Fx.SampleAt(Fx.At(9, 11), apiRunning: false), default);
            Assert.Equal(d1.Current.Id, d2.Current!.Id);
            Assert.Single(store2.LoadAll());
        }
        finally { Directory.Delete(dir, true); }
    }

    // ---- 2: port precedence ----

    [Fact]
    public void Item2_listen_row_of_the_api_pid_beats_cli_port_and_appsettings_but_not_the_setting_or_iis()
    {
        var tcp = new List<TcpConnection>
        {
            new(77, "0.0.0.0", 9999, "0.0.0.0", 0, "LISTEN"),      // another process
            new(500, "127.0.0.1", 50001, "127.0.0.1", 3050, "ESTABLISHED"),
            new(500, "0.0.0.0", 5285, "0.0.0.0", 0, "LISTEN"),
        };
        var listen = ApiInstall.PortFromListen(tcp, 500);
        Assert.Equal(5285, listen);
        Assert.Null(ApiInstall.PortFromListen(tcp, 501));
        Assert.Equal(5285, ApiInstall.ChoosePort(null, false, null, listen, 5001, 5002, 5003));
        Assert.Equal(6000, ApiInstall.ChoosePort(6000, false, null, listen, 5001, 5002, 5003));
        Assert.Equal(8080, ApiInstall.ChoosePort(null, true, 8080, listen, null, 5002, 5003));
        Assert.Equal(5002, ApiInstall.ChoosePort(null, false, null, null, null, 5002, 5003));
        Assert.Null(ApiInstall.ChoosePort(null, false, null, null, null, null, null));
    }

    // ---- 3: running process beats a stale config ----

    [Fact]
    public void Item3_running_process_folder_beats_a_cli_config_pointing_elsewhere()
    {
        var stale = new ApiInstall("WindowsStartup", Path.Combine("C:", "old"), 5280, null, null, null);
        var r = ApiInstall.PreferRunning(Dir, stale, new[] { stale })!;
        Assert.Equal(("Manual", Dir), (r.Deployment, r.InstallDir));
        var same = stale with { InstallDir = Dir + Path.DirectorySeparatorChar };
        Assert.Same(same, ApiInstall.PreferRunning(Dir, same, new[] { same }));
        Assert.Same(stale, ApiInstall.PreferRunning(null, stale, new[] { stale }));
    }

    // ---- 4: embedded Firebird ----

    private static Snapshot Embedded(DateTimeOffset now)
    {
        var s = Fx.Healthy(now);
        s.ApiDeployment = Fact<string>.Of("Manual");
        s.SqlaccTcp = Fact<List<TcpConnection>>.Of(new());
        s.FirebirdServices = Fact<List<FirebirdServiceInfo>>.Of(new());
        s.FirebirdTarget = FirebirdTargetSource.None;
        s.FirebirdAnswers = Fact<bool>.Unknown("not applicable: embedded");
        s.FirebirdEmbedded = EmbeddedFirebird.Decide(true, s.SqlaccTcp.Value, 3050);
        return s;
    }

    [Fact]
    public void Item4_embedded_detection_needs_evidence()
    {
        var none = new List<TcpConnection>();
        var remote = new List<TcpConnection> { new(1111, "10.0.0.2", 50000, "10.0.0.9", 3050, "ESTABLISHED") };
        Assert.True(EmbeddedFirebird.Decide(true, none, 3050).Is(e => e));
        Assert.True(EmbeddedFirebird.Decide(true, remote, 3050).Is(e => !e));   // engine DLL + remote TCP = client/server
        Assert.True(EmbeddedFirebird.Decide(false, none, 3050).Is(e => !e));
        var unreadable = EmbeddedFirebird.Decide(null, none, 3050);            // no server seen, modules unreadable
        Assert.False(unreadable.Known);
        Assert.Contains("another machine", unreadable.UnknownReason);
        Assert.True(EmbeddedFirebird.IsEngineModule(Path.Combine("x", "firebird 3.0", "engine12.dll")));
        Assert.False(EmbeddedFirebird.IsEngineModule("fbclient.dll"));
    }

    [Fact]
    public void Item4_embedded_healthy_is_HEALTHY_with_exit_0_and_firebird_checks_not_listed_as_not_checked()
    {
        var d = Rules.Diagnose(new DiagnosisInput { Snapshot = Embedded(Fx.At(9, 10)), ApiEvents = new[] { Fx.Ok(Fx.At(9, 0)) }, ApiLogRead = true });
        Assert.Equal(DiagnosisCode.HEALTHY, d.Primary.Code);
        Assert.Equal(0, Program.CheckExitCode(d));
        Assert.DoesNotContain(d.NotChecked, n => n.Contains("handshake") || n.Contains("Firebird services"));
    }

    [Fact]
    public void Item4_embedded_with_a_connection_error_is_UNKNOWN_never_a_server_diagnosis()
    {
        var s = Embedded(Fx.At(9, 10));
        var events = new List<ApiEvent> { Fx.Ok(Fx.At(8, 50)), Fx.Conn(Fx.At(9, 0)), Fx.Conn(Fx.At(9, 1)), Fx.Conn(Fx.At(9, 2)) };
        var d = Rules.Diagnose(new DiagnosisInput { Snapshot = s, ApiEvents = events, ApiLogRead = true, SqlaccTcpSeenEarlier = true });
        Assert.Equal(DiagnosisCode.UNKNOWN, d.Primary.Code);
        Assert.Contains(d.Primary.Evidence, e => e.Contains("embedded"));
        Assert.Contains(d.Primary.Evidence, e => e.Contains("client/server"));
        Assert.DoesNotContain(d.Others.Append(d.Primary), f => f.Code is DiagnosisCode.FIREBIRD_DOWN or DiagnosisCode.FIREBIRD_PORT_UNREACHABLE or DiagnosisCode.DB_SESSION_STALE);
    }

    [Fact]
    public void Item4_unreadable_modules_and_no_server_are_not_called_embedded()
    {
        var s = Embedded(Fx.At(9, 10));
        s.FirebirdEmbedded = EmbeddedFirebird.Decide(null, s.SqlaccTcp.Value, 3050);
        Assert.False(s.IsEmbedded);
        var d = Rules.Diagnose(new DiagnosisInput { Snapshot = s, ApiEvents = new[] { Fx.Ok(Fx.At(9, 0)) }, ApiLogRead = true });
        Assert.Contains(d.NotChecked, n => n.Contains("Firebird location"));
    }

    // ---- 5: firebird.log beside the embedded engine ----

    [Fact]
    public void Item5_firebird_log_folder_is_the_engine_folder_or_parent_of_plugins()
    {
        var fb = Path.Combine("C:", "sqlacc", "firebird 3.0");
        Assert.Equal(fb, EmbeddedFirebird.LogFolder(Path.Combine(fb, "engine12.dll")));
        Assert.Equal(fb, EmbeddedFirebird.LogFolder(Path.Combine(fb, "plugins", "engine12.dll")));
    }
}

public class ReviewRound4bTests
{
    [Fact]
    public void Item6_no_log_found_suggests_admin_or_log_dir_and_prints_no_folder()
    {
        var dir = Fx.TempDir();
        try
        {
            var r = Program.ReadApiLog(new Settings(), new[] { dir }, Fx.At(7, 0));
            Assert.Null(r.Dir);
            Assert.Equal(new[] { Program.NoLogHint }, r.Warnings);
            Assert.DoesNotContain(dir, string.Join(" ", r.Warnings));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Item7_user_reasons_are_plain_text_never_exception_type_names()
    {
        var a = await SqlAccountTroubleshooter.Collectors.Guard.Run<int>(TimeSpan.FromSeconds(5), (Func<Fact<int>>)(() => throw new SqlAccountTroubleshooter.Collectors.UserReason("firebird.log not found")));
        Assert.Equal("firebird.log not found", a.UnknownReason);
        var b = await SqlAccountTroubleshooter.Collectors.Guard.Run<int>(TimeSpan.FromSeconds(5), (Func<Fact<int>>)(() => throw new FileNotFoundException("secret path")));
        Assert.Equal("file not found", b.UnknownReason);
    }

    [Fact]
    public void Item7_firebird_folders_beside_sqlacc_and_probably_embedded_stays_unknown()
    {
        var dir = Fx.TempDir();
        try
        {
            var fb = Directory.CreateDirectory(Path.Combine(dir, "firebird 3.0")).FullName;
            Directory.CreateDirectory(Path.Combine(dir, "other"));
            File.WriteAllText(Path.Combine(fb, "engine12.dll"), "");
            var folders = EmbeddedFirebird.FoldersBeside(dir).ToList();
            Assert.Equal(new[] { dir, fb }, folders);
            Assert.Contains(folders, EmbeddedFirebird.HasEngineDll);

            var f = EmbeddedFirebird.Decide(null, new List<TcpConnection>(), 3050, engineBesideSqlacc: true);
            Assert.False(f.Known); // verdict rules same as unknown
            Assert.StartsWith("probably embedded (not confirmed; run as Administrator)", f.UnknownReason);
        }
        finally { Directory.Delete(dir, true); }
    }
}

public class ReviewRound4cTests
{
    private static readonly string Dir = Path.Combine("C:", "apps", "api");
    private static readonly ApiMemory Mem = new(Dir, 5281);

    // ---- A: only a hand-run API is remembered ----

    [Fact]
    public void A_service_install_is_not_remembered_and_clears_an_old_memory()
    {
        var service = new ApiInstall("WindowsService", Dir, 5280, "Api", null, "Api", true);
        Assert.Null(ApiInstall.NextMemory(null, true, service, Dir));
        Assert.Null(ApiInstall.NextMemory(Mem, true, service, Dir)); // seen as a service: memory cleared
        var iis = new ApiInstall("IIS", Dir, 8080, null, "pool", null, true);
        Assert.Null(ApiInstall.NextMemory(Mem, true, iis, Dir));
    }

    [Fact]
    public void A_manual_install_is_remembered_and_memory_kept_when_absent_or_unreadable()
    {
        var manual = new ApiInstall("Manual", Dir, 5281, null, null, null, true);
        Assert.Equal(Mem, ApiInstall.NextMemory(null, true, manual, Dir));
        Assert.Equal(Mem, ApiInstall.NextMemory(Mem, false, null, null));     // not running
        Assert.Equal(Mem, ApiInstall.NextMemory(Mem, true, manual, null));    // path unreadable
    }

    // ---- B: a stale CLI config does not hide the remembered hand-run API ----

    [Fact]
    public void B_stale_config_with_memory_resolves_to_manual_while_stopped()
    {
        var cfg = new ApiInstall("WindowsService", Path.Combine("C:", "old"), 5280, "Gone", null, "Gone");
        var r = ApiInstall.ResolveRemembered(cfg, Mem, apiRunning: false, locatedIsStaleConfig: true)!;
        Assert.Equal(("Manual", Dir, 5281), (r.Deployment, r.InstallDir, r.Port));
        Assert.Same(cfg, ApiInstall.ResolveRemembered(cfg, Mem, apiRunning: false, locatedIsStaleConfig: false)); // exists: config wins
        Assert.Same(cfg, ApiInstall.ResolveRemembered(cfg, null, apiRunning: false, locatedIsStaleConfig: true)); // no memory: as before
        Assert.Same(cfg, ApiInstall.ResolveRemembered(cfg, Mem, apiRunning: true, locatedIsStaleConfig: true));   // running: not replaced
    }

    private sealed class ServiceSeenCollector : SqlAccountTroubleshooter.Collectors.ISystemCollector
    {
        public int Samples;
        public Task<Snapshot> SampleAsync(CancellationToken ct)
        {
            // Mirrors WindowsCollector: the API is seen running as a service, so the memory is cleared.
            RememberedApi = ApiInstall.NextMemory(RememberedApi, true, new ApiInstall("WindowsService", Dir, 5280, "Api", null, "Api"), Dir);
            Interlocked.Increment(ref Samples);
            return Task.FromResult(Fx.Healthy(DateTimeOffset.Now));
        }
        public Task<Snapshot> FullAsync(DateTimeOffset since, CancellationToken ct) => SampleAsync(ct);
        public IReadOnlyList<string> CandidateLogDirs() => Array.Empty<string>();
        public string? RememberedEndpoint { get; set; }
        public string? LastObservedEndpoint => null;
        public ApiMemory? RememberedApi { get; set; }
    }

    [Fact]
    public async Task A_watcher_writes_the_cleared_memory_to_state_json()
    {
        var dir = Fx.TempDir();
        try
        {
            var store = new FileIncidentStore(dir);
            store.EnsureCreated();
            store.SaveState(new WatchState(null, 0, false, null, Mem));
            var collector = new ServiceSeenCollector();
            using var cts = new CancellationTokenSource();
            var opts = new WatchOptions { LogPollInterval = TimeSpan.FromMilliseconds(20) };
            var run = new Watcher(collector, store, opts, _ => { }).RunAsync(cts.Token);
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline && new FileIncidentStore(dir).LoadState()?.Api is not null) await Task.Delay(20);
            cts.Cancel();
            await run;
            Assert.Null(new FileIncidentStore(dir).LoadState()!.Api);
        }
        finally { Directory.Delete(dir, true); }
    }
}

public class ReviewRound4dTests
{
    [Fact]
    public void Stale_only_when_the_check_positively_returns_false()
    {
        var cfg = new ApiInstall("WindowsService", "x", 5280, "Api", null, "Api");
        Assert.True(ApiInstall.IsStale(cfg, _ => false));
        Assert.False(ApiInstall.IsStale(cfg, _ => true));
        Assert.False(ApiInstall.IsStale(cfg, _ => throw new UnauthorizedAccessException())); // could not check: config wins
        Assert.False(ApiInstall.IsStale(null, _ => false));
    }
}
