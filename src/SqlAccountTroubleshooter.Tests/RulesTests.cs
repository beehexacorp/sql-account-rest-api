using SqlAccountTroubleshooter.Core;
using Xunit;

namespace SqlAccountTroubleshooter.Tests;

public class RulesTests
{
    private static readonly DateTimeOffset Now = Fx.At(9, 10);
    private static readonly List<ApiEvent> Failing = new() { Fx.Ok(Fx.At(8, 50)), Fx.Conn(Fx.At(8, 58)), Fx.Conn(Fx.At(9, 0)), Fx.Conn(Fx.At(9, 5)) };

    private static Diagnosis Run(Snapshot s, IReadOnlyList<ApiEvent>? events = null, bool tcpSeen = false) =>
        Rules.Diagnose(new DiagnosisInput { Snapshot = s, ApiEvents = events ?? Failing, ApiLogRead = true, SqlaccTcpSeenEarlier = tcpSeen });

    [Fact] // Section 3, row 1
    public void Firebird_started_after_SQLACC_confirms_stale_session_and_restart_trigger()
    {
        var s = Fx.Healthy(Now);
        s.FirebirdServices = Fact<List<FirebirdServiceInfo>>.Of(new() { new("FirebirdServerDefaultInstance", ServiceRunState.Running, 901, Fx.At(8, 57), null) });
        s.SqlaccTcp = Fact<List<TcpConnection>>.Of(new() { new(1111, "127.0.0.1", 50000, "127.0.0.1", 3050, "CLOSE_WAIT") }); // old socket, peer gone
        var d = Run(s);
        Assert.Equal(DiagnosisCode.DB_SESSION_STALE, d.Primary.Code);
        Assert.Equal(Confidence.Confirmed, d.Primary.Confidence);
        Assert.Contains(d.Triggers, t => t.Code == TriggerCode.FIREBIRD_RESTARTED && t.Confidence == Confidence.Confirmed);
        Assert.Equal(Fx.At(8, 58), d.FailureStart);
    }

    [Fact] // Section 3, row 2
    public void Lost_tcp_connection_seen_earlier_is_likely_stale_session()
    {
        var s = Fx.Healthy(Now);
        s.SqlaccTcp = Fact<List<TcpConnection>>.Of(new());
        var d = Run(s, tcpSeen: true);
        Assert.Equal(DiagnosisCode.DB_SESSION_STALE, d.Primary.Code);
        Assert.Equal(Confidence.Likely, d.Primary.Confidence);
    }

    [Fact] // Section 3, row 2 guard: never seen earlier means not checkable
    public void Missing_tcp_connection_never_seen_before_is_unknown_and_listed_as_not_checked()
    {
        var s = Fx.Healthy(Now);
        s.SqlaccTcp = Fact<List<TcpConnection>>.Of(new() { new(1111, "127.0.0.1", 50000, "127.0.0.1", 3050, "CLOSE_WAIT") });
        var d = Run(s, tcpSeen: false);
        Assert.Equal(DiagnosisCode.UNKNOWN, d.Primary.Code);
        Assert.Contains(d.NotChecked, n => n.Contains("lost its TCP connection"));
    }

    [Fact] // Section 3, row 3
    public void Firebird_not_answering_rejects_H1()
    {
        var s = Fx.Healthy(Now);
        s.FirebirdAnswers = Fact<bool>.Of(false);
        s.FirebirdServices = Fact<List<FirebirdServiceInfo>>.Of(new() { new("FirebirdServerDefaultInstance", ServiceRunState.Stopped, null, null, null) });
        var d = Run(s);
        Assert.Equal(DiagnosisCode.FIREBIRD_DOWN, d.Primary.Code);
        Assert.Equal(Confidence.Confirmed, d.Primary.Confidence);
    }

    [Fact]
    public void Firebird_service_running_but_port_silent_is_port_unreachable()
    {
        var s = Fx.Healthy(Now);
        s.FirebirdAnswers = Fact<bool>.Of(false);
        Assert.Equal(DiagnosisCode.FIREBIRD_PORT_UNREACHABLE, Run(s).Primary.Code);
    }

