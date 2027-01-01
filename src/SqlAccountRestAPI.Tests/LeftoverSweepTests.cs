using System.Runtime.InteropServices;
using SqlAccountRestAPI.Core;
using SqlAccountRestAPI.Helpers;

namespace SqlAccountRestAPI.Tests;

/// <summary>
/// Windows run 011: old SQLACC processes stay at a "Closing SQL Account" dialog after the release (W1), and a write on
/// a dead connection fails with a bare "Catastrophic failure" (W2).
/// </summary>
public class LeftoverSweepTests : IDisposable
{
    private readonly FakeWorld _world = new();
    private readonly FakeClock _clock = new();
    private readonly FakeHost _host;
    private SqlAccountFactory _factory;
    private SqlAccountORM _orm;

    public LeftoverSweepTests()
    {
        _host = new FakeHost(_world) { KeepProcessOnRelease = true };
        // Real time between sweep rounds, so a reset finishes well inside the sweep's 120 rounds.
        _clock.OnSleep = _ => Thread.Sleep(5);
        (_factory, _orm) = New();
    }

    public void Dispose() => _host.Gate.Set();

    private (SqlAccountFactory, SqlAccountORM) New()
    {
        var factory = new SqlAccountFactory(new SqlAccountRecoveryOptions { Enabled = true }, null, _host, _clock);
        return (factory, new SqlAccountORM(factory));
    }

    private void Warm() => _orm.Query("SELECT * FROM AR_CUSTOMER");
    private object AddDetail() => new SqlAccountBizObjectHelper(_orm).AddDetail("SL_SO", new Dictionary<string, object?> { ["CODE"] = "C1" });
    private static string Code(Exception? e) => Assert.IsType<SqlAccountRecoveryException>(e).ErrorCode;
    private static Exception Catastrophic() => new COMException("Catastrophic failure", unchecked((int)0x8000FFFF));
    private static void Eventually(Func<bool> condition) => Assert.True(SpinWait.SpinUntil(condition, 5000));

    private Exception? Advancing(Action action)
    {
        var task = Task.Run(() => Record.Exception(action));
        for (var i = 0; i < 300 && !task.IsCompleted; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            SpinWait.SpinUntil(() => task.IsCompleted, 20);
        }
        Assert.True(task.IsCompleted, "the call did not finish in bounded time");
        return task.Result;
    }

    /// <summary>The app with this id loses its connection; the next read resets (its process still shows a window).</summary>
    private FakeProcess LoseWithWindow(int appId)
    {
        var process = _host.ProcessOf(appId)!;
        process.Window = true;
        _world.Fault = (app, op, _) => app == appId && op == "NewDataSet" ? FakeWorld.Lost() : null;
        Assert.Null(Advancing(Warm));
        _world.Fault = (_, _, _) => null;
        return process;
    }

    private void WaitForSweepToFinish(int rounds = SqlAccountFactory.SweepRounds) =>
        Eventually(() => _clock.SleepCount(SqlAccountFactory.SweepInterval) >= rounds);

    // ---- W1 ----

    [Fact]
    public void WindowShownThenGone_IsEndedByTheSweep()
    {
        Warm();
        var first = LoseWithWindow(1);
        Assert.DoesNotContain(first.Pid, _host.Ended);    // still showing its window at the reset
        first.Window = false;                             // now at the "Closing SQL Account" dialog
        Eventually(() => _host.Ended.Contains(first.Pid));
        Eventually(() => _host.Store.Owned == null || !_host.Store.Owned.Contains($"{first.Pid}:"));
    }

    [Fact]
    public void WindowThatStays_IsNeverEndedBySweep_ButAtALaterReset()
    {
        Warm();
        var first = LoseWithWindow(1);
        WaitForSweepToFinish();
        Assert.Empty(_host.Ended);
        Assert.Contains($"{first.Pid}:{first.Start!.Value.Ticks}", _host.Store.Owned);

        first.Window = false;
        _world.Fault = (app, op, _) => app == 2 && op == "NewDataSet" ? FakeWorld.Lost() : null;
        Assert.Null(Advancing(Warm));                     // the next reset tries the leftovers again
        Assert.Contains(first.Pid, _host.Ended);
    }

    [Fact]
    public void SeveralLeftovers_AreAllEndedOnceAllowed()
    {
        Warm();
        var first = LoseWithWindow(1);
        var second = LoseWithWindow(2);
        Assert.Empty(_host.Ended);
        first.Window = false;
        second.Window = false;
        Eventually(() => _host.Ended.Contains(first.Pid) && _host.Ended.Contains(second.Pid));
        Assert.True(_host.ProcessOf(3)!.Alive);           // the current session's process is untouched
    }

