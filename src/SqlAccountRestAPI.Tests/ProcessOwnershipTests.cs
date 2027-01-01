using System.Runtime.InteropServices;
using SqlAccountRestAPI.Core;
using SqlAccountRestAPI.Helpers;

namespace SqlAccountRestAPI.Tests;

/// <summary>Stories 2.1 and 2.5: the SQLACC process the API started, closing a leftover, and the reset login rule.</summary>
public class ProcessOwnershipTests : IDisposable
{
    private readonly FakeWorld _world = new();
    private readonly FakeClock _clock = new();
    private readonly FakeHost _host;
    private SqlAccountORM _orm;

    public ProcessOwnershipTests()
    {
        _host = new FakeHost(_world);
        _orm = NewOrm();
    }

    public void Dispose() => _host.Gate.Set();

    private SqlAccountORM NewOrm() =>
        new(new SqlAccountFactory(new SqlAccountRecoveryOptions { Enabled = true }, null, _host, _clock));

    private void Warm() => _orm.Query("SELECT * FROM AR_CUSTOMER");
    private static string Code(Exception? e) => Assert.IsType<SqlAccountRecoveryException>(e).ErrorCode;

    /// <summary>App 1 loses its connection; the next read runs the reset while the clock moves on.</summary>
    /// <summary>Lost without proof (check read times out): the window rule applies as before W4.</summary>
    private Exception? LoseWithoutProofAndRead()
    {
        _host.HangVerify = true;
        _world.Fault = (app, op, _) => app == 1 && op == "NewDataSet" ? FakeWorld.Catastrophic() : null;
        return ReadAdvancing();
    }

    private Exception? LoseAndRead()
    {
        _world.Fault = (app, op, _) => app == 1 && op == "NewDataSet" ? FakeWorld.Lost() : null;
        return ReadAdvancing();
    }

    private Exception? ReadAdvancing()
    {
        var read = Task.Run(() => Record.Exception(Warm));
        for (var i = 0; i < 300 && !read.IsCompleted; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            SpinWait.SpinUntil(() => read.IsCompleted, 50);
        }
        Assert.True(read.IsCompleted, "the reset did not finish in bounded time");
        return read.Result;
    }

    [Fact]
    public void OwnedLeftover_IsEnded_ThenReadSucceeds()
    {
        _host.KeepProcessOnRelease = true;
        Warm();
        var first = _host.ProcessOf(1)!;
        Assert.Null(LoseAndRead());
        Assert.Equal(new[] { first.Pid }, _host.Ended);
        Assert.Equal(2, _world.LastAppId);
    }

    [Fact]
    public void HangingRelease_IsUnblockedByEndingTheProcess()
    {
        _host.ReleaseHangsUntilKilled = true;
        Warm();
        var first = _host.ProcessOf(1)!;
        Assert.Null(LoseAndRead());
        Assert.Contains(first.Pid, _host.Ended);
        Assert.Contains(1, _host.Released);
        Assert.Equal(2, _world.LastAppId);
    }

    [Fact]
    public void ReusedPid_IsNotEnded()
    {
        _host.KeepProcessOnRelease = true;
        Warm();
        var first = _host.ProcessOf(1)!;
        first.Alive = false;
        var other = _host.AddProcess();                   // another program now has the same PID, started later
        other.Pid = first.Pid;
        Assert.Null(LoseAndRead());
        Assert.Empty(_host.Ended);
        Assert.True(other.Alive);
    }

    [Fact]
    public void ProcessWithWindow_IsNotEnded()
    {
        _host.KeepProcessOnRelease = true;
        Warm();
        var first = _host.ProcessOf(1)!;
        first.Window = true;                              // a person may use it now
        Assert.Null(LoseWithoutProofAndRead());
        Assert.Empty(_host.Ended);
        Assert.True(first.Alive);
    }

    [Theory]
    [InlineData(SpawnMode.Several)]
    public void NotOwnedProcess_IsNotEnded_AndNotLoggedInto(SpawnMode spawn)
    {
        _host.Spawn = spawn;
        Warm();
        Assert.Null(_host.Store.Owned);
        Assert.Null(LoseAndRead());
        Assert.Empty(_host.Ended);
        Assert.Equal(0, _host.Logins);
    }

