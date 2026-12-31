using SqlAccountRestAPI.Controllers;
using SqlAccountRestAPI.Core;
using SqlAccountRestAPI.Helpers;

namespace SqlAccountRestAPI.Tests;

public class SessionManagerTests : IDisposable
{
    private readonly FakeWorld _world = new();
    private readonly FakeClock _clock = new();
    private readonly FakeHost _host;
    private readonly SqlAccountFactory _factory;
    private readonly SqlAccountORM _orm;

    public SessionManagerTests() : this(enabled: true) { }

    private SessionManagerTests(bool enabled)
    {
        _host = new FakeHost(_world);
        _factory = new SqlAccountFactory(new SqlAccountRecoveryOptions { Enabled = enabled }, null, _host, _clock);
        _orm = new SqlAccountORM(_factory);
    }

    public void Dispose() => _host.Gate.Set();

    /// <summary>Runs the action on another thread and moves the fake clock by step until it finishes.</summary>
    private Exception? Advancing(Action action, TimeSpan step)
    {
        var task = Task.Run(action);
        for (var i = 0; i < 300 && !task.IsCompleted; i++)
        {
            _clock.Advance(step);
            SpinWait.SpinUntil(() => task.IsCompleted, 20);
        }
        Assert.True(task.IsCompleted, "the call did not finish in bounded time");
        return task.Exception?.InnerException;
    }

    private static string Code(Exception? e) => Assert.IsType<SqlAccountRecoveryException>(e).ErrorCode;

    private void Warm() => _orm.Query("SELECT * FROM AR_CUSTOMER");

    [Fact]
    public void TenConcurrentFailures_CauseOneReset()
    {
        Warm();
        using var arrived = new CountdownEvent(10);
        _world.Fault = (app, op, _) =>
        {
            if (app != 1 || op != "NewDataSet") return null;
            arrived.Signal();
            arrived.Wait(TimeSpan.FromSeconds(5));
            return FakeWorld.Lost();
        };
        var tasks = Enumerable.Range(0, 10).Select(_ => Task.Run(() => _orm.Query("SELECT * FROM AR_CUSTOMER"))).ToArray();
        Task.WaitAll(tasks, TimeSpan.FromSeconds(10));
        Assert.All(tasks, t => Assert.Single(t.Result));
        Assert.Equal(2, _host.Creates);
    }

    [Fact]
    public void Reset_WaitsForRunningWrite_AndNeverCutsIt()
    {
        Warm();
        var helper = new SqlAccountBizObjectHelper(_orm);
        using var inWrite = new ManualResetEventSlim();
        using var releaseWrite = new ManualResetEventSlim();
        _world.Hook = (app, op) => { if (app == 1 && op == "New") { inWrite.Set(); releaseWrite.Wait(TimeSpan.FromSeconds(10)); } };
        _world.Fault = (app, op, sql) => app == 1 && op == "NewDataSet" ? FakeWorld.Lost() : null;

        var write = Task.Run(() => helper.AddDetail("SL_SO", new Dictionary<string, object?> { ["CODE"] = "C1" }));
        Assert.True(inWrite.Wait(TimeSpan.FromSeconds(5)));
        var read = Task.Run(() => _orm.Query("SELECT * FROM AR_CUSTOMER"));
        Assert.False(read.Wait(200));
        Assert.Equal(1, _host.Creates);

        releaseWrite.Set();
        Assert.NotNull(write.Result);
        Assert.Single(read.Result);
        var log = _world.Log.ToList();
        Assert.True(log.IndexOf("save@app1") < log.IndexOf("create2"));
        Assert.Equal(1, _world.SaveCount);
    }