    [Fact]
    public void RestartWithSeveralEntries_EndsThemAtFirstUse()
    {
        Warm();
        var first = LoseWithWindow(1);
        var second = LoseWithWindow(2);
        WaitForSweepToFinish();
        var third = _host.ProcessOf(3)!;
        Assert.Contains($"{first.Pid}:", _host.Store.Owned);
        Assert.Contains($"{second.Pid}:", _host.Store.Owned);
        Assert.Contains($"{third.Pid}:", _host.Store.Owned);

        first.Window = second.Window = false;             // the old API is gone (Ctrl+C); its processes wait at the dialog
        var writer = _host.ApiProcess;
        _host.ApiProcess = (writer.Pid + 1, writer.StartTimeUtc.AddMinutes(1));
        (_factory, _orm) = New();
        Assert.Null(Advancing(Warm));
        Assert.Contains(first.Pid, _host.Ended);
        Assert.Contains(second.Pid, _host.Ended);
        Assert.Contains(third.Pid, _host.Ended);
    }

    [Fact]
    public void AttachedLeftover_BecomesTheCurrentProcess_AndIsNeverEndedBySweep()
    {
        Warm();
        var first = _host.ProcessOf(1)!;
        first.Window = true;
        _host.Spawn = SpawnMode.Attach;                   // the new app attaches to the old process
        _world.Fault = (app, op, _) => app == 1 && op == "NewDataSet" ? FakeWorld.Lost() : null;
        Assert.Null(Advancing(Warm));
        Assert.Same(first, _host.ProcessOf(2));
        Assert.Equal(2, _host.Logins);                    // started by us: Login allowed

        first.Window = false;
        Thread.Sleep(300);                                // sweep rounds pass
        Assert.Empty(_host.Ended);
        Warm();
        Assert.True(first.Alive);
    }

    [Fact]
    public void Dispose_EndsOurProcessOnceEndable()
    {
        Warm();
        var first = _host.ProcessOf(1)!;
        _factory.Dispose();
        Assert.Contains(1, _host.Released);
        Assert.Equal(new[] { first.Pid }, _host.Ended);
        Assert.Null(_host.Store.Owned);
    }

    [Fact]
    public void Dispose_LeavesAProcessWithAWindowRecorded_AndNeverThrows()
    {
        Warm();
        var first = _host.ProcessOf(1)!;
        first.Window = true;
        Assert.Null(Advancing(_factory.Dispose));
        Assert.Empty(_host.Ended);
        Assert.Contains($"{first.Pid}:{first.Start!.Value.Ticks}", _host.Store.Owned);
    }

    [Fact]
    public void SweepWithAStaleList_DoesNotEndAProcessAResetAttachedTo()
    {
        Warm();
        var first = LoseWithWindow(1);                    // P1 is a leftover; app 2 runs in P2
        using var paused = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        _host.OnSnapshot = () => { paused.Set(); resume.Wait(5000); };
        Assert.True(paused.Wait(5000));                   // the sweep is inside CheckEndable(P1), its list already read

        _host.KeepProcessOnRelease = false;               // P2 exits when app 2 is released
        _host.Spawn = SpawnMode.Attach;                   // app 3 attaches to P1, the only SQLACC left
        _world.Fault = (app, op, _) => app == 2 && op == "NewDataSet" ? FakeWorld.Lost() : null;
        Assert.Null(Advancing(Warm));
        Assert.Same(first, _host.ProcessOf(3));

        first.Window = false;                             // P1 now looks endable to the paused sweep
        resume.Set();
        Thread.Sleep(300);
        Assert.DoesNotContain(first.Pid, _host.Ended);
        Assert.True(first.Alive);
    }

    [Fact]
    public void AbandonedAttempt_LeavesAnotherApisRecordAlone()
    {
        var other = "2|999:" + new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks + "|4242:"
            + new DateTime(2024, 1, 2, 0, 0, 0, DateTimeKind.Utc).Ticks;
        _host.Store.Owned = other;
        _host.ApiRunning = (pid, _) => pid == 999;        // the writer still runs: its record is not ours
        _host.HangCreate = true;                          // the create starts a process, then never returns
        Assert.Equal(SqlAccountErrorCodes.SqlAccountNotResponding, Code(Advancing(Warm)));
        Assert.Single(_host.Ended);                       // the abandoned attempt's own process was ended
        Assert.Equal(other, _host.Store.Owned);
        _host.Gate.Set();
    }

