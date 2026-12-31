using System.Runtime.InteropServices;
using SqlAccountRestAPI.Helpers;

namespace SqlAccountRestAPI.Core;

public enum SqlAccountProbeResult { Ok, LoggedOut, Failed, NotResponding }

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

    public void SaveIdentityHash(string hash)
    {
        Directory.CreateDirectory(SqlAccountLoginHelper.CredentialsFolder);
        var temp = IdentityHashPath + ".tmp";
        File.WriteAllText(temp, hash);
        File.Move(temp, IdentityHashPath, overwrite: true);
    }

    public void ClearIdentityHash()
    {
        if (File.Exists(IdentityHashPath)) File.Delete(IdentityHashPath);
    }

    public void CloseSqlAccount() => SystemHelper.EndProcess("SQLACC");

    /// <summary>Releases a COM object; ignores null and plain .NET objects.</summary>
    public static void ReleaseComObject(object? comObject)
    {
        if (comObject != null && OperatingSystem.IsWindows() && Marshal.IsComObject(comObject))
            Marshal.ReleaseComObject(comObject);
    }
}