    [Fact]
    public void Reset_GivesUpAfter30Seconds_OnTheFakeClock()
    {
        Warm();
        var helper = new SqlAccountBizObjectHelper(_orm);
        using var inWrite = new ManualResetEventSlim();
        using var releaseWrite = new ManualResetEventSlim();
        _world.Hook = (app, op) => { if (app == 1 && op == "New") { inWrite.Set(); releaseWrite.Wait(TimeSpan.FromSeconds(10)); } };
        var faults = 0;
        _world.Fault = (app, op, sql) =>
        {
            if (app != 1 || op != "NewDataSet") return null;
            Interlocked.Increment(ref faults);
            return FakeWorld.Lost();
        };

        var write = Task.Run(() => helper.AddDetail("SL_SO", new Dictionary<string, object?>()));
        Assert.True(inWrite.Wait(TimeSpan.FromSeconds(5)));
        var read = Task.Run(() => _orm.Query("SELECT * FROM AR_CUSTOMER"));
        // One jump once the reset waits for the hung write; a second jump would expire the 5 s backoff.
        _clock.AdvanceOncePastWait(read, TimeSpan.FromSeconds(31), () => Volatile.Read(ref faults) > 0);

        var error = Assert.Throws<AggregateException>(() => read.Wait()).InnerException!;
        Assert.Equal(SqlAccountErrorCodes.DbConnectionLost, Code(error));
        Assert.Equal(1, _host.Creates);

        releaseWrite.Set();
        Assert.NotNull(write.Result);
        Assert.Equal(SqlAccountErrorCodes.RecoveryBackoff, Code(Record.Exception(Warm)));
        _clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Single(_orm.Query("SELECT * FROM AR_CUSTOMER"));
        Assert.Equal(2, _host.Creates);
    }

    [Fact]
    public void FailedResets_BackOff_WithoutTouchingCom()
    {
        _host.LoginFault = () => new Exception("boom");
        Assert.Equal(SqlAccountErrorCodes.DbConnectionLost, Code(Record.Exception(Warm)));
        Assert.Equal(1, _host.Creates);

        Assert.Equal(SqlAccountErrorCodes.RecoveryBackoff, Code(Record.Exception(Warm)));
        Assert.Equal(1, _host.Creates);
        Assert.Equal(0, _host.Probes);

        _clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(SqlAccountErrorCodes.DbConnectionLost, Code(Record.Exception(Warm)));
        Assert.Equal(2, _host.Creates);

        _clock.Advance(TimeSpan.FromSeconds(14));
        Assert.Equal(SqlAccountErrorCodes.RecoveryBackoff, Code(Record.Exception(Warm)));
        Assert.Equal(2, _host.Creates);

        _host.LoginFault = () => null;
        _clock.Advance(TimeSpan.FromSeconds(1));
        Warm();
        Assert.Equal(3, _host.Creates);
    }

    [Fact]
    public void ReadDropsOnce_ReturnsTheResult()
    {
        Warm();
        _world.Fault = (app, op, _) => app == 1 && op == "NewDataSet" ? FakeWorld.Lost() : null;
        Assert.Single(_orm.Query("SELECT * FROM AR_CUSTOMER"));
        Assert.Equal(2, _host.Creates);
    }

    [Fact]
    public void ReadDropsTwice_ReturnsAnError_WithoutLooping()
    {
        Warm();
        var before = _world.NewDataSetCount;
        _world.Fault = (_, op, _) => op == "NewDataSet" ? FakeWorld.Lost() : null;
        Assert.Equal(SqlAccountErrorCodes.DbConnectionLost, Code(Record.Exception(Warm)));
        Assert.Equal(2, _world.NewDataSetCount - before);
        Assert.Equal(2, _host.Creates);
    }

    public static TheoryData<string, string, string, int> WriteCases()
    {
        var data = new TheoryData<string, string, string, int>();
        foreach (var path in new[] { "AddDetail", "Update", "Transfer", "AddPayment" })
        {
            data.Add(path, "before", SqlAccountErrorCodes.WriteNotSaved, 0);
            data.Add(path, "save", SqlAccountErrorCodes.WriteResultUnknown, 1);
            data.Add(path, "after", SqlAccountErrorCodes.WriteResultUnknown, 1);
        }
        return data;
    }

