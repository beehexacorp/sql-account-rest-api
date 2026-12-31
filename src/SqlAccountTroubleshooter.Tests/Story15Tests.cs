using SqlAccountTroubleshooter.Cli;
using SqlAccountTroubleshooter.Core;
using SqlAccountTroubleshooter.Report;
using Xunit;

namespace SqlAccountTroubleshooter.Tests;

/// <summary>Story 1.5: status screen in the console; rows shared with the HTML report.</summary>
public class Story15Tests
{
    private static readonly DateTimeOffset Now = Fx.At(9, 10);
    private static readonly List<ApiEvent> Healthy = new() { Fx.Ok(Fx.At(9, 0)) };
    private static readonly List<ApiEvent> Failing = new() { Fx.Ok(Fx.At(8, 50)), Fx.Conn(Fx.At(8, 58)), Fx.Conn(Fx.At(9, 0)), Fx.Conn(Fx.At(9, 5)) };

    internal static CheckResult Result(Snapshot s, List<ApiEvent> events, bool logFound = true, bool tcpSeen = false) => new()
    {
        GeneratedAt = Now,
        Snapshot = s,
        Diagnosis = Rules.Diagnose(new DiagnosisInput { Snapshot = s, ApiEvents = events, ApiLogRead = logFound, SqlaccTcpSeenEarlier = tcpSeen }),
        ApiLogFound = logFound,
        WindowStart = Now.AddHours(-2),
        ApiEvents = events,
    };

    internal static Snapshot DatabaseLost()
    {
        var s = Fx.Healthy(Now);
        s.FirebirdServices = Fact<List<FirebirdServiceInfo>>.Of(new() { new("FirebirdServerDefaultInstance", ServiceRunState.Running, 900, Fx.At(8, 57), null) });
        return s; // Firebird restarted after SQLACC; SQLACC still holds a connection
    }

    private static StatusRow Row(CheckResult r, string prefix) => StatusRows.Build(r).Single(x => x.Name.StartsWith(prefix));

    [Fact]
    public void Healthy_rows_are_all_ok_and_api_to_database_agrees()
    {
        var r = Result(Fx.Healthy(Now), Healthy);
        Assert.Equal(DiagnosisCode.HEALTHY, r.Diagnosis.Primary.Code);
        var rows = StatusRows.Build(r);
        Assert.Equal(RowStatus.Ok, Row(r, "API → database").Status);
        Assert.DoesNotContain(rows, x => x.Status is RowStatus.Fail or RowStatus.Warn or RowStatus.Unknown);
        Assert.Equal(RowStatus.NotApplicable, Row(r, "Probe query").Status);
    }

    [Fact]
    public void Database_lost_fails_api_to_database_and_the_session_row()
    {
        var r = Result(DatabaseLost(), Failing);
        Assert.Equal(DiagnosisCode.DB_SESSION_STALE, r.Diagnosis.Primary.Code);
        Assert.Equal(RowStatus.Fail, Row(r, "API → database").Status);
        Assert.Equal(RowStatus.Fail, Row(r, "SQLACC → Firebird TCP").Status);
        Assert.Equal(RowStatus.Ok, Row(r, "API process").Status);
    }

    [Fact]
    public void Api_down_fails_process_row_and_api_to_database_is_unknown_without_failing_requests()
    {
        var s = Fx.Healthy(Now);
        s.ApiProcessRunning = Fact<bool>.Of(false);
        s.ApiResponds = Fact<bool>.Of(false);
        var r = Result(s, new());
        Assert.Equal(DiagnosisCode.API_PROCESS_DOWN, r.Diagnosis.Primary.Code);
        Assert.Equal(RowStatus.Fail, Row(r, "API process").Status);
        Assert.Equal(RowStatus.Fail, Row(r, "API endpoint").Status);
        Assert.Equal(RowStatus.Unknown, Row(r, "API → database").Status);
    }

    [Fact]
    public void Embedded_firebird_server_rows_are_not_applicable_and_healthy_stays_ok()
    {
        var s = Fx.Healthy(Now);
        s.SqlaccTcp = Fact<List<TcpConnection>>.Of(new());
        s.FirebirdServices = Fact<List<FirebirdServiceInfo>>.Of(new());
        s.FirebirdAnswers = Fact<bool>.Unknown("not applicable: embedded");
        s.FirebirdEmbedded = EmbeddedFirebird.Decide(true, s.SqlaccTcp.Value, 3050);
        var r = Result(s, Healthy);
        Assert.Equal(RowStatus.Ok, Row(r, "Firebird location").Status);
        foreach (var n in new[] { "SQLACC → Firebird TCP", "Firebird service", "Firebird answers", "Database on this machine" })
            Assert.Equal(RowStatus.NotApplicable, Row(r, n).Status);
        Assert.Equal(RowStatus.Ok, Row(r, "API → database").Status);
    }

