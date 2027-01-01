using SqlAccountRestAPI.Controllers;
using SqlAccountRestAPI.Core;
using SqlAccountRestAPI.Helpers;

namespace SqlAccountRestAPI.Tests;

/// <summary>Explicit login from every state (C1), bounded waits and hung COM calls (C2), and review items R1-R8.</summary>
public class RobustnessTests : IDisposable
{
    private readonly FakeWorld _world = new();
    private readonly FakeClock _clock = new();
    private readonly FakeHost _host;
    private readonly SqlAccountFactory _factory;
    private readonly SqlAccountORM _orm;

    public RobustnessTests()
    {
        _host = new FakeHost(_world);
        _factory = new SqlAccountFactory(new SqlAccountRecoveryOptions { Enabled = true }, null, _host, _clock);
        _orm = new SqlAccountORM(_factory);
    }

    public void Dispose() => _host.Gate.Set();

    private void Warm() => _orm.Query("SELECT * FROM AR_CUSTOMER");
    private void Login() => _orm.Login("user", "secret");
    private object AddDetail() => new SqlAccountBizObjectHelper(_orm).AddDetail("SL_SO", new Dictionary<string, object?> { ["CODE"] = "C1" });
    private static string Code(Exception? e) => Assert.IsType<SqlAccountRecoveryException>(e).ErrorCode;
    private FakeApp App(int id) { lock (_host.Apps) return _host.Apps.Single(a => a.Id == id); }

    /// <summary>A write that loses the connection marks the session lost without resetting it.</summary>
    private void LoseSessionWithoutReset()
    {
        _world.Fault = (_, op, _) => op == "Save" ? FakeWorld.Lost() : null;
        Record.Exception(AddDetail);
        _world.Fault = (_, _, _) => null;
    }

    private Task<Exception?> Start(Action action) => Task.Run(() => Record.Exception(action));

    private void AdvanceUntil(Task task, TimeSpan step)
    {
        for (var i = 0; i < 300 && !task.IsCompleted; i++)
        {
            _clock.Advance(step);
            SpinWait.SpinUntil(() => task.IsCompleted, 20);
        }
        Assert.True(task.IsCompleted, "the call did not finish in bounded time");
    }

    private static void Eventually(Func<bool> condition) => Assert.True(SpinWait.SpinUntil(condition, 2000));

    // ---- C1: explicit login works from every state ----

    [Fact]
    public void ExplicitLogin_HealthySession_LogsOutThenLogsInOnANewApp()
    {
        Warm();
        Login();
        Assert.Equal(1, App(1).LogoutCalls);
        Assert.Contains(1, _host.Released);
        Warm();
        Assert.Equal(2, _world.LastAppId);
    }

    [Fact]
    public void ExplicitLogin_LostSession_DropsOldWithoutLogout()
    {
        Warm();
        LoseSessionWithoutReset();
        Login();
        Assert.Equal(0, App(1).LogoutCalls);
        Assert.Contains(1, _host.Released);
        Warm();
        Assert.Equal(2, _host.Creates);
        Assert.Equal(2, _world.LastAppId);
    }

    [Fact]
    public void ExplicitLogin_DeadCom_DropsOldWithoutLogout()
    {
        Warm();
        _host.DeadApps = id => id == 1;                  // only the old app's COM server is gone
        Login();
        Assert.Equal(0, App(1).LogoutCalls);
        Warm();
        Assert.Equal(2, _world.LastAppId);
    }

    [Fact]
    public void ExplicitLogin_ClearsLoginRequired()
    {
        _host.LoginFault = () => new Exception("Invalid password");
        Assert.Equal(SqlAccountErrorCodes.LoginRequired, Code(Record.Exception(Warm)));
        _host.LoginFault = () => null;
        Login();
        Warm();
    }

    [Fact]
    public void ExplicitLogin_ClearsBackoff()
    {
        _host.LoginFault = () => new Exception("boom");
        Record.Exception(Warm);
        Assert.Equal(SqlAccountErrorCodes.RecoveryBackoff, Code(Record.Exception(Warm)));
        _host.LoginFault = () => null;
        Login();
        Warm();
    }

    [Fact]
    public void ExplicitLogin_ClearsCompanyChanged()
    {
        Warm();
        _host.Identity = app => app == 1 ? "company-a" : "company-b";
        _world.Fault = (app, op, _) => app == 1 && op == "NewDataSet" ? FakeWorld.Lost() : null;
        Assert.Equal(SqlAccountErrorCodes.CompanyChanged, Code(Record.Exception(Warm)));
        Login();
        Warm();
    }

