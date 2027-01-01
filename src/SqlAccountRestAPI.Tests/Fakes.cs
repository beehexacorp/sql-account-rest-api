using System.Collections.Concurrent;
using SqlAccountRestAPI.Core;

namespace SqlAccountRestAPI.Tests;

/// <summary>Shared state of the fake SQL Account: counters, an event log and fault hooks.</summary>
public class FakeWorld
{
    public ConcurrentQueue<string> Log { get; } = new();
    public int SaveCount;
    public int NewDataSetCount;
    public int LastAppId;
    /// <summary>(appId, operation, argument) → exception to throw, or null.</summary>
    public Func<int, string, string, Exception?> Fault { get; set; } = (_, _, _) => null;
    /// <summary>Called before the fault check; lets a test block an operation.</summary>
    public Action<int, string> Hook { get; set; } = (_, _) => { };
    public Func<string, List<Dictionary<string, object>>> Rows { get; set; } = DefaultRows;

    public void Call(int appId, string operation, string argument = "")
    {
        Hook(appId, operation);
        var fault = Fault(appId, operation, argument);
        if (fault != null) throw fault;
    }

    public static List<Dictionary<string, object>> DefaultRows(string sql)
    {
        if (sql.Contains("OFFSET 100")) return new();
        return new() { new() { ["DOCKEY"] = 1, ["DOCNO"] = "D1", ["CODE"] = "C1", ["DOCAMT"] = 10, ["DTLKEY"] = 5, ["AMOUNT"] = 10 } };
    }

    public static Exception Lost() => new Exception("Error writing data to the connection.");
    /// <summary>A bare E_UNEXPECTED; with FakeHost.HangVerify its check read times out: lost, but no proof (W4).</summary>
    public static Exception Catastrophic() => new System.Runtime.InteropServices.COMException("Catastrophic failure", unchecked((int)0x8000FFFF));
}

public class FakeField
{
    private readonly FakeWorld _world;
    private readonly int _appId;
    private object? _value;
    public FakeField(FakeWorld world, int appId, string name, object? value) { _world = world; _appId = appId; FieldName = name; _value = value; }
    public string FieldName { get; }
    public object? value
    {
        get { _world.Call(_appId, "FieldRead", FieldName); return _value; }
        set { _world.Call(_appId, "FieldWrite", FieldName); _value = value; }
    }
    public string? AsString => _value?.ToString();
    public object? AsFloat { get; set; }
}

public class FakeFields
{
    private readonly List<FakeField> _fields;
    public FakeFields(List<FakeField> fields) { _fields = fields; }
    public int Count => _fields.Count;
    public FakeField Items(int i) => _fields[i];
}

/// <summary>A query result or a biz object dataset.</summary>
public class FakeDataset
{
    private readonly FakeWorld _world;
    private readonly int _appId;
    private readonly List<Dictionary<string, object>> _rows;
    private readonly Dictionary<string, FakeField> _edit = new();
    private int _index;
    public FakeDataset(FakeWorld world, int appId, List<Dictionary<string, object>> rows) { _world = world; _appId = appId; _rows = rows; }
    public void First() => _index = 0;
    public void Next() => _index++;
    public bool eof => _index >= _rows.Count;
    public FakeFields Fields => _rows.Count > 0 && _index < _rows.Count
        ? new FakeFields(_rows[_index].Select(kv => new FakeField(_world, _appId, kv.Key, kv.Value)).ToList())
        : new FakeFields(_edit.Values.ToList());
    public FakeField Findfield(string name)
    {
        if (!_edit.TryGetValue(name, out var field)) _edit[name] = field = new FakeField(_world, _appId, name, null);
        return field;
    }
    public FakeField FindField(string name) => Findfield(name);
    public int RecordCount => 0;
    public void Post() => _world.Call(_appId, "Post");
    public void Edit() { }
    public void Append() { }
    public bool Locate(string keys, object values, bool a, bool b) => false;
}

public class FakeDbManager
{
    private readonly FakeWorld _world;
    private readonly int _appId;
    public FakeDbManager(FakeWorld world, int appId) { _world = world; _appId = appId; }
    public FakeDataset NewDataSet(string sql)
    {
        Interlocked.Increment(ref _world.NewDataSetCount);
        _world.LastAppId = _appId;
        _world.Call(_appId, "NewDataSet", sql);
        return new FakeDataset(_world, _appId, _world.Rows(sql));
    }
}

public class FakeParam { public object? Value { get; set; } }
public class FakeParams { public FakeParam Find(string name) => new(); }