    private object RunWrite(string path) => path switch
    {
        "AddDetail" => new SqlAccountBizObjectHelper(_orm).AddDetail("SL_SO", new Dictionary<string, object?> { ["CODE"] = "C1" }),
        "Update" => new SqlAccountBizObjectHelper(_orm).Update("SL_SO", "DocKey", "DOCNO", "D1", new Dictionary<string, object?> { ["CODE"] = "C1" }),
        "Transfer" => new SqlAccountBizObjectHelper(_orm).Transfer("SL_SO", "SL_IV", "D1"),
        "AddPayment" => new SqlAccountCustomerHelper(_orm).AddPayment("0", "D1", "CASH", "P1"),
        _ => throw new ArgumentException(path),
    };

    [Theory]
    [MemberData(nameof(WriteCases))]
    public void Write_CallsSaveAtMostOnce_WithTheRightCode(string path, string stage, string expected, int saves)
    {
        Warm();
        _world.Fault = (_, op, arg) => stage switch
        {
            "before" when op == "DataSets.Find" => FakeWorld.Lost(),
            "save" when op == "Save" => FakeWorld.Lost(),
            "after" when op == "FieldRead" && _world.SaveCount > 0 => FakeWorld.Lost(),
            _ => null,
        };
        Assert.Equal(expected, Code(Record.Exception(() => RunWrite(path))));
        Assert.Equal(saves, _world.SaveCount);
        Assert.Equal(1, _host.Creates);

        _world.Fault = (_, _, _) => null;
        Warm();
        Assert.Equal(2, _host.Creates);
        Assert.Equal(saves, _world.SaveCount);
    }

    [Theory]
    [InlineData("AddDetail")]
    [InlineData("Update")]
    [InlineData("Transfer")]
    [InlineData("AddPayment")]
    public void Write_Succeeds_WithOneSave(string path)
    {
        Assert.NotNull(RunWrite(path));
        Assert.Equal(1, _world.SaveCount);
    }

    [Fact]
    public void NestedReadInsideTransfer_DoesNotResetOrRetry()
    {
        Warm();
        var before = _world.NewDataSetCount;
        _world.Fault = (_, op, _) => op == "NewDataSet" ? FakeWorld.Lost() : null;
        Assert.Equal(SqlAccountErrorCodes.WriteNotSaved, Code(Record.Exception(() => RunWrite("Transfer"))));
        Assert.Equal(1, _world.NewDataSetCount - before);
        Assert.Equal(1, _host.Creates);
        Assert.Equal(0, _world.SaveCount);
    }

    [Fact]
    public void BadSqlAndOrdinaryErrors_CauseNoReset_AndKeepTheirException()
    {
        Warm();
        var badSql = new InvalidOperationException("Dynamic SQL Error. Token unknown");
        _world.Fault = (_, op, _) => op == "NewDataSet" ? badSql : null;
        Assert.Same(badSql, Record.Exception(Warm));

        var validation = new Exception("Customer code is required");
        _world.Fault = (_, op, _) => op == "Save" ? validation : null;
        Assert.Same(validation, Record.Exception(() => RunWrite("AddDetail")));
        Assert.Equal(1, _host.Creates);
        Assert.Null(SqlAccountRecoveryException.FindErrorCode(validation));
    }

    [Fact]
    public void QueryEndpoint_NonSelectIsNotRetried_AndReportsUnknownResult()
    {
        var helper = new SqlAccountBizObjectHelper(_orm);
        Warm();
        var before = _world.NewDataSetCount;
        _world.Fault = (app, op, _) => app == 1 && op == "NewDataSet" ? FakeWorld.Lost() : null;
        var error = Record.Exception(() => helper.Query("UPDATE X SET A=1", 0, 0));
        Assert.Equal(SqlAccountErrorCodes.WriteResultUnknown, Code(error));
        Assert.Contains("may have run", error!.Message);
        Assert.Equal(1, _world.NewDataSetCount - before);
        Assert.Equal(1, _host.Creates);

        Assert.Single(helper.Query(" -- note\n/* c */ with t as (select 1 from x) select * from t", 0, 0));
        Assert.Equal(2, _host.Creates);
    }

