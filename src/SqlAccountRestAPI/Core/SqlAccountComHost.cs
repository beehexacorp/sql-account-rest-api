using System.Diagnostics;
using System.Runtime.InteropServices;
using SqlAccountRestAPI.Helpers;

namespace SqlAccountRestAPI.Core;

public enum SqlAccountProbeResult { Ok, LoggedOut, Failed, NotResponding }

/// <summary>
/// An SQLACC process: PID with start time (a PID alone may be reused), Windows session, visible main window.
/// StartTimeUtc is null when it cannot be read (another Windows user, elevated): such a process is never ours.
/// </summary>
public record SqlAccountProcessInfo(int Pid, DateTime? StartTimeUtc, int SessionId, bool HasWindow);

/// <summary>Everything the session manager does to the SQL Account COM server. Faked in tests.</summary>
public interface ISqlAccountComHost
{
    dynamic CreateApp();
    /// <summary>Old probe with its own 5 s limit; used only when Recovery:Enabled is false.</summary>
    SqlAccountProbeResult Probe(dynamic app);
    /// <summary>Raw IsLogin; may hang. The session manager adds the time limit.</summary>
    bool IsLogin(dynamic app);
    /// <summary>A small read without identity, used on first start when the identity cannot be read.</summary>
    void VerifyConnection(dynamic app);
    void Login(dynamic app, string username, string password);
    void Logout(dynamic app);
    /// <summary>
    /// The identity of the open database (a file path): proves the database answers and which company is open.
    /// Kept in memory only; never log or return it.
    /// </summary>
    string ReadDatabaseIdentity(dynamic app);
    void Release(object? app);
    /// <summary>The stored identity hash, or null when there is no file. Throws when the file cannot be read.</summary>
    string? LoadIdentityHash();
    /// <summary>Stores the identity hash atomically (temp file, then move).</summary>
    void SaveIdentityHash(string hash);
    void ClearIdentityHash();
    /// <summary>The SQLACC processes running now; a field that cannot be read is unknown. Throws when the list cannot be read.</summary>
    IReadOnlyList<SqlAccountProcessInfo> GetSqlAccountProcesses();
    /// <summary>The Windows session of the API process.</summary>
    int CurrentSessionId { get; }
    /// <summary>
    /// Ends one process by PID (never by name) when its start time still matches, then waits briefly for it to exit.
    /// The caller has re-checked it just before.
    /// </summary>
    void EndProcess(int pid, DateTime startTimeUtc);
    /// <summary>PID and start time of this API process.</summary>
    (int Pid, DateTime StartTimeUtc) ApiProcess { get; }
    /// <summary>Whether the process with this PID and start time runs; null when it cannot be determined.</summary>
    bool? IsProcessRunning(int pid, DateTime startTimeUtc);
    /// <summary>
    /// The stored owned-process record ("2|apiPid:apiStartTicks|pid:startTicks;pid:startTicks"), or null when there
    /// is no file. Throws when unreadable.
    /// </summary>
    string? LoadOwnedProcess();
    void SaveOwnedProcess(string value);
    void ClearOwnedProcess();
    /// <summary>Stored credentials, or an empty list.</summary>
    List<string> LoadCredentials();
    /// <summary>Closes every SQLACC process. Used only when Recovery:Enabled is false (old behaviour).</summary>
    void CloseSqlAccount();
}

public interface IRecoveryClock
{
    DateTime UtcNow { get; }
    void Sleep(TimeSpan duration);
}

public class SystemRecoveryClock : IRecoveryClock
{
    public DateTime UtcNow => DateTime.UtcNow;
    public void Sleep(TimeSpan duration) => Thread.Sleep(duration);
}

