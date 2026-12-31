using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.ServiceProcess;
using SqlAccountTroubleshooter.Collectors;
using SqlAccountTroubleshooter.Core;
using SqlAccountTroubleshooter.Watch;

namespace SqlAccountTroubleshooter.Cli;

[SupportedOSPlatform("windows")]
public static class ServiceInstaller
{
    public const string ServiceName = "SqlAccountTroubleshooter";

    public static bool IsAdministrator()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>Program Files location: only administrators can write it, so a LocalSystem service running from it cannot be swapped by a normal user.</summary>
    public static string InstallDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "SqlAccountTroubleshooter");
    public static string InstalledExe => Path.Combine(InstallDir, "SqlAccountTroubleshooter.exe");

    public static int Install(Settings settings, TextWriter output)
    {
        var self = Environment.ProcessPath ?? throw new InvalidOperationException("process path unknown");
        var (dataDirArg, dataDirError) = settings.IsDefaultDataDir ? (null, null) : Settings.ServiceDataDirArgument(settings.EffectiveDataDir);
        if (dataDirError is not null) { output.WriteLine(dataDirError); return ExitCodes.Usage; }
        // Refuse, without changing anything, when a folder we would write as admin was prepared by someone else.
        foreach (var path in new[] { InstallDir, InstalledExe })
            if (FolderTrust.Problem(path) is { } problem) throw new UntrustedFolderException(problem);
        new FileIncidentStore(settings.EffectiveDataDir).EnsureCreated();
        // New folders are created with their security descriptor (owner Administrators) in one step.
        if (!Directory.Exists(InstallDir)) FolderTrust.CreateSecured(InstallDir, FolderTrust.AdminWriteUsersRead());
        if (FolderTrust.Problem(InstallDir) is { } created) throw new UntrustedFolderException(created);
        SaveServiceOptions(settings, output);
        if (!string.Equals(Path.GetFullPath(self), Path.GetFullPath(InstalledExe), StringComparison.OrdinalIgnoreCase))
        {
            if (ServiceExists())
            {
                Sc(output, "stop", ServiceName); // our own service only, so the exe can be replaced
                if (!WaitStopped(TimeSpan.FromSeconds(60)))
                {
                    output.WriteLine("Service cũ chưa dừng; thử lại sau. / The old service did not stop; try again later.");
                    return ExitCodes.Failed;
                }
            }
            File.Copy(self, InstalledExe, overwrite: true);
            FolderTrust.SetOwnerAdministrators(InstalledExe); // otherwise owned by the installing user on client editions
        }

        var binPath = $"\"{InstalledExe}\" watch --service";
        if (dataDirArg is not null) binPath += $" --data-dir \"{dataDirArg}\"";
        int rc;
        if (ServiceExists()) rc = Sc(output, "config", ServiceName, "binPath=", binPath, "start=", "delayed-auto", "obj=", "LocalSystem");
        else rc = Sc(output, "create", ServiceName, "binPath=", binPath, "start=", "delayed-auto", "obj=", "LocalSystem", "DisplayName=", "SQL Account API troubleshooter");
        if (rc != 0) return ExitCodes.Failed;
        Sc(output, "description", ServiceName, "Read-only watcher that records SQL Account API incidents. Never restarts anything.");
        Sc(output, "failure", ServiceName, "reset=", "86400", "actions=", "restart/60000/restart/60000//");
        rc = Sc(output, "start", ServiceName);
        output.WriteLine(rc == 0
            ? $"Đã cài và chạy service {ServiceName}. / Service {ServiceName} installed and started.\nProgram: {InstalledExe}\nData: {settings.EffectiveDataDir}"
            : "Service đã cài nhưng chưa chạy được. / Service installed but did not start.");
        return rc == 0 ? ExitCodes.Ok : ExitCodes.Failed;
    }

    /// <summary>
    /// The service runs `watch --service` without the install options, so the ones given (--port, --log-dir,
    /// --firebird-host, --firebird-port, --sqlacc-process) are merged into settings.json in the secured data folder.
    /// </summary>
    public static void SaveServiceOptions(Settings settings, TextWriter output)
    {
        if (settings.ServiceOptionsGiven.Count == 0) return;
        var file = Path.Combine(settings.EffectiveDataDir, "settings.json");
        Settings.MergeIntoFile(file, settings.ServiceOptionsGiven);
        output.WriteLine($"Đã lưu cho service / Saved for the service in {file}: " +
                         string.Join(", ", settings.ServiceOptionsGiven.Select(kv => $"{kv.Key}={kv.Value}")));
    }

    public static int Uninstall(Settings settings, TextWriter output)
    {
        if (ServiceExists())
        {
            Sc(output, "stop", ServiceName);
            WaitStopped(TimeSpan.FromSeconds(30));
            if (Sc(output, "delete", ServiceName) != 0) return ExitCodes.Failed;
        }
        var self = Path.GetFullPath(Environment.ProcessPath ?? "");
        if (File.Exists(InstalledExe) && !string.Equals(self, Path.GetFullPath(InstalledExe), StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(InstalledExe);
            try { Directory.Delete(InstallDir); } catch (IOException) { }
        }
        else if (File.Exists(InstalledExe))
            output.WriteLine($"Xóa thủ công / Delete manually: {InstalledExe} (it is the running program)");
        if (settings.PurgeData && Directory.Exists(settings.EffectiveDataDir))
        {
            // Only the default folder, only if trusted, and never following links.
            if (!settings.IsDefaultDataDir)
                output.WriteLine("--purge-data chỉ xóa thư mục mặc định. / --purge-data only deletes the default data folder.");
            else if (FolderTrust.Problem(settings.EffectiveDataDir) is { } problem)
                output.WriteLine($"Không xóa / Not deleted: {problem}");
            else
            {
                FolderTrust.DeleteTreeNoFollow(settings.EffectiveDataDir);
                output.WriteLine("Đã xóa dữ liệu sự cố. / Incident data deleted.");
            }
        }
        else output.WriteLine($"Dữ liệu sự cố được giữ tại / Incident data kept at: {settings.EffectiveDataDir} (use --purge-data to delete)");
        output.WriteLine($"Đã gỡ service. / Service removed.");
        return ExitCodes.Ok;
    }

    private static bool ServiceExists() => ServiceController.GetServices().Any(s => s.ServiceName.Equals(ServiceName, StringComparison.OrdinalIgnoreCase));

    private static bool WaitStopped(TimeSpan timeout)
    {
        try { using var sc = new ServiceController(ServiceName); sc.WaitForStatus(ServiceControllerStatus.Stopped, timeout); return true; }
        catch (Exception) { return false; }
    }

    private static int Sc(TextWriter output, params string[] args)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "sc.exe"))
        { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var text = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit(30000);
        if (p.ExitCode != 0 && !(args[0] == "stop")) output.WriteLine($"sc {args[0]}: exit {p.ExitCode} {text.Trim()}");
        return p.ExitCode;
    }
}

/// <summary>Windows service host for `watch --service`.</summary>
[SupportedOSPlatform("windows")]
public sealed class WatchService : ServiceBase
{
    private readonly Settings _settings;
    private CancellationTokenSource? _cts;
    private Task? _run;

    public WatchService(Settings settings) { settings.ProbeQuery = false; _settings = settings; ServiceName = ServiceInstaller.ServiceName; CanStop = true; CanShutdown = true; }

    protected override void OnStart(string[] args)
    {
        _cts = new CancellationTokenSource();
        var store = new FileIncidentStore(_settings.EffectiveDataDir);
        store.EnsureCreated(); // throws on an untrusted folder, so the service fails to start instead of writing there
        var watcher = new Watcher(new WindowsCollector(_settings), store, new WatchOptions(), _ => { });
        _run = Watcher.ExitOnFault(Task.Run(() => watcher.RunAsync(_cts.Token)), Environment.Exit);
    }

    protected override void OnStop() => StopWatch();
    protected override void OnShutdown() => StopWatch();

    private void StopWatch()
    {
        _cts?.Cancel();
        try { _run?.Wait(TimeSpan.FromSeconds(20)); } catch (AggregateException) { }
    }
}