    [Fact]
    public void WriteRefusedBeforeStart_KeepsItsCode_AndSaysNothingWasSent()
    {
        _host.LoginFault = () => new Exception("boom");
        Record.Exception(Warm);
        var error = Record.Exception(() => RunWrite("AddDetail"));
        Assert.Equal(SqlAccountErrorCodes.RecoveryBackoff, Code(error));
        Assert.Contains("Nothing was sent", error!.Message);
        Assert.Equal(0, _world.SaveCount);
    }

    [Fact]
    public void NotResponding_ReportsWithoutClosing_AndStartsNoSecondProbe()
    {
        Warm();
        _host.ProbeResult = SqlAccountProbeResult.NotResponding;
        Assert.Equal(SqlAccountErrorCodes.SqlAccountNotResponding, Code(Advancing(Warm, TimeSpan.FromSeconds(1))));
        Assert.Equal(2, _host.IsLoginCalls);
        Assert.Equal(SqlAccountErrorCodes.SqlAccountNotResponding, Code(Record.Exception(Warm)));
        Assert.Equal(SqlAccountErrorCodes.SqlAccountNotResponding, Code(Record.Exception(Warm)));
        Assert.Equal(2, _host.IsLoginCalls);

        _host.ProbeResult = SqlAccountProbeResult.Ok;
        _host.Gate.Set();
        SpinWait.SpinUntil(() => false, 100);
        Warm();
        Assert.Equal(3, _host.IsLoginCalls);
        Assert.Equal(0, _host.Closes);
        Assert.Equal(1, _host.Creates);
    }

    [Fact]
    public void Probe_LoggedOut_ResetsWithoutClosingSqlAccount()
    {
        Warm();
        _host.ProbeResult = SqlAccountProbeResult.LoggedOut;
        Assert.Equal(SqlAccountErrorCodes.DbConnectionLost, Code(Record.Exception(Warm)));
        Assert.Equal(2, _host.Creates);
        Assert.Equal(0, _host.Closes);
    }

    [Fact]
    public void MissingCredentials_RequireLogin_UntilExplicitLogin()
    {
        _host.Credentials = new();
        Assert.Equal(SqlAccountErrorCodes.LoginRequired, Code(Record.Exception(Warm)));
        Assert.Equal(SqlAccountErrorCodes.LoginRequired, Code(Record.Exception(Warm)));
        Assert.Equal(0, _host.Creates);

        _orm.Login("user", "secret");
        Warm();
        Assert.Equal(1, _host.Creates);
    }

    [Fact]
    public void WrongPassword_StopsAutomaticLogin()
    {
        _host.LoginFault = () => new Exception("Invalid password");
        Assert.Equal(SqlAccountErrorCodes.LoginRequired, Code(Record.Exception(Warm)));
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(SqlAccountErrorCodes.LoginRequired, Code(Record.Exception(Warm)));
        Assert.Equal(1, _host.Creates);
    }

    [Fact]
    public void DifferentCompanyAfterReset_NothingReachesIt()
    {
        Warm();
        _host.Identity = app => app == 1 ? "company-a" : "company-b";
        _world.Fault = (app, op, _) => app == 1 && op == "NewDataSet" ? FakeWorld.Lost() : null;
        Assert.Equal(SqlAccountErrorCodes.CompanyChanged, Code(Record.Exception(Warm)));
        var queriesBefore = _world.NewDataSetCount;

        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(SqlAccountErrorCodes.CompanyChanged, Code(Record.Exception(Warm)));
        Assert.Equal(SqlAccountErrorCodes.CompanyChanged, Code(Record.Exception(() => RunWrite("AddDetail"))));
        Assert.Equal(queriesBefore, _world.NewDataSetCount);
        Assert.Equal(0, _world.SaveCount);
        Assert.Equal(2, _host.Creates);
    }

