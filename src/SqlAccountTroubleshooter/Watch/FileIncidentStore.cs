using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using SqlAccountTroubleshooter.Core;
using SqlAccountTroubleshooter.Report;

namespace SqlAccountTroubleshooter.Watch;

/// <param name="FirebirdEndpoint">Last observed SQLACC→Firebird "host:port". Kept only in this admin-only folder, never in reports or exports.</param>
public sealed record WatchState(string? LogFile, long Position, bool TcpSeen, string? FirebirdEndpoint = null, ApiMemory? Api = null);

public sealed class UntrustedFolderException(string reason) : Exception(reason)
{
    public string UserMessage =>
        $"Thư mục dữ liệu không an toàn, đã dừng: {Message}. Xóa hoặc đổi tên thư mục đó (bằng tài khoản Administrator) rồi chạy lại.\n" +
        $"Data folder is not safe, stopped: {Message}. Delete or rename that folder (as Administrator) and run again.";
}

/// <summary>
/// Incidents as JSON files under &lt;data&gt;/incidents, written atomically on every change.
/// Retention: 30 days and 200 MB. On Windows the data folder is limited to SYSTEM and Administrators.
/// </summary>
public sealed class FileIncidentStore : IIncidentStore
{
    public const long MaxBytes = 200L * 1024 * 1024;
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(30);
    private readonly string _dir;
    private readonly string _statePath;

    public FileIncidentStore(string dataDir)
    {
        DataDir = dataDir;
        _dir = Path.Combine(dataDir, "incidents");
        _statePath = Path.Combine(dataDir, "state.json");
    }

    public string DataDir { get; }

    /// <summary>
    /// Elevated/LocalSystem on Windows: an existing folder must be trusted (no link, owner SYSTEM/Administrators);
    /// a new one is created atomically with owner Administrators and an ACL of SYSTEM + Administrators only.
    /// A normal user's run uses its own folder (see Settings.DefaultDataDir): plain create, no ACL change, so it
    /// cannot lock itself out. Throws <see cref="UntrustedFolderException"/>.
    /// </summary>
    public void EnsureCreated()
    {
        if (!OperatingSystem.IsWindows() || !Cli.FolderTrust.IsElevated())
        {
            if (Directory.Exists(DataDir) && File.GetAttributes(DataDir).HasFlag(FileAttributes.ReparsePoint))
                throw new UntrustedFolderException($"{DataDir} is a link (reparse point)");
            Directory.CreateDirectory(DataDir);
            Directory.CreateDirectory(_dir);
            return;
        }
        if (Directory.Exists(DataDir))
        {
            if (Cli.FolderTrust.Problem(DataDir) is { } existing) throw new UntrustedFolderException(existing);
            RestrictAcl(DataDir); // trusted already: re-assert the ACL
        }
        else
        {
            Cli.FolderTrust.CreateSecured(DataDir, Cli.FolderTrust.AdminOnly());
            if (Cli.FolderTrust.Problem(DataDir) is { } created) throw new UntrustedFolderException(created);
        }
        Directory.CreateDirectory(_dir);
    }

    [SupportedOSPlatform("windows")]
    public static void RestrictAcl(string dir) => new DirectoryInfo(dir).SetAccessControl(Cli.FolderTrust.AdminOnly());

    /// <summary>Loads state.json only from a trusted folder (it holds the remembered database endpoint).</summary>
    public bool IsTrusted => Cli.FolderTrust.Problem(DataDir) is null;

    public void Save(Incident incident)
    {
        Directory.CreateDirectory(_dir);
        WriteAtomic(Path.Combine(_dir, incident.Id + ".json"), JsonSerializer.Serialize(incident, ReportBuilder.Json));
    }

    public List<Incident> LoadUnfinished(DateTimeOffset now) =>
        LoadAll().Where(i => i.IsOpen || i.RecordUntil > now).ToList();

    public List<Incident> LoadAll()
    {
        var list = new List<Incident>();
        if (!Directory.Exists(_dir)) return list;
        foreach (var f in Directory.EnumerateFiles(_dir, "*.json"))
        {
            try
            {
                var i = JsonSerializer.Deserialize<Incident>(File.ReadAllText(f), ReportBuilder.Json);
                if (i is not null) list.Add(i);
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { /* skip damaged file */ }
        }
        return list;
    }

    public WatchState? LoadState()
    {
        if (!IsTrusted) return null;
        try { return File.Exists(_statePath) ? JsonSerializer.Deserialize<WatchState>(File.ReadAllText(_statePath)) : null; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    public void SaveState(WatchState state)
    {
        Directory.CreateDirectory(DataDir);
        WriteAtomic(_statePath, JsonSerializer.Serialize(state));
    }

    /// <summary>Deletes incident files older than 30 days, then the oldest until the folder is under 200 MB. Never deletes <paramref name="keepId"/>.</summary>
    public void ApplyRetention(DateTime nowUtc, string? keepId, long maxBytes = MaxBytes)
    {
        if (!Directory.Exists(_dir)) return;
        var files = new DirectoryInfo(_dir).GetFiles("*.json").OrderBy(f => f.LastWriteTimeUtc).ToList();
        foreach (var f in files.Where(f => nowUtc - f.LastWriteTimeUtc > MaxAge && Path.GetFileNameWithoutExtension(f.Name) != keepId).ToList())
        {
            f.Delete();
            files.Remove(f);
        }
        var total = files.Sum(f => f.Length);
        foreach (var f in files.ToList())
        {
            if (total <= maxBytes) break;
            if (Path.GetFileNameWithoutExtension(f.Name) == keepId) continue;
            total -= f.Length;
            f.Delete();
        }
    }

    private static void WriteAtomic(string path, string content)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, content);
        File.Move(tmp, path, overwrite: true);
    }
}