public class FakeDataSets
{
    private readonly FakeBizObject _owner;
    public FakeDataSets(FakeBizObject owner) { _owner = owner; }
    public FakeDataset Find(string name) => _owner.Dataset(name);
}

public class FakeBizObject
{
    private readonly FakeWorld _world;
    private readonly int _appId;
    private readonly Dictionary<string, FakeDataset> _datasets = new();
    public FakeBizObject(FakeWorld world, int appId) { _world = world; _appId = appId; }
    public FakeDataset Dataset(string name)
    {
        _world.Call(_appId, "DataSets.Find", name);
        if (!_datasets.TryGetValue(name, out var ds)) _datasets[name] = ds = new FakeDataset(_world, _appId, new());
        return ds;
    }
    public FakeDataSets DataSets => new(this);
    public FakeParams Params => new();
    public object FindKeyByRef(string key, string value) => 1;
    public void New() => _world.Call(_appId, "New");
    public void Open() { }
    public void Edit() { }
    public void Save()
    {
        Interlocked.Increment(ref _world.SaveCount);
        _world.Log.Enqueue($"save@app{_appId}");
        _world.Call(_appId, "Save");
    }
}

public class FakeBizObjects
{
    private readonly FakeWorld _world;
    private readonly int _appId;
    public FakeBizObjects(FakeWorld world, int appId) { _world = world; _appId = appId; }
    public FakeBizObject Find(string name) => new(_world, _appId);
}

public class FakeApp
{
    private readonly FakeWorld _world;
    public FakeApp(FakeWorld world, int id) { _world = world; Id = id; }
    public int Id { get; }
    public int LogoutCalls;
    public bool IsLogin { get; private set; }
    public void Login(string user, string password) { IsLogin = true; }
    public void Logout() { LogoutCalls++; IsLogin = false; }
    /// <summary>SQL Account remembered the company password: the new object is already logged in.</summary>
    public void Remember() => IsLogin = true;
    public FakeDbManager DBManager => new(_world, Id);
    public FakeBizObjects BizObjects => new(_world, Id);
    public string Version => "1.0";
}

/// <summary>The identity hash file; shared between factories to simulate an API restart.</summary>
public class FakeIdentityStore
{
    /// <summary>File content; null means no file.</summary>
    public string? Content;
    public Exception? LoadFault;
    public Exception? SaveFault;
    public int Calls;
    /// <summary>Owned-process record file content; null means no file.</summary>
    public string? Owned;
    public Exception? OwnedLoadFault;
}

public class FakeProcess
{
    public int Pid;
    public DateTime? Start;   // null: unreadable (another Windows user, elevated)
    public int Session = FakeHost.ApiSession;
    public bool Window;
    public volatile bool Alive = true;
    public SqlAccountProcessInfo Info => new(Pid, Start, Session, Window);
}

/// <summary>What CreateApp does with SQLACC processes.</summary>
public enum SpawnMode { NewOwn, Attach, OtherSession, Window, Several, None }

public class FakeHost : ISqlAccountComHost
{
    public FakeIdentityStore Store { get; set; } = new();
    public string? LoadIdentityHash()
    {
        Interlocked.Increment(ref Store.Calls);
        if (Store.LoadFault != null) throw Store.LoadFault;
        return Store.Content;
    }
    public void SaveIdentityHash(string hash)
    {
        Interlocked.Increment(ref Store.Calls);
        if (Store.SaveFault != null) throw Store.SaveFault;
        Store.Content = hash;
    }
    public void ClearIdentityHash()
    {
        Interlocked.Increment(ref Store.Calls);
        Store.Content = null;
    }
    private readonly FakeWorld _world;
    public FakeHost(FakeWorld world) { _world = world; }
    public int Creates;
    public int Probes;
    public int IsLoginCalls;
    public int Closes;
    public int IdentityReads;
    public int Verifies;
    public ConcurrentBag<int> Released { get; } = new();
    public List<FakeApp> Apps { get; } = new();
    /// <summary>Hung COM calls block here until the test sets it.</summary>
    public ManualResetEventSlim Gate { get; } = new();
    public bool HangCreate { get; set; }
    public bool HangLogin { get; set; }
    public bool HangRelease { get; set; }
    public SqlAccountProbeResult ProbeResult { get; set; } = SqlAccountProbeResult.Ok;
    public Func<Exception?> LoginFault { get; set; } = () => null;
    /// <summary>appId → identity; throwing means unreadable.</summary>
    public Func<int, string> Identity { get; set; } = _ => "company-a";
    public List<string> Credentials { get; set; } = new() { "user", "secret" };