    [Fact]
    public void SameCompanyAfterReset_Recovers()
    {
        Warm();
        _world.Fault = (app, op, _) => app == 1 && op == "NewDataSet" ? FakeWorld.Lost() : null;
        Warm();
        Assert.Equal(2, _host.Creates);
        Assert.Equal(2, _host.IdentityReads);
    }

    [Fact]
    public void UnreadableIdentity_FailsTheReset()
    {
        Warm();
        _host.Identity = app => app == 1 ? "company-a" : throw new Exception("no permission");
        _world.Fault = (app, op, _) => app == 1 && op == "NewDataSet" ? FakeWorld.Lost() : null;
        Assert.Equal(SqlAccountErrorCodes.DbConnectionLost, Code(Record.Exception(Warm)));
        Assert.Equal(SqlAccountErrorCodes.RecoveryBackoff, Code(Record.Exception(Warm)));
        Assert.Equal(2, _host.Creates);
    }

    [Fact]
    public void ExplicitLogin_SetsANewBaseline()
    {
        Warm();
        _host.Identity = app => app == 1 ? "company-a" : "company-b";
        _world.Fault = (app, op, _) => app == 1 && op == "NewDataSet" ? FakeWorld.Lost() : null;
        Assert.Equal(SqlAccountErrorCodes.CompanyChanged, Code(Record.Exception(Warm)));

        _orm.Login("user", "secret");   // creates app 3, company-b is the new baseline
        _world.Fault = (app, op, _) => app == 3 && op == "NewDataSet" ? FakeWorld.Lost() : null;
        Warm();                          // lost on app 3, reset to app 4 (company-b): recovers
        Assert.Equal(4, _host.Creates);
    }

    [Fact]
    public void LostSessionWithoutIdentity_DoesNotReset()
    {
        _host.Identity = _ => throw new Exception("no permission");
        _orm.Login("user", "secret");
        Warm();
        _world.Fault = (_, op, _) => op == "NewDataSet" ? FakeWorld.Lost() : null;
        Assert.Equal(SqlAccountErrorCodes.LoginRequired, Code(Record.Exception(Warm)));
        Assert.Equal(1, _host.Creates);
    }

    [Fact]
    public void Disabled_KeepsOldBehaviour()
    {
        var t = new SessionManagerTests(enabled: false);
        t._factory.GetInstance();
        t._host.ProbeResult = SqlAccountProbeResult.LoggedOut;
        t._factory.GetInstance();
        Assert.Equal(1, t._host.Closes);
        Assert.Equal(new[] { TimeSpan.FromSeconds(5) }, t._clock.Sleeps);
        Assert.Equal(2, t._host.Creates);
        Assert.Equal(0, t._host.IdentityReads);

        t._host.ProbeResult = SqlAccountProbeResult.Ok;
        var lost = FakeWorld.Lost();
        t._world.Fault = (_, op, _) => op == "NewDataSet" ? lost : null;
        Assert.Same(lost, Record.Exception(t.Warm));
        t._world.Fault = (_, op, _) => op == "Save" ? lost : null;
        Assert.Same(lost, Record.Exception(() => t.RunWrite("AddDetail")));
        Assert.Equal(1, t._world.SaveCount);
    }

    [Fact]
    public void ErrorResponse_AddsErrorCodeOnlyForSessionErrors()
    {
        var plain = SqlAccountErrorResponse.Create(new Exception("x"));
        Assert.Null(plain.GetType().GetProperty("errorCode"));
        var wrapped = new InvalidOperationException("Login failed", new SqlAccountRecoveryException(SqlAccountErrorCodes.LoginRequired, "m"));
        var withCode = SqlAccountErrorResponse.Create(wrapped);
        Assert.Equal(SqlAccountErrorCodes.LoginRequired, withCode.GetType().GetProperty("errorCode")!.GetValue(withCode));
    }
}