    // ---- W3: explicit login with a remembered company password ----

    [Fact]
    public void RememberedLogin_WrongUser_FailsAndStoresNothing()
    {
        _host.RealLoginState = true;
        _host.Remembered = true;
        var helper = new SqlAccountLoginHelper(_factory);
        var saved = File.Exists(Path.Combine(SqlAccountLoginHelper.CredentialsFolder, "credentials.enc"));
        var error = Advancing(() => helper.Login("made-up", "nope"));
        Assert.IsType<InvalidOperationException>(error);
        Assert.Contains("Invalid user name or password", error!.Message);
        Assert.Equal(1, _host.Logouts);
        Assert.Equal(saved, File.Exists(Path.Combine(SqlAccountLoginHelper.CredentialsFolder, "credentials.enc")));
        Assert.Null(_host.Store.Content);                // no identity baseline either
    }

    [Fact]
    public void RememberedLogin_RightUser_Works()
    {
        _host.RealLoginState = true;
        _host.Remembered = true;
        Assert.Null(Advancing(() => _orm.Login("user", "secret")));
        Assert.Equal(1, _host.Logouts);
        Warm();
    }

    [Fact]
    public void NotRemembered_NoLogout()
    {
        _host.RealLoginState = true;
        Assert.NotNull(Advancing(() => _orm.Login("made-up", "nope")));   // checked by SQL Account itself
        Assert.Null(Advancing(() => _orm.Login("user", "secret")));
        Assert.Equal(0, _host.Logouts);
    }

    [Fact]
    public void ProcessNotOurs_NoLogout()
    {
        _host.RealLoginState = true;
        _host.Remembered = true;
        _host.Spawn = SpawnMode.Several;                 // two new processes: not started by us
        Assert.Null(Advancing(() => _orm.Login("user", "secret")));
        Assert.Equal(0, _host.Logouts);
    }

    // ---- W2: bare 0x8000FFFF gets one check read ----

    [Fact]
    public void CatastrophicBeforeSave_CheckLost_IsWriteNotSaved()
    {
        Warm();
        _world.Fault = (app, op, _) => app == 1 && op == "New" ? Catastrophic() : null;
        _host.VerifyFault = () => FakeWorld.Lost();
        Assert.Equal(SqlAccountErrorCodes.WriteNotSaved, Code(Record.Exception(AddDetail)));
        Assert.Equal(0, _world.SaveCount);
    }

    [Fact]
    public void CatastrophicFromSave_CheckLost_IsWriteResultUnknown_AndSavedAtMostOnce()
    {
        Warm();
        _world.Fault = (app, op, _) => app == 1 && op == "Save" ? Catastrophic() : null;
        _host.VerifyFault = () => FakeWorld.Lost();
        Assert.Equal(SqlAccountErrorCodes.WriteResultUnknown, Code(Record.Exception(AddDetail)));
        Assert.Equal(1, _world.SaveCount);
    }

    [Fact]
    public void CatastrophicRead_CheckLost_RecoversAndRetriesOnce()
    {
        Warm();
        _world.Fault = (app, op, _) => app == 1 && op == "NewDataSet" ? Catastrophic() : null;
        _host.VerifyFault = () => FakeWorld.Lost();
        Assert.Null(Advancing(Warm));
        Assert.Equal(2, _world.LastAppId);
    }

    [Fact]
    public void Catastrophic_CheckWorks_OriginalErrorGoesOutAsToday()
    {
        Warm();
        _world.Fault = (app, op, _) => app == 1 && op == "New" ? Catastrophic() : null;
        var error = Record.Exception(AddDetail);
        Assert.IsNotType<SqlAccountRecoveryException>(error);
        Assert.True(SqlAccountSessionClassifier.HasGenericComFailure(error));
        Assert.Equal(1, _host.Verifies);
        Assert.Equal(1, _host.Creates);                   // no reset
        Warm();
    }

    [Fact]
    public void Catastrophic_CheckHangs_IsTreatedAsLost()
    {
        Warm();
        _world.Fault = (app, op, _) => app == 1 && op == "New" ? Catastrophic() : null;
        _host.HangVerify = true;
        Assert.Equal(SqlAccountErrorCodes.WriteNotSaved, Code(Advancing(() => AddDetail())));
        Assert.Equal(0, _world.SaveCount);
        _host.Gate.Set();
    }
}