    public dynamic CreateApp()
    {
        var id = Interlocked.Increment(ref Creates);
        _world.Log.Enqueue($"create{id}");
        var app = new FakeApp(_world, id);
        if (Remembered) app.Remember();
        lock (Apps) Apps.Add(app);
        SpawnFor(id);
        if (HangCreate) Gate.Wait();
        return app;
    }
    /// <summary>IsLogin answers the app's real state; Login checks the user unless already logged in (as SQL Account does).</summary>
    public bool RealLoginState { get; set; }
    /// <summary>New apps start logged in (a remembered company password).</summary>
    public bool Remembered { get; set; }
    public Func<string, string, bool> Accepts { get; set; } = (user, password) => user == "user" && password == "secret";
    public int Logouts;
    /// <summary>Apps whose COM server is gone: IsLogin throws for them only.</summary>
    public Func<int, bool> DeadApps { get; set; } = _ => false;
    public Exception? LogoutFault { get; set; }
    public void Logout(dynamic app)
    {
        Interlocked.Increment(ref Logouts);
        if (LogoutFault != null) throw LogoutFault;
        app.Logout();
    }
    public bool IsLogin(dynamic app)
    {
        Interlocked.Increment(ref IsLoginCalls);
        if (DeadApps((int)app.Id)) throw new InvalidOperationException("RPC server is unavailable");
        if (RealLoginState && ProbeResult == SqlAccountProbeResult.Ok) return ((FakeApp)app).IsLogin;
        return ProbeResult switch
        {
            SqlAccountProbeResult.Ok => true,
            SqlAccountProbeResult.LoggedOut => false,
            SqlAccountProbeResult.NotResponding => Gate.Wait(Timeout.Infinite),
            _ => throw new InvalidOperationException("RPC server is unavailable"),
        };
    }
    /// <summary>The check read fails with this (null = it works); HangVerify blocks it on Gate.</summary>
    public Func<Exception?> VerifyFault { get; set; } = () => null;
    public bool HangVerify { get; set; }
    public void VerifyConnection(dynamic app)
    {
        Interlocked.Increment(ref Verifies);
        if (HangVerify) Gate.Wait();
        var fault = VerifyFault();
        if (fault != null) throw fault;
    }
    public SqlAccountProbeResult Probe(dynamic app) { Interlocked.Increment(ref Probes); return ProbeResult; }
    public void Login(dynamic app, string username, string password)
    {
        Interlocked.Increment(ref Logins);
        if (HangLogin) Gate.Wait();
        var fault = LoginFault();
        if (fault != null) throw fault;
        if (RealLoginState && !((FakeApp)app).IsLogin && !Accepts(username, password))
            throw new Exception("Invalid user name or password");
        app.Login(username, password);
    }
    public string ReadDatabaseIdentity(dynamic app) { Interlocked.Increment(ref IdentityReads); return Identity((int)app.Id); }
    public void Release(object? app)
    {
        if (HangRelease) Gate.Wait();
        if (app is not FakeApp fake) return;
        var process = ProcessOf(fake.Id);
        if (ReleaseHangsUntilKilled && process != null)
            SpinWait.SpinUntil(() => !process.Alive);
        // The last app in a process the API started makes it exit; never one with a window (a person's).
        else if (process != null && !process.Window && Spawn != SpawnMode.Attach && !KeepProcessOnRelease) process.Alive = false;
        Released.Add(fake.Id);
    }
    public List<string> LoadCredentials() => Credentials;