    [Fact]
    public void ExplicitLogin_NotResponding_ChangesNothing()
    {
        Warm();
        _host.ProbeResult = SqlAccountProbeResult.NotResponding;
        var login = Start(Login);
        AdvanceUntil(login, TimeSpan.FromSeconds(1));
        Assert.Equal(SqlAccountErrorCodes.SqlAccountNotResponding, Code(login.Result));
        Assert.Equal(1, _host.Creates);
        Assert.Equal(0, _host.Closes);
        Assert.Empty(_host.Released);
    }

    [Fact]
    public void FailedExplicitLogin_KeepsBaselineAndFlags()
    {
        Warm();
        _host.Identity = app => app == 1 ? "company-a" : "company-b";
        _world.Fault = (app, op, _) => app == 1 && op == "NewDataSet" ? FakeWorld.Lost() : null;
        Assert.Equal(SqlAccountErrorCodes.CompanyChanged, Code(Record.Exception(Warm)));

        _host.LoginFault = () => new Exception("Invalid password");
        Assert.NotNull(Record.Exception(Login));
        _host.LoginFault = () => null;
        Assert.Equal(SqlAccountErrorCodes.CompanyChanged, Code(Record.Exception(Warm)));
    }

    [Fact]
    public void FailedExplicitLogin_FromHealthySession_DoesNotLetAResetMoveToAnotherCompany()
    {
        Warm();                                           // baseline company-a on app 1
        _host.Identity = app => app == 1 ? "company-a" : "company-b";
        _host.LoginFault = () => new Exception("boom");
        Assert.NotNull(Record.Exception(Login));          // app 1 dropped, app 2 failed to log in
        _host.LoginFault = () => null;
        Assert.Equal(SqlAccountErrorCodes.CompanyChanged, Code(Record.Exception(Warm)));
        Assert.Equal(0, _world.SaveCount);
    }

    // ---- C2: bounded waits, hung COM calls ----

    [Fact]
    public void HungCreateApp_BoundedError_FailFast_LateResultReleasedNotUsed()
    {
        _host.HangCreate = true;
        var first = Start(Warm);
        AdvanceUntil(first, TimeSpan.FromSeconds(5));
        Assert.Equal(SqlAccountErrorCodes.SqlAccountNotResponding, Code(first.Result));

        _clock.Advance(TimeSpan.FromMinutes(5));         // past the backoff: the abandoned attempt still blocks new ones
        Assert.Equal(SqlAccountErrorCodes.SqlAccountNotResponding, Code(Record.Exception(Warm)));
        Assert.Equal(SqlAccountErrorCodes.SqlAccountNotResponding, Code(Record.Exception(Login)));
        Assert.Equal(1, _host.Creates);

        _host.HangCreate = false;
        _host.Gate.Set();
        Eventually(() => _host.Released.Contains(1));
        Warm();
        Assert.Equal(2, _world.LastAppId);
    }

    [Fact]
    public void HungExplicitLogin_BoundedError_LateSuccessIsNotInstalled()
    {
        Warm();
        _host.HangLogin = true;
        var login = Start(Login);
        AdvanceUntil(login, TimeSpan.FromSeconds(5));
        Assert.Equal(SqlAccountErrorCodes.SqlAccountNotResponding, Code(login.Result));

        _host.HangLogin = false;
        _host.Gate.Set();
        Eventually(() => _host.Released.Contains(2));
        Warm();                                           // reset to app 3; the late app 2 is never used
        Assert.Equal(3, _world.LastAppId);
        Login();                                          // a later login works
    }

    [Fact]
    public void HungExplicitLogin_DoesNotSaveCredentials()
    {
        var helper = new SqlAccountLoginHelper(_factory);
        _host.HangLogin = true;
        var login = Start(() => helper.Login("user", "secret"));
        AdvanceUntil(login, TimeSpan.FromSeconds(5));
        Assert.Equal(SqlAccountErrorCodes.SqlAccountNotResponding, Code(login.Result));   // R8: code kept, save skipped
    }

    [Fact]
    public void Waiter_GivesUpAfterTheLimit_AndAWriteNeverStarts()
    {
        _host.HangCreate = true;
        var reset = Start(Warm);
        Eventually(() => _host.Creates == 1);
        var write = Start(() => AddDetail());
        SpinWait.SpinUntil(() => write.IsCompleted, 100);
        _clock.Advance(TimeSpan.FromSeconds(31));         // waiter limit passes, the COM limit (60 s) not yet
        Eventually(() => write.IsCompleted);
        Assert.Equal(SqlAccountErrorCodes.RecoveryInProgress, Code(write.Result));
        Assert.False(reset.IsCompleted);
        Assert.Equal(0, _world.SaveCount);
    }