    [Fact]
    public void NotOwnedAndDead_IsInUse_WithoutLogin()
    {
        Warm();
        var person = _host.AddProcess(window: true);      // a person opens SQL Account; COM attaches to it
        _host.Spawn = SpawnMode.Attach;
        _host.Identity = id => id == 1 ? "company-a" : throw FakeWorld.Lost();
        var logins = _host.Logins;
        Assert.Equal(SqlAccountErrorCodes.SqlAccountInUse, Code(LoseAndRead()));
        Assert.Equal(logins, _host.Logins);
        Assert.True(person.Alive);
        Assert.Contains(2, _host.Released);
    }

    [Fact]
    public void NotOwnedHealthySameCompany_IsUsedWithoutLogin()
    {
        Warm();
        _host.AddProcess(window: true);
        _host.Spawn = SpawnMode.Attach;
        var logins = _host.Logins;
        Assert.Null(LoseAndRead());
        Assert.Equal(logins, _host.Logins);
        Assert.Equal(2, _world.LastAppId);
        Assert.Null(_host.Store.Owned);
    }

    [Fact]
    public void NotOwnedOtherCompany_IsCompanyChanged()
    {
        Warm();
        _host.AddProcess(window: true);
        _host.Spawn = SpawnMode.Attach;
        _host.Identity = id => id == 1 ? "company-a" : "company-b";
        var logins = _host.Logins;
        Assert.Equal(SqlAccountErrorCodes.CompanyChanged, Code(LoseAndRead()));
        Assert.Equal(logins, _host.Logins);
    }

    [Fact]
    public void Ownership_SurvivesAFactoryRestart()
    {
        _host.KeepProcessOnRelease = true;
        Warm();
        var first = _host.ProcessOf(1)!;
        Assert.Contains($"{first.Pid}:{first.Start!.Value.Ticks}", _host.Store.Owned);

        _orm = NewOrm();                                  // API restart: the old process is still running
        _world.Fault = (_, _, _) => null;
        var read = Task.Run(() => Record.Exception(Warm));
        for (var i = 0; i < 300 && !read.IsCompleted; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            SpinWait.SpinUntil(() => read.IsCompleted, 50);
        }
        Assert.Null(read.Result);
        Assert.Equal(new[] { first.Pid }, _host.Ended);
        Assert.False(first.Alive);
        Assert.Equal(2, _world.LastAppId);
    }

    [Fact]
    public void RecoveryDisabled_TouchesNoProcessOrRecord()
    {
        var legacy = new SqlAccountORM(new SqlAccountFactory(new SqlAccountRecoveryOptions { Enabled = false }, null, _host, _clock));
        legacy.Query("SELECT * FROM AR_CUSTOMER");
        Assert.Equal(0, _host.ProcessCalls);
    }

    [Fact]
    public void ComUnexpected_IsLostOnlyWithTheConfirmedText()
    {
        const int unexpected = unchecked((int)0x8000FFFF);
        Assert.True(SqlAccountSessionClassifier.IsSessionLost(new COMException("Error writing data to the connection.", unexpected)));
        Assert.False(SqlAccountSessionClassifier.IsSessionLost(new COMException("Catastrophic failure", unexpected)));
    }

    // ---- P1: a process we started is recorded at once, so a failed attempt's leftover is closed next time ----

    /// <summary>App 1 is lost; the reset starts app 2 in a new process, then Login fails and that process lingers.</summary>
    private FakeProcess FailLoginInStartedProcess()
    {
        _host.KeepProcessOnRelease = true;
        Warm();
        _host.LoginFault = () => _host.Creates == 2 ? new Exception("Unable to open the database") : null;
        Assert.NotNull(LoseAndRead());
        var second = _host.ProcessOf(2)!;
        Assert.True(second.Alive);
        Assert.Contains($"{second.Pid}:{second.Start!.Value.Ticks}", _host.Store.Owned);
        _host.LoginFault = () => null;
        _clock.Advance(TimeSpan.FromMinutes(2));          // past the backoff
        return second;
    }

    [Fact]
    public void FailedLoginLeftover_IsClosedOnTheNextAttempt_ThenWorks()
    {
        var second = FailLoginInStartedProcess();
        Assert.Null(ReadAdvancing());
        Assert.Contains(second.Pid, _host.Ended);
        Assert.False(second.Alive);
        Assert.Equal(3, _world.LastAppId);
    }

    [Fact]
    public void FailedLoginLeftover_IsClosedAfterAnApiRestart()
    {
        var second = FailLoginInStartedProcess();
        _orm = NewOrm();
        Assert.Null(ReadAdvancing());
        Assert.Contains(second.Pid, _host.Ended);
        Assert.Equal(3, _world.LastAppId);
    }