public class SqlAccountComHost : ISqlAccountComHost
{
    public dynamic CreateApp()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            throw new NotSupportedException("SQLAcc.BizApp is not supported on this platform.");
        var lBizType = Type.GetTypeFromProgID("SQLAcc.BizApp");
        if (lBizType == null)
            throw new Exception("Cannot load SQLAcc.BizApp Assembly.");
        return Activator.CreateInstance(lBizType)
            ?? throw new Exception("Cannot create instance of SQLAcc.BizApp.");
    }

    public SqlAccountProbeResult Probe(dynamic app)
    {
        var task = Task.Run(() => (bool)app.IsLogin);
        try
        {
            if (!task.Wait(TimeSpan.FromSeconds(5)))
                return SqlAccountProbeResult.NotResponding;
            return task.Result ? SqlAccountProbeResult.Ok : SqlAccountProbeResult.LoggedOut;
        }
        catch
        {
            return SqlAccountProbeResult.Failed;
        }
    }

    public void Login(dynamic app, string username, string password) => app.Login(username, password);
    public void Logout(dynamic app) => app.Logout();

    // The only place of this query; whether SQL Account permits MON$ tables is checked in story 1.1.
    public const string DatabaseIdentitySql = "SELECT MON$DATABASE_NAME FROM MON$DATABASE";
    public const string ConnectionCheckSql = "SELECT 1 FROM RDB$DATABASE";

    public bool IsLogin(dynamic app) => (bool)app.IsLogin;

    public void VerifyConnection(dynamic app)
    {
        var dataset = app.DBManager.NewDataSet(ConnectionCheckSql);
        ReleaseComObject(dataset);
    }

    public string ReadDatabaseIdentity(dynamic app)
    {
        var dataset = app.DBManager.NewDataSet(DatabaseIdentitySql);
        try
        {
            dataset.First();
            string? identity = dataset.eof ? null : Convert.ToString(dataset.Fields.Items(0).value);
            if (string.IsNullOrWhiteSpace(identity))
                throw new Exception("The database identity is empty.");
            return identity!;
        }
        finally
        {
            ReleaseComObject(dataset);
        }
    }

    public void Release(object? app) => ReleaseComObject(app);

    public List<string> LoadCredentials() => SqlAccountLoginHelper.ReLogin();

    // Next to credentials.enc. Holds only a SHA-256 hash of the database identity, never the path.
    private static string IdentityHashPath => Path.Combine(SqlAccountLoginHelper.CredentialsFolder, "company-identity.sha256");

    public string? LoadIdentityHash() => File.Exists(IdentityHashPath) ? File.ReadAllText(IdentityHashPath).Trim() : null;

    public void SaveIdentityHash(string hash) => WriteAtomic(IdentityHashPath, hash);

    public void ClearIdentityHash()
    {
        if (File.Exists(IdentityHashPath)) File.Delete(IdentityHashPath);
    }

    // Next to credentials.enc: PID and start time of the SQLACC process this API started.
    private static string OwnedProcessPath => Path.Combine(SqlAccountLoginHelper.CredentialsFolder, "owned-sqlacc-process");

    public string? LoadOwnedProcess() => File.Exists(OwnedProcessPath) ? File.ReadAllText(OwnedProcessPath).Trim() : null;

    public void SaveOwnedProcess(string value) => WriteAtomic(OwnedProcessPath, value);

    public void ClearOwnedProcess()
    {
        if (File.Exists(OwnedProcessPath)) File.Delete(OwnedProcessPath);
    }

    private static void WriteAtomic(string path, string text)
    {
        Directory.CreateDirectory(SqlAccountLoginHelper.CredentialsFolder);
        var temp = path + ".tmp";
        File.WriteAllText(temp, text);
        File.Move(temp, path, overwrite: true);
    }

    public IReadOnlyList<SqlAccountProcessInfo> GetSqlAccountProcesses()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        var result = new List<SqlAccountProcessInfo>();
        foreach (var process in Process.GetProcessesByName("SQLACC"))
        {
            using (process)
            {
                // Access denied (Win32Exception) makes a field unknown; InvalidOperationException means it exited: skip it.
                try
                {
                    DateTime? start = null;
                    try { start = process.StartTime.ToUniversalTime(); } catch (InvalidOperationException) { throw; } catch { }
                    var session = -1;
                    try { session = process.SessionId; } catch (InvalidOperationException) { throw; } catch { }
                    var window = true;
                    try { window = process.MainWindowHandle != IntPtr.Zero; } catch (InvalidOperationException) { throw; } catch { }
                    result.Add(new SqlAccountProcessInfo(process.Id, start, session, window));
                }
                catch (InvalidOperationException) { }
            }
        }
        return result;
    }

    public int CurrentSessionId
    {
        get { using var current = Process.GetCurrentProcess(); return current.SessionId; }
    }

    public void EndProcess(int pid, DateTime startTimeUtc)
    {
        using var process = Process.GetProcessById(pid);
        if (process.StartTime.ToUniversalTime() != startTimeUtc)
            throw new InvalidOperationException("The process is not the recorded one.");
        process.Kill();
        process.WaitForExit(2000);    // so a new COM object does not attach to a dying server
    }

    public (int Pid, DateTime StartTimeUtc) ApiProcess
    {
        get { using var current = Process.GetCurrentProcess(); return (current.Id, current.StartTime.ToUniversalTime()); }
    }

    public bool? IsProcessRunning(int pid, DateTime startTimeUtc)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.StartTime.ToUniversalTime() == startTimeUtc;
        }
        catch (ArgumentException) { return false; }    // no process with this PID
        catch { return null; }
    }

    public void CloseSqlAccount() => SystemHelper.EndProcess("SQLACC");

    /// <summary>Releases a COM object; ignores null and plain .NET objects.</summary>
    public static void ReleaseComObject(object? comObject)
    {
        if (comObject != null && OperatingSystem.IsWindows() && Marshal.IsComObject(comObject))
            Marshal.ReleaseComObject(comObject);
    }
}