    [Fact]
    public void Write_ThatWaitedLongerThanTheLimit_IsNotStarted_EvenIfItsOwnResetSucceeds()
    {
        _host.HangCreate = true;
        var write = Start(() => AddDetail());
        Eventually(() => _host.Creates == 1);
        _clock.Advance(TimeSpan.FromSeconds(45));         // slow but within the COM limit
        _host.Gate.Set();
        Eventually(() => write.IsCompleted);
        Assert.Equal(SqlAccountErrorCodes.RecoveryInProgress, Code(write.Result));
        Assert.Equal(0, _world.SaveCount);
        Warm();                                           // the session itself is fine
        Assert.Equal(1, _host.Creates);
    }

    [Fact]
    public void HungOperation_OnlyTheFirstResetWaits_OthersFailFast()
    {
        Warm();
        using var release = new ManualResetEventSlim();
        _world.Hook = (_, op) => { if (op == "New") release.Wait(TimeSpan.FromSeconds(10)); };
        using var inWrite = new ManualResetEventSlim();
        _world.Hook = (_, op) => { if (op == "New") { inWrite.Set(); release.Wait(TimeSpan.FromSeconds(10)); } };
        var hung = Start(() => AddDetail());
        Assert.True(inWrite.Wait(2000));
        var faults = 0;
        _world.Fault = (app, op, _) =>
        {
            if (app != 1 || op != "NewDataSet") return null;
            Interlocked.Increment(ref faults);
            return FakeWorld.Lost();
        };

        var first = Start(Warm);
        // Move the clock only once the read is past Acquire, or its own 30 s gate check fires instead, and only once.
        _clock.AdvanceOncePastWait(first, TimeSpan.FromSeconds(31), () => Volatile.Read(ref faults) > 0);
        Assert.Equal(SqlAccountErrorCodes.DbConnectionLost, Code(first.Result));

        var queued = Enumerable.Range(0, 5).Select(_ => Start(Warm)).ToArray();
        Assert.True(Task.WaitAll(queued, 1000));          // no 30 s wait each: real time, fake clock not moved
        Assert.All(queued, t => Assert.Equal(SqlAccountErrorCodes.RecoveryBackoff, Code(t.Result)));
        release.Set();
    }

    [Fact]
    public void HungReleaseDuringReset_IsBounded_AndBlocksNoLaterRecovery()
    {
        _host.Spawn = SpawnMode.Window;                   // not a process the API may end: the release stays hung
        Warm();
        _host.HangVerify = true;                          // lost without proof (W4), so the window still protects it
        _world.Fault = (app, op, _) => app == 1 && op == "NewDataSet" ? FakeWorld.Catastrophic() : null;
        _host.HangRelease = true;
        var read = Start(Warm);
        AdvanceUntil(read, TimeSpan.FromSeconds(5));
        Assert.Equal(SqlAccountErrorCodes.SqlAccountNotResponding, Code(read.Result));

        _clock.Advance(TimeSpan.FromMinutes(5));          // past the backoff, the hung release still blocks new attempts
        Assert.Equal(SqlAccountErrorCodes.SqlAccountNotResponding, Code(Record.Exception(Warm)));
        Assert.Equal(SqlAccountErrorCodes.SqlAccountNotResponding, Code(Record.Exception(Login)));

        _host.HangRelease = false;
        _host.Gate.Set();
        Eventually(() => _host.Released.Contains(1));     // the old app is dropped before any new one is created
        Assert.Equal(1, _host.Creates);
        Eventually(() => Record.Exception(Warm) == null);
        Assert.Equal(2, _world.LastAppId);
        Assert.Empty(_host.Ended);
    }

    [Fact]
    public void HungIdentityCapture_LetsGoOfTheGate_AndStartsNoSecondCapture()
    {
        var calls = 0;
        _host.Identity = _ =>
        {
            if (Interlocked.Increment(ref calls) == 1) throw new Exception("not yet readable");
            _host.Gate.Wait();
            return "company-a";
        };
        Login();                                          // identity unreadable at login: no baseline yet
        var first = Start(Warm);
        AdvanceUntil(first, TimeSpan.FromSeconds(1));
        Assert.Equal(SqlAccountErrorCodes.SqlAccountNotResponding, Code(first.Result));
        Assert.Equal(SqlAccountErrorCodes.SqlAccountNotResponding, Code(Record.Exception(Warm)));
        Assert.Equal(2, _host.IdentityReads);

        _host.Gate.Set();
        Eventually(() => Record.Exception(Warm) == null);
        Assert.Equal(2, _host.IdentityReads);
        _world.Fault = (app, op, _) => app == 1 && op == "NewDataSet" ? FakeWorld.Lost() : null;
        Warm();                                           // the captured baseline allows an automatic reset
        Assert.Equal(2, _host.Creates);
    }