    [Fact]
    public void Uncollected_facts_are_never_ok()
    {
        var s = new Snapshot { Time = Now }; // every fact "not collected"
        var r = Result(s, new(), logFound: false);
        var rows = StatusRows.Build(r);
        Assert.All(rows.Where(x => x.Name != "Probe query"), x => Assert.Equal(RowStatus.Unknown, x.Status));
    }

    [Fact]
    public void Normal_states_do_not_look_like_failures()
    {
        var s = Fx.Healthy(Now);
        s.Sqlacc = Fact<List<ProcessInfo>>.Of(new());
        s.SqlaccTcp = Fact<List<TcpConnection>>.Of(new());
        s.Tunnel = Fact<ServiceRunState>.Of(ServiceRunState.NotInstalled);
        s.FirebirdServices = Fact<List<FirebirdServiceInfo>>.Of(new());
        s.FirebirdIsLocal = Fact<bool>.Of(false);
        s.FirebirdEmbedded = Fact<bool>.Of(false);
        var r = Result(s, Healthy);
        Assert.Equal(DiagnosisCode.HEALTHY, r.Diagnosis.Primary.Code);
        Assert.DoesNotContain(StatusRows.Build(r), x => x.Status is RowStatus.Fail or RowStatus.Warn);
    }

    [Fact]
    public void Html_layer_table_uses_the_same_rows()
    {
        var r = Result(DatabaseLost(), Failing);
        var html = ReportBuilder.Html(r);
        foreach (var row in StatusRows.Build(r))
            Assert.Contains(System.Net.WebUtility.HtmlEncode(row.Text), html);
    }

