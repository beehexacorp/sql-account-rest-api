using SqlAccountRestAPI.Core;

namespace SqlAccountRestAPI.Tests;

/// <summary>Review round 2: the company baseline survives a restart (fix 1); an identity-read hang does not block login (fix 2).</summary>
public class IdentityStoreTests : IDisposable
{
    private readonly FakeIdentityStore _store = new();
    private readonly List<FakeHost> _hosts = new();
    private readonly FakeClock _clock = new();

    public void Dispose() => _hosts.ForEach(h => h.Gate.Set());

    /// <summary>A new factory on the same store, as after an API restart.</summary>
    private (FakeHost host, SqlAccountORM orm, FakeWorld world) Start(bool enabled = true, Func<int, string>? identity = null)
    {
        var world = new FakeWorld();
        var host = new FakeHost(world) { Store = _store };
        if (identity != null) host.Identity = identity;
        _hosts.Add(host);
        var factory = new SqlAccountFactory(new SqlAccountRecoveryOptions { Enabled = enabled }, null, host, _clock);
        return (host, new SqlAccountORM(factory), world);
    }

    private static void Warm(SqlAccountORM orm) => orm.Query("SELECT * FROM AR_CUSTOMER");
    private static string Code(Exception? e) => Assert.IsType<SqlAccountRecoveryException>(e).ErrorCode;
    private static readonly string HashA = SqlAccountFactory.HashIdentity("company-a");

    [Fact]
    public void NoFile_FirstStartIsAccepted_AndTheHashIsStored()
    {
        var (_, orm, _) = Start();
        Warm(orm);
        Assert.Equal(HashA, _store.Content);
    }

    [Fact]
    public void StoredValue_IsAHash_NotTheIdentity()
    {
        var (_, orm, _) = Start(identity: _ => @"C:\data\COMPANY.FDB");
        Warm(orm);
        Assert.Matches("^[0-9a-f]{64}$", _store.Content);
        Assert.DoesNotContain("COMPANY", _store.Content!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RestartWithMatchingHash_Works()
    {
        _store.Content = HashA;
        var (host, orm, _) = Start();
        Warm(orm);
        Assert.Equal(1, host.Creates);
    }

    [Fact]
    public void CompanyChanged_SurvivesARestart_AndIsLiftedByExplicitLogin()
    {
        var (_, orm1, _) = Start();
        Warm(orm1);                                       // baseline company-a stored

        var (host, orm2, world) = Start(identity: _ => "company-b");   // restart; SQL Account opens another company
        Assert.Equal(SqlAccountErrorCodes.CompanyChanged, Code(Record.Exception(() => Warm(orm2))));
        Assert.Equal(SqlAccountErrorCodes.CompanyChanged, Code(Record.Exception(() => Warm(orm2))));
        Assert.Equal(0, world.NewDataSetCount);

        orm2.Login("user", "secret");
        Warm(orm2);
        Assert.Equal(SqlAccountFactory.HashIdentity("company-b"), _store.Content);
    }

    [Fact]
    public void StoredHash_WithUnreadableIdentity_GoesToBackoff()
    {
        _store.Content = HashA;
        var (host, orm, _) = Start(identity: _ => throw new Exception("no permission"));
        Assert.Equal(SqlAccountErrorCodes.DbConnectionLost, Code(Record.Exception(() => Warm(orm))));
        Assert.Equal(SqlAccountErrorCodes.RecoveryBackoff, Code(Record.Exception(() => Warm(orm))));
        Assert.Equal(0, host.Verifies);
    }

    [Theory]
    [InlineData("not-a-hash")]
    [InlineData("")]
    [InlineData(null)]
    public void CorruptOrUnreadableFile_GivesLoginRequired(string? content)
    {
        if (content == null) _store.LoadFault = new IOException("locked");
        else _store.Content = content;
        var (host, orm, _) = Start();
        Assert.Equal(SqlAccountErrorCodes.LoginRequired, Code(Record.Exception(() => Warm(orm))));
        Assert.Equal(0, host.Creates);
    }

    [Fact]
    public void ExplicitLogin_WithUnreadableIdentity_ClearsTheFile()
    {
        _store.Content = HashA;
        var (_, orm, _) = Start(identity: _ => throw new Exception("no permission"));
        orm.Login("user", "secret");
        Assert.Null(_store.Content);
    }

    [Fact]
    public void FailedExplicitLogin_KeepsTheFile()
    {
        _store.Content = HashA;
        var (host, orm, _) = Start(identity: _ => "company-b");
        host.LoginFault = () => new Exception("Invalid password");
        Assert.NotNull(Record.Exception(() => orm.Login("user", "secret")));
        Assert.Equal(HashA, _store.Content);
    }

    [Fact]
    public void SaveFailure_DoesNotFailTheRequest()
    {
        _store.SaveFault = new UnauthorizedAccessException("denied");
        var (_, orm, _) = Start();
        Warm(orm);
        Assert.Null(_store.Content);
    }

    [Fact]
    public void Disabled_NeverTouchesTheStore()
    {
        var (host, orm, _) = Start(enabled: false);
        Warm(orm);
        orm.Login("user", "secret");
        Assert.Equal(0, _store.Calls);
    }

    [Fact]
    public void IdentityReadHang_ThenExplicitLogin_Succeeds()
    {
        var calls = 0;
        FakeHost? h = null;
        var (host, orm, world) = Start(identity: _ =>
        {
            var n = Interlocked.Increment(ref calls);
            if (n == 1) throw new Exception("not yet readable");   // first start: accepted with no identity
            if (n == 2) { h!.Gate.Wait(); return "company-a"; }    // the capture during the first request hangs
            return "company-a";
        });
        h = host;
        var hung = Task.Run(() => Record.Exception(() => Warm(orm)));
        for (var i = 0; i < 300 && !hung.IsCompleted; i++) { _clock.Advance(TimeSpan.FromSeconds(1)); SpinWait.SpinUntil(() => hung.IsCompleted, 20); }
        var error = hung.Result;
        Assert.Equal(SqlAccountErrorCodes.SqlAccountNotResponding, Code(error));
        Assert.Contains("database read does not answer", error!.Message);

        orm.Login("user", "secret");                      // drops the app without probe or Logout
        Assert.Equal(0, host.Apps[0].LogoutCalls);
        Warm(orm);
        Assert.Equal(2, world.LastAppId);
        Assert.Equal(HashA, _store.Content);
    }

    [Fact]
    public void IsLoginHang_StillRefusesExplicitLogin()
    {
        var (host, orm, _) = Start();
        Warm(orm);
        host.ProbeResult = SqlAccountProbeResult.NotResponding;
        var login = Task.Run(() => Record.Exception(() => orm.Login("user", "secret")));
        for (var i = 0; i < 300 && !login.IsCompleted; i++) { _clock.Advance(TimeSpan.FromSeconds(1)); SpinWait.SpinUntil(() => login.IsCompleted, 20); }
        Assert.Equal(SqlAccountErrorCodes.SqlAccountNotResponding, Code(login.Result));
        Assert.Equal(1, host.Creates);
    }
}
