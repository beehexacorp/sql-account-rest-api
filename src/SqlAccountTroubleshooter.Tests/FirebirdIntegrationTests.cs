using SqlAccountTroubleshooter.Collectors;
using SqlAccountTroubleshooter.Core;
using Xunit;

namespace SqlAccountTroubleshooter.Tests;

/// <summary>Runs only when FIREBIRD_IT_PHASE is set (CI windows job). The workflow, not the tests, stops and starts Firebird.</summary>
public sealed class FirebirdPhaseFactAttribute : FactAttribute
{
    public FirebirdPhaseFactAttribute(string phase)
    {
        if (!OperatingSystem.IsWindows()) Skip = "Windows only";
        else if (Environment.GetEnvironmentVariable("FIREBIRD_IT_PHASE") != phase) Skip = $"set FIREBIRD_IT_PHASE={phase} to run";
    }
}

[Trait("Category", "FirebirdIntegration")]
public class FirebirdIntegrationTests
{
    // A copied python.exe renamed to this name holds a TCP connection to Firebird, standing in for SQLACC.
    private static readonly string Holder = Environment.GetEnvironmentVariable("FIREBIRD_IT_HOLDER") ?? "fakesqlacc";

    private static async Task<Snapshot> Collect()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var c = new WindowsCollector(new Settings { SqlaccProcessName = Holder, ApiPort = 1, FirebirdHost = "127.0.0.1", FirebirdPort = 3050 });
        return await c.FullAsync(DateTimeOffset.Now.AddHours(-1), default);
    }

    private static Diagnosis DiagnoseWithConnectionErrors(Snapshot s)
    {
        var t = DateTimeOffset.Now;
        var errors = Enumerable.Range(1, 3).Select(i => Fx.Conn(t.AddSeconds(-i * 10))).Reverse().ToList();
        return Rules.Diagnose(new DiagnosisInput { Snapshot = s, ApiEvents = errors, ApiLogRead = true });
    }

    [FirebirdPhaseFact("running")]
    public async Task Running_service_is_discovered_by_image_path_answers_and_holder_is_connected()
    {
        var s = await Collect();
        Assert.True(s.FirebirdServices.Known, s.FirebirdServices.UnknownReason);
        Assert.Contains(s.FirebirdServices.Value!, f => f.State == ServiceRunState.Running && f.StartTime is not null);
        Assert.True(s.FirebirdAnswers.Known && s.FirebirdAnswers.Value, s.FirebirdAnswers.UnknownReason);
        Assert.Contains(s.SqlaccTcp.Value!, c => c.IsEstablished && c.RemotePort == 3050);
        Assert.Equal(DiagnosisCode.UNKNOWN, DiagnoseWithConnectionErrors(s).Primary.Code); // row 4: still connected
    }

    [FirebirdPhaseFact("restarted")]
    public async Task After_restart_the_held_connection_is_stale_and_diagnosed_as_confirmed()
    {
        var s = await Collect();
        Assert.True(s.FirebirdAnswers.Known && s.FirebirdAnswers.Value);
        Assert.DoesNotContain(s.SqlaccTcp.Value!, c => c.IsEstablished && c.RemotePort == 3050);
        var d = DiagnoseWithConnectionErrors(s);
        Assert.Equal(DiagnosisCode.DB_SESSION_STALE, d.Primary.Code);
        Assert.Equal(Confidence.Confirmed, d.Primary.Confidence);
        Assert.Contains(d.Triggers, t => t.Code == TriggerCode.FIREBIRD_RESTARTED);
    }

    [FirebirdPhaseFact("stopped")]
    public async Task Stopped_service_does_not_answer_and_is_firebird_down()
    {
        var s = await Collect();
        Assert.All(s.FirebirdServices.Value!, f => Assert.NotEqual(ServiceRunState.Running, f.State));
        Assert.False(s.FirebirdAnswers.Value);
        Assert.Equal(DiagnosisCode.FIREBIRD_DOWN, DiagnoseWithConnectionErrors(s).Primary.Code);
    }
}