    // ---- P2: one unreadable SQLACC of another user does not stop ownership ----

    [Fact]
    public void UnreadableOtherProcess_OursIsStillOwnedAndEnded()
    {
        var foreign = _host.AddProcess(session: 7);
        foreign.Start = null;
        _host.KeepProcessOnRelease = true;
        Warm();
        var first = _host.ProcessOf(1)!;
        Assert.Null(LoseAndRead());
        Assert.Equal(new[] { first.Pid }, _host.Ended);
        Assert.True(foreign.Alive);
    }

    // ---- P3: started by us in another session: Login allowed, never ended ----

    [Fact]
    public void StartedInOtherSession_IsLoggedInto_ButNeverEnded()
    {
        _host.Spawn = SpawnMode.OtherSession;
        _host.KeepProcessOnRelease = true;
        Warm();
        Assert.Equal(1, _host.Logins);
        var first = _host.ProcessOf(1)!;
        Assert.Null(LoseAndRead());
        Assert.Equal(2, _host.Logins);
        Assert.Empty(_host.Ended);
        Assert.True(first.Alive);
    }

    // ---- Review round 3 ----

    /// <summary>A second API instance starts while the first (the writer of the record) may still run.</summary>
    private FakeProcess LeftoverFromEarlierApi(bool writerRunning)
    {
        _host.KeepProcessOnRelease = true;
        Warm();
        var first = _host.ProcessOf(1)!;
        var writer = _host.ApiProcess;
        _host.ApiProcess = (writer.Pid + 1, writer.StartTimeUtc.AddMinutes(1));
        _host.ApiRunning = (pid, start) => writerRunning && pid == writer.Pid && start == writer.StartTimeUtc;
        _orm = NewOrm();
        Assert.Null(ReadAdvancing());
        return first;
    }

    [Fact]
    public void RecordOfARunningApi_IsNotAdopted()
    {
        var first = LeftoverFromEarlierApi(writerRunning: true);
        Assert.Empty(_host.Ended);
        Assert.True(first.Alive);
    }

    [Fact]
    public void RecordOfAGoneApi_IsAdoptedAndEnded()
    {
        var first = LeftoverFromEarlierApi(writerRunning: false);
        Assert.Equal(new[] { first.Pid }, _host.Ended);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void WindowProtectsOnlyOutsideSessionZero(int session, bool ended)
    {
        _host.Session = session;
        _host.KeepProcessOnRelease = true;
        Warm();
        var first = _host.ProcessOf(1)!;
        first.Window = true;
        Assert.Null(LoseWithoutProofAndRead());
        Assert.Equal(ended, _host.Ended.Contains(first.Pid));
        Assert.Equal(!ended, first.Alive);
    }

    [Fact]
    public void LingeringProcess_IsEndedAfterAboutTwoSeconds()
    {
        _host.KeepProcessOnRelease = true;
        Warm();
        var first = _host.ProcessOf(1)!;
        _world.Fault = (app, op, _) => app == 1 && op == "NewDataSet" ? FakeWorld.Lost() : null;
        var start = _clock.UtcNow;
        var read = Task.Run(() => Record.Exception(Warm));
        while (!read.IsCompleted && !_host.Ended.Contains(first.Pid) && _clock.UtcNow - start < TimeSpan.FromSeconds(30))
        {
            _clock.Advance(TimeSpan.FromMilliseconds(500));
            SpinWait.SpinUntil(() => read.IsCompleted || _host.Ended.Contains(first.Pid), 20);
        }
        Assert.Contains(first.Pid, _host.Ended);
        Assert.InRange(_clock.UtcNow - start, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4));
        Assert.True(read.Wait(5000));
        Assert.Null(read.Result);
    }

    [Fact]
    public void CompanyChangedInAProcessWeDidNotStart_SaysCloseSqlAccountFirst()
    {
        Warm();
        _host.AddProcess(window: true);
        _host.Spawn = SpawnMode.Attach;
        _host.Identity = id => id == 1 ? "company-a" : "company-b";
        var first = Assert.IsType<SqlAccountRecoveryException>(LoseAndRead());
        Assert.Equal(SqlAccountErrorCodes.CompanyChanged, first.ErrorCode);
        Assert.Contains("Close SQL Account first, then log in through /api/app/login", first.Message);
        var later = Assert.IsType<SqlAccountRecoveryException>(Record.Exception(Warm));
        Assert.Equal(SqlAccountErrorCodes.CompanyChanged, later.ErrorCode);
        Assert.Equal(first.Message, later.Message);
    }
}