    // ---- R3: unreadable identity on first start ----

    [Fact]
    public void FirstStart_UnreadableIdentity_IsAcceptedAfterACheckRead_LaterLossNeedsLogin()
    {
        _host.Identity = _ => throw new Exception("no permission for MON$");
        Warm();
        Assert.Equal(1, _host.Verifies);
        _world.Fault = (app, op, _) => app == 1 && op == "NewDataSet" ? FakeWorld.Lost() : null;
        Assert.Equal(SqlAccountErrorCodes.LoginRequired, Code(Record.Exception(Warm)));
        Assert.Equal(1, _host.Creates);
    }

    [Fact]
    public void FirstStart_IdentityLostConnection_FailsTheReset()
    {
        _host.Identity = _ => throw FakeWorld.Lost();
        Assert.Equal(SqlAccountErrorCodes.DbConnectionLost, Code(Record.Exception(Warm)));
        Assert.Equal(0, _host.Verifies);
    }

    // ---- R5: flapping database ----

    [Fact]
    public void FlappingSession_BacksOff_InsteadOfReconnectingPerRequest()
    {
        Warm();
        _world.Fault = (app, op, _) => op == "NewDataSet" ? FakeWorld.Lost() : null;
        Assert.Equal(SqlAccountErrorCodes.DbConnectionLost, Code(Record.Exception(Warm)));   // reset to app 2, lost again
        Assert.Equal(SqlAccountErrorCodes.RecoveryBackoff, Code(Record.Exception(Warm)));
        Assert.Equal(2, _host.Creates);

        _clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(SqlAccountErrorCodes.RecoveryBackoff, Code(Record.Exception(Warm)));    // app 3 lost before serving; the retry meets the new backoff
        _clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(SqlAccountErrorCodes.RecoveryBackoff, Code(Record.Exception(Warm)));    // now 15 s
        Assert.Equal(3, _host.Creates);

        _world.Fault = (_, _, _) => null;
        _clock.Advance(TimeSpan.FromSeconds(10));
        Warm();                                           // serves: the count is cleared
        _world.Fault = (app, op, _) => app == 4 && op == "NewDataSet" ? FakeWorld.Lost() : null;
        Warm();                                           // a single loss after a healthy period recovers at once
        Assert.Equal(5, _host.Creates);
    }

    // ---- R7, R8: response bodies ----

    [Fact]
    public void Handler_UsesTheRecoveryMessage_OrdinaryErrorsUnchanged()
    {
        var ordinary = SqlAccountErrorResponse.CreateForHandler(new Exception("outer", new Exception("inner")));
        Assert.Equal("inner", ordinary.GetType().GetProperty("errorMessage")!.GetValue(ordinary));
        Assert.Null(ordinary.GetType().GetProperty("errorCode"));

        var recovery = new SqlAccountRecoveryException(SqlAccountErrorCodes.WriteNotSaved, "own message", new Exception("raw COM text"));
        var body = SqlAccountErrorResponse.CreateForHandler(new InvalidOperationException("wrap", recovery));
        Assert.Equal("own message", body.GetType().GetProperty("errorMessage")!.GetValue(body));
        Assert.Equal(SqlAccountErrorCodes.WriteNotSaved, body.GetType().GetProperty("errorCode")!.GetValue(body));
    }

    [Fact]
    public void Tests_NeverUseTheRealCredentialsFolder()
    {
        var real = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SQLAccountRestAPI");
        Assert.StartsWith(Path.GetTempPath(), SqlAccountLoginHelper.CredentialsFolder);
        Assert.NotEqual(Path.GetFullPath(real), Path.GetFullPath(SqlAccountLoginHelper.CredentialsFolder));
    }

    [Fact]
    public void LoginHelper_OrdinaryFailure_KeepsTodaysMessage()
    {
        var helper = new SqlAccountLoginHelper(_factory);
        _host.LoginFault = () => new Exception("boom");
        var error = Record.Exception(() => helper.Login("user", "secret"));
        Assert.IsType<InvalidOperationException>(error);
        var body = SqlAccountErrorResponse.CreateForHandler(error);
        Assert.Equal("Login failed: boom", body.GetType().GetProperty("errorMessage")!.GetValue(body));
    }
}