    public const int ApiSession = 1;
    public List<FakeProcess> Processes { get; } = new();
    public SpawnMode Spawn { get; set; } = SpawnMode.NewOwn;
    /// <summary>Release blocks until the app's process is ended (the hang seen on Windows).</summary>
    public bool ReleaseHangsUntilKilled { get; set; }
    public bool ProcessesUnreadable { get; set; }
    /// <summary>Runs once, inside the next process listing (lets a test pause a caller there).</summary>
    public Action? OnSnapshot;
    /// <summary>The process stays running after its app is released (a leftover).</summary>
    public bool KeepProcessOnRelease { get; set; }
    public ConcurrentQueue<int> Ended { get; } = new();
    public int ProcessCalls;
    public int Logins;
    private readonly ConcurrentDictionary<int, FakeProcess> _appProcess = new();
    private int _nextPid = 1000;
    private static DateTime _start = new(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public FakeProcess AddProcess(bool window = false, int session = ApiSession)
    {
        var p = new FakeProcess { Pid = Interlocked.Increment(ref _nextPid), Start = _start = _start.AddSeconds(1), Session = session, Window = window };
        lock (Processes) Processes.Add(p);
        return p;
    }
    public FakeProcess? ProcessOf(int appId) => _appProcess.TryGetValue(appId, out var p) ? p : null;

    private void SpawnFor(int appId)
    {
        FakeProcess? p = null;
        switch (Spawn)
        {
            case SpawnMode.NewOwn: p = AddProcess(session: Session); break;
            case SpawnMode.Window: p = AddProcess(window: true, session: Session); break;
            case SpawnMode.OtherSession: p = AddProcess(session: 7); break;
            case SpawnMode.Several: p = AddProcess(); AddProcess(); break;
            case SpawnMode.Attach: lock (Processes) p = Processes.LastOrDefault(x => x.Alive); break;
        }
        if (p != null) _appProcess[appId] = p;
    }

    public IReadOnlyList<SqlAccountProcessInfo> GetSqlAccountProcesses()
    {
        Interlocked.Increment(ref ProcessCalls);
        Interlocked.Exchange(ref OnSnapshot, null)?.Invoke();    // runs once
        if (ProcessesUnreadable) throw new InvalidOperationException("access denied");
        lock (Processes) return Processes.Where(p => p.Alive).Select(p => p.Info).ToList();
    }
    /// <summary>The API's Windows session; 0 = running as a service.</summary>
    public int Session { get; set; } = ApiSession;
    public int CurrentSessionId { get { Interlocked.Increment(ref ProcessCalls); return Session; } }
    public void EndProcess(int pid, DateTime startTimeUtc)
    {
        Interlocked.Increment(ref ProcessCalls);
        lock (Processes) foreach (var p in Processes.Where(p => p.Pid == pid && p.Start == startTimeUtc)) p.Alive = false;
        Ended.Enqueue(pid);
    }
    public (int Pid, DateTime StartTimeUtc) ApiProcess { get; set; } = (500, new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));
    /// <summary>Which earlier API processes still run; default none.</summary>
    public Func<int, DateTime, bool?> ApiRunning { get; set; } = (_, _) => false;
    public bool? IsProcessRunning(int pid, DateTime startTimeUtc) { Interlocked.Increment(ref ProcessCalls); return ApiRunning(pid, startTimeUtc); }
    public string? LoadOwnedProcess()
    {
        Interlocked.Increment(ref ProcessCalls);
        if (Store.OwnedLoadFault != null) throw Store.OwnedLoadFault;
        return Store.Owned;
    }
    public void SaveOwnedProcess(string value) { Interlocked.Increment(ref ProcessCalls); Store.Owned = value; }
    public void ClearOwnedProcess() { Interlocked.Increment(ref ProcessCalls); Store.Owned = null; }
    public void CloseSqlAccount() => Interlocked.Increment(ref Closes);
}

public class FakeClock : IRecoveryClock
{
    private readonly object _sync = new();
    private DateTime _now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    public List<TimeSpan> Sleeps { get; } = new();
    private int _reads;
    public DateTime UtcNow { get { lock (_sync) { _reads++; return _now; } } }
    public void Advance(TimeSpan by) { lock (_sync) _now += by; }

    /// <summary>
    /// Moves the clock once, by more than a wait's limit, after the task has reached its timed wait: reached() is
    /// true and the clock has been read several more times (the wait has set its deadline and polls). Advancing in a
    /// loop instead can run past the end of the wait and expire the backoff that follows it.
    /// </summary>
    public void AdvanceOncePastWait(Task task, TimeSpan by, Func<bool> reached)
    {
        Assert.True(SpinWait.SpinUntil(reached, 5000), "the task did not reach its wait");
        int start;
        lock (_sync) start = _reads;
        Assert.True(SpinWait.SpinUntil(() => { lock (_sync) return _reads >= start + 10; }, 5000), "the wait does not poll the clock");
        Advance(by);
        Assert.True(SpinWait.SpinUntil(() => task.IsCompleted, 5000), "the task did not end after the clock moved");
    }
    /// <summary>Runs on every Sleep (outside the lock); lets a test pace or change things between sweep rounds.</summary>
    public Action<TimeSpan>? OnSleep { get; set; }
    public int SleepCount(TimeSpan duration) { lock (_sync) return Sleeps.Count(s => s == duration); }
    public void Sleep(TimeSpan duration) { lock (_sync) Sleeps.Add(duration); OnSleep?.Invoke(duration); }
}