    [Fact] // Section 3, row 4
    public void Firebird_answers_and_SQLACC_still_connected_is_unknown_with_data()
    {
        var d = Run(Fx.Healthy(Now), tcpSeen: true);
        Assert.Equal(DiagnosisCode.UNKNOWN, d.Primary.Code);
        Assert.Contains(d.Primary.Evidence, e => e.Contains("still has 1 established"));
    }

    [Fact] // Remote database: Firebird start time is unknown, not "false"
    public void Remote_database_without_start_time_lists_restart_test_as_not_checked()
    {
        var s = Fx.Healthy(Now);
        s.FirebirdServices = Fact<List<FirebirdServiceInfo>>.Of(new());
        s.FirebirdIsLocal = Fact<bool>.Of(false);
        var d = Run(s, tcpSeen: true);
        Assert.Equal(DiagnosisCode.UNKNOWN, d.Primary.Code);
        Assert.Contains(d.NotChecked, n => n.Contains("Firebird start time"));
    }

    [Fact]
    public void Missing_handshake_and_missing_tcp_table_give_unknown_never_healthy()
    {
        var s = Fx.Healthy(Now);
        s.FirebirdAnswers = Fact<bool>.Unknown("access denied");
        Assert.Equal(DiagnosisCode.UNKNOWN, Run(s).Primary.Code);

        var s2 = Fx.Healthy(Now);
        s2.SqlaccTcp = Fact<List<TcpConnection>>.Unknown("access denied");
        Assert.Equal(DiagnosisCode.UNKNOWN, Run(s2).Primary.Code);
    }

    [Fact]
    public void Unreadable_log_is_unknown_and_empty_log_is_no_traffic()
    {
        var unread = Rules.Diagnose(new DiagnosisInput { Snapshot = Fx.Healthy(Now), ApiLogRead = false });
        Assert.Equal(DiagnosisCode.UNKNOWN, unread.Primary.Code);
        Assert.Contains(unread.NotChecked, n => n.StartsWith("API log"));

        var quiet = Run(Fx.Healthy(Now), Array.Empty<ApiEvent>());
        Assert.Equal(DiagnosisCode.NO_TRAFFIC, quiet.Primary.Code);
    }

    [Fact]
    public void Login_error_is_login_invalid()
    {
        Assert.Equal(DiagnosisCode.LOGIN_INVALID, Run(Fx.Healthy(Now), new[] { Fx.Login(Fx.At(9, 0)) }).Primary.Code);
    }

    [Fact]
    public void Errors_followed_by_success_are_request_errors_only()
    {
        var events = new[] { Fx.Other(Fx.At(9, 0)), Fx.Conn(Fx.At(9, 1)), Fx.Ok(Fx.At(9, 2)) };
        var d = Run(Fx.Healthy(Now), events);
        Assert.Equal(DiagnosisCode.REQUEST_ERROR_ONLY, d.Primary.Code);
        Assert.Empty(d.Triggers);
    }

    [Fact]
    public void Stopped_API_outranks_log_findings()
    {
        var s = Fx.Healthy(Now);
        s.ApiProcessRunning = Fact<bool>.Of(false);
        Assert.Equal(DiagnosisCode.API_PROCESS_DOWN, Run(s).Primary.Code);
    }

    [Fact]
    public void Windows_event_is_a_trigger_only_between_last_success_and_failure()
    {
        var s = Fx.Healthy(Now);
        s.FirebirdServices = Fact<List<FirebirdServiceInfo>>.Of(new() { new("FirebirdServerDefaultInstance", ServiceRunState.Running, 900, Fx.At(7, 0), null) });
        s.Events = Fact<List<HostEvent>>.Of(new() { new(Fx.At(8, 40), HostEventKind.HostSlept, "Kernel-Power", 42) }); // before last success 08:50
        Assert.Equal(TriggerCode.TRIGGER_UNKNOWN, Rules.FindTriggers(s, Fx.At(8, 58), Fx.At(8, 50)).Single().Code);

        s.Events = Fact<List<HostEvent>>.Of(new() { new(Fx.At(8, 55), HostEventKind.HostResumed, "Kernel-Power", 107) });
        Assert.Equal(TriggerCode.HOST_SLEPT, Rules.FindTriggers(s, Fx.At(8, 58), Fx.At(8, 50)).Single().Code);
    }
}