    [Fact]
    public async Task Check_without_out_creates_no_file_and_redirected_text_has_no_colour_codes()
    {
        var dir = Fx.TempDir();
        try
        {
            var settings = new Settings { DataDir = Path.Combine(dir, "data") };
            var w = new StringWriter();
            var code = await Program.CheckOnceAsync(settings, null, w, redraw: false, default,
                run: (_, _, _) => Task.FromResult(Result(Fx.Healthy(Now), Healthy)), color: false);
            Assert.Equal(0, code);
            Assert.Empty(Directory.EnumerateFileSystemEntries(dir));
            var text = w.ToString();
            Assert.DoesNotContain('\u001b', text);
            Assert.Contains("[ OK ] API → database", text);

            settings.OutputPath = Path.Combine(dir, "r.html");
            await Program.CheckOnceAsync(settings, null, new StringWriter(), false, default,
                run: (_, _, _) => Task.FromResult(Result(Fx.Healthy(Now), Healthy)), color: false);
            Assert.True(File.Exists(settings.OutputPath));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Loop_survives_a_failing_check_and_returns_the_last_exit_code()
    {
        using var cts = new CancellationTokenSource();
        var calls = 0; var errors = 0; var waits = new List<TimeSpan>();
        var code = await CheckLoop.RunAsync(
            _ => ++calls switch { 1 => Task.FromResult(10), 2 => throw new IOException("x"), _ => Task.FromResult(0) },
            _ => errors++,
            (t, _) => { waits.Add(t); if (waits.Count == 3) cts.Cancel(); return Task.CompletedTask; },
            cts.Token);
        Assert.Equal(3, calls);
        Assert.Equal(1, errors);
        Assert.Equal(0, code);
        Assert.All(waits, t => Assert.Equal(TimeSpan.FromSeconds(60), t));
    }

    [Fact]
    public void Wrap_cuts_long_words_and_handles_tiny_widths()
    {
        var lines = ConsoleScreen.Wrap(new string('x', 25) + " a b", 10);
        Assert.All(lines, l => Assert.True(l.Length <= 10));
        Assert.Single(ConsoleScreen.Wrap("", 0));
    }

    [Fact]
    public void Sample_screens()
    {
        var outDir = Environment.GetEnvironmentVariable("SCREENS_OUT");
        foreach (var (name, r) in new[] { ("healthy", Result(Fx.Healthy(Now), Healthy)), ("database-lost", Result(DatabaseLost(), Failing)) })
        {
            var w = new StringWriter();
            ConsoleScreen.Write(w, r, 100, color: false);
            Assert.DoesNotContain('\u001b', w.ToString());
            if (!string.IsNullOrEmpty(outDir)) File.WriteAllText(Path.Combine(outDir, name + ".txt"), w.ToString());
        }
    }
}

public class Story15EvidenceTests
{
    private static readonly DateTimeOffset Now = Fx.At(9, 10);
    private static readonly List<ApiEvent> Failing = new() { Fx.Ok(Fx.At(8, 50)), Fx.Conn(Fx.At(8, 58)), Fx.Conn(Fx.At(9, 0)), Fx.Conn(Fx.At(9, 5)) };
    private static StatusRow Row(CheckResult r, string prefix) => StatusRows.Build(r).Single(x => x.Name.StartsWith(prefix));

    [Fact]
    public void Rows_keep_service_start_connections_and_hung_sqlacc_without_remote_address()
    {
        var r = Story15Tests.Result(Story15Tests.DatabaseLost(), Failing);
        Assert.Contains("since " + Rules.Fmt(Fx.At(8, 57)), Row(r, "Firebird service").Text);
        var tcp = Row(r, "SQLACC → Firebird TCP").Text;
        Assert.Contains("PID 1111 → port 3050 ESTABLISHED", tcp);
        Assert.DoesNotContain("127.0.0.1", tcp);

        var s = Fx.Healthy(Now);
        s.Sqlacc = Fact<List<ProcessInfo>>.Of(new() { new(1111, Fx.At(7, 30), false) });
        var hung = StatusRows.Build(Story15Tests.Result(s, Failing)).Single(x => x.Name == "SQLACC").Text;
        Assert.Contains("PID 1111 since " + Rules.Fmt(Fx.At(7, 30)) + " NOT responding", hung);
    }

    [Fact]
    public void No_connection_during_a_failure_is_warn_unless_stale_and_ok_without_failure()
    {
        var s = Fx.Healthy(Now);
        s.SqlaccTcp = Fact<List<TcpConnection>>.Of(new());
        var failing = Story15Tests.Result(s, Failing);
        Assert.NotNull(failing.Diagnosis.FailureStart);
        Assert.NotEqual(DiagnosisCode.DB_SESSION_STALE, failing.Diagnosis.Primary.Code);
        Assert.Equal(RowStatus.Warn, Row(failing, "SQLACC → Firebird TCP").Status);

        var healthy = Story15Tests.Result(s, new() { Fx.Ok(Fx.At(9, 0)) });
        var row = Row(healthy, "SQLACC → Firebird TCP");
        Assert.Equal(RowStatus.NotApplicable, row.Status);
        Assert.Contains("normal with embedded Firebird or when SQLACC is not running", row.Text);

        s.SqlaccTcp = Fact<List<TcpConnection>>.Of(new() { new(1111, "x", 50000, "y", 443, "ESTABLISHED") }); // not Firebird
        var other = Row(Story15Tests.Result(s, new() { Fx.Ok(Fx.At(9, 0)) }), "SQLACC → Firebird TCP");
        Assert.Equal(RowStatus.NotApplicable, other.Status);
        Assert.Contains("PID 1111 → port 443 ESTABLISHED", other.Text);

        Assert.Equal(RowStatus.Fail, Row(Story15Tests.Result(Story15Tests.DatabaseLost(), Failing), "SQLACC → Firebird TCP").Status);
    }
}

public class Story15LayoutTests
{
    [Fact]
    public void Verdict_block_and_time_line_are_printed_once_at_the_end_before_the_report_path()
    {
        var r = Story15Tests.Result(Fx.Healthy(Fx.At(9, 10)), new() { Fx.Ok(Fx.At(9, 0)) });
        var w = new StringWriter();
        ConsoleScreen.Write(w, r, 100, color: false, header: "Kiểm tra lúc / Checked at 09:10:00");
        var lines = w.ToString().TrimEnd().Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var verdict = ReportBuilder.Verdict(r.Diagnosis);
        Assert.Single(lines, l => verdict.StartsWith(l) && l.Length > 0);
        Assert.StartsWith("Kiểm tra lúc", lines[^1]);
        Assert.StartsWith("Nên làm", lines[^2]);
        Assert.True(lines.FindIndex(l => l.StartsWith("[")) < lines.FindIndex(l => verdict.StartsWith(l) && l.Length > 0));
        Assert.Equal("", lines[lines.FindIndex(l => verdict.StartsWith(l) && l.Length > 0) - 1]);
    }

    [Fact]
    public async Task Report_path_line_stays_after_the_verdict()
    {
        var dir = Fx.TempDir();
        try
        {
            var w = new StringWriter();
            var settings = new Settings { DataDir = Path.Combine(dir, "d"), OutputPath = Path.Combine(dir, "r.html") };
            await Program.CheckOnceAsync(settings, null, w, false, default,
                run: (_, _, _) => Task.FromResult(Story15Tests.Result(Fx.Healthy(Fx.At(9, 10)), new() { Fx.Ok(Fx.At(9, 0)) })), color: false);
            var lines = w.ToString().TrimEnd().Split('\n');
            Assert.StartsWith("Báo cáo / Report:", lines[^1]);
            Assert.StartsWith("Nên làm", lines[^2]);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Utf8_is_set_and_the_original_encoding_restored_without_throwing()
    {
        System.Text.Encoding current = System.Text.Encoding.Latin1;
        using (ConsoleScreen.EnsureUtf8(() => current, e => current = e))
            Assert.Equal(65001, current.CodePage);
        Assert.Equal(System.Text.Encoding.Latin1.CodePage, current.CodePage);

        // Already UTF-8: nothing to restore. A setter that throws on restore must not throw.
        var setCalls = 0;
        var d = ConsoleScreen.EnsureUtf8(() => System.Text.Encoding.Latin1, _ => { if (++setCalls == 2) throw new IOException(); });
        d.Dispose(); d.Dispose();
        Assert.Equal(2, setCalls);
        ConsoleScreen.EnsureUtf8(() => throw new IOException(), _ => { }).Dispose();
    }
}
