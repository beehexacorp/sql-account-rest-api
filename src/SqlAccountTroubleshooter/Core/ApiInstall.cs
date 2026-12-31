using System.Text.Json;

namespace SqlAccountTroubleshooter.Core;

/// <summary>A hand-run API seen by the watch: its folder and listening port. Kept in state.json only, never reported.</summary>
public sealed record ApiMemory(string Dir, int? Port);

/// <summary>Where and how the API is installed. Deployment is IIS, WindowsService, WindowsStartup or null when unknown.</summary>
/// <param name="PortFromEvidence">True when Port came from a setting, the service arguments, the CLI config or appsettings.</param>
public sealed record ApiInstall(string? Deployment, string? InstallDir, int Port, string? ServiceName, string? AppPoolName, string? AppName, bool PortFromEvidence = false)
{
    /// <summary>The API reads its port from args[0] (Program.cs). Returns the first argument after the executable when it is a port.</summary>
    public static int? PortFromImagePath(string imagePath)
    {
        var p = imagePath.Trim();
        string rest;
        if (p.StartsWith('"')) { var end = p.IndexOf('"', 1); rest = end > 0 ? p[(end + 1)..] : ""; }
        else { var exe = p.IndexOf(".exe", StringComparison.OrdinalIgnoreCase); rest = exe > 0 ? p[(exe + 4)..] : ""; }
        var first = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim('"');
        return int.TryParse(first, out var port) && port is > 0 and < 65536 ? port : null;
    }

    /// <summary>Kestrel:Port from the API's appsettings.json (its shipped default is 5280).</summary>
    public static int? PortFromAppSettings(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (!doc.RootElement.TryGetProperty("Kestrel", out var k) || !k.TryGetProperty("Port", out var p)) return null;
            var text = p.ValueKind == JsonValueKind.String ? p.GetString() : p.GetRawText();
            return int.TryParse(text, out var port) && port is > 0 and < 65536 ? port : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Reads the sql-account CLI configuration.json (PORT, APP_NAME, APP_DIR, DEPLOYMENT_METHOD, APP_POOL_NAME).</summary>
    public static ApiInstall? FromCliConfig(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            string? Str(string name) => r.TryGetProperty(name, out var v) ? v.ValueKind switch
            {
                JsonValueKind.String => v.GetString(),
                JsonValueKind.Number => v.GetRawText(),
                _ => null,
            } : null;
            var hasPort = int.TryParse(Str("PORT"), out var p) && p is > 0 and < 65536;
            var method = Str("DEPLOYMENT_METHOD");
            var appName = Str("APP_NAME");
            return new ApiInstall(method, Str("APP_DIR"), hasPort ? p : Settings.DefaultApiPort, method == "WindowsService" ? appName : null,
                Str("APP_POOL_NAME"), appName, hasPort);
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The port the API process listens on: the LISTEN row owned by its PID (loopback first). Strongest port evidence.</summary>
    public static int? PortFromListen(IEnumerable<TcpConnection> tcp, int apiPid) =>
        tcp.Where(c => c.OwnerPid == apiPid && c.State == "LISTEN")
           .OrderByDescending(c => c.LocalAddress is "127.0.0.1" or "::1")
           .Select(c => (int?)c.LocalPort).FirstOrDefault();

    /// <summary>
    /// Port precedence: explicit setting; under IIS the site binding; the LISTEN row owned by the API's PID (args[0] or
    /// PORT can override the files below, and a hand-run API's command line is never read); service ImagePath args[0];
    /// CLI PORT; appsettings Kestrel:Port. Null = no evidence.
    /// </summary>
    public static int? ChoosePort(int? setting, bool isIis, int? iisBinding, int? listen, int? serviceArg, int? cliPort, int? appSettings) =>
        setting ?? (isIis ? iisBinding : listen ?? serviceArg ?? cliPort ?? appSettings);

    /// <summary>
    /// A running API process's folder beats a configuration that points elsewhere: use the configured install when its
    /// folder matches (keeps its deployment), else any other known install in that folder, else a "Manual" install there.
    /// </summary>
    public static ApiInstall? PreferRunning(string? runningDir, ApiInstall? chosen, IEnumerable<ApiInstall> others)
    {
        if (runningDir is null) return chosen;
        static bool Same(string? a, string b) => a is not null &&
            string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), StringComparison.OrdinalIgnoreCase);
        if (chosen is not null && Same(chosen.InstallDir, runningDir)) return chosen;
        return others.FirstOrDefault(o => Same(o.InstallDir, runningDir))
               ?? new ApiInstall("Manual", runningDir, Settings.DefaultApiPort, null, null, null);
    }

    /// <summary>
    /// When nothing explains the API (no running process, service, site or config), use the install this watch saw
    /// running earlier: its later absence then means "not running", not "unknown". A located install from a CLI
    /// configuration.json that does not exist now (no service, site or process) loses to the memory while no API
    /// process runs; an install that exists always wins.
    /// </summary>
    public static ApiInstall? ResolveRemembered(ApiInstall? located, ApiMemory? remembered, bool apiRunning = false, bool locatedIsStaleConfig = false) =>
        remembered is not null && (located is null || (!apiRunning && locatedIsStaleConfig))
            ? new ApiInstall("Manual", remembered.Dir, remembered.Port ?? Settings.DefaultApiPort, null, null, null, remembered.Port is not null)
            : located;

    /// <summary>
    /// A located config is stale only when the existence check positively returned false. A check that throws
    /// (access denied, invalid service name, bad path) counts as "could not check": not stale, the config wins.
    /// </summary>
    public static bool IsStale(ApiInstall? located, Func<ApiInstall, bool> exists)
    {
        if (located is null) return false;
        try { return !exists(located); } catch (Exception) { return false; }
    }

    /// <summary>
    /// What the watch remembers after a sample. Seen running as "Manual" in its own folder: remember folder and port.
    /// Seen running under a known service/IIS/startup install: clear, so an old hand-run memory cannot resurface after
    /// that install is later removed. Not running, or path unreadable: keep.
    /// </summary>
    public static ApiMemory? NextMemory(ApiMemory? current, bool apiRunning, ApiInstall? install, string? runningDir)
    {
        if (!apiRunning || runningDir is null || install?.InstallDir is null) return current;
        if (!string.Equals(Path.TrimEndingDirectorySeparator(install.InstallDir), Path.TrimEndingDirectorySeparator(runningDir), StringComparison.OrdinalIgnoreCase))
            return current;
        return install.Deployment == "Manual" ? new ApiMemory(install.InstallDir, install.PortFromEvidence ? install.Port : null) : null;
    }

    /// <summary>
    /// Several CLI configuration.json files can exist (one per user who ran the CLI). Prefer one whose installation
    /// exists now (service, IIS site or process); otherwise the most recently written.
    /// </summary>
    public static ApiInstall? Choose(IEnumerable<(ApiInstall Install, DateTime LastWriteUtc)> candidates, Func<ApiInstall, bool> exists)
    {
        var list = candidates.OrderByDescending(c => c.LastWriteUtc).ToList();
        bool SafeExists(ApiInstall i) { try { return exists(i); } catch (Exception) { return false; } } // e.g. an invalid service name
        return list.Select(c => c.Install).FirstOrDefault(SafeExists) ?? list.Select(c => c.Install).FirstOrDefault();
    }

    /// <summary>Log directories to try: explicit override, install dir, and System32 for the Windows service (relative log path).</summary>
    public IEnumerable<string> LogDirs()
    {
        if (!string.IsNullOrEmpty(InstallDir)) yield return InstallDir;
        if (Deployment == "WindowsService" && OperatingSystem.IsWindows())
            yield return Environment.GetFolderPath(Environment.SpecialFolder.System);
    }

    /// <summary>Picks the directory with the most recently written log&lt;yyyyMMddHH&gt;.txt, or null.</summary>
    public static string? PickLogDir(IEnumerable<string> candidates)
    {
        return candidates.Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(d => (Dir: d, Last: SafeLast(d)))
            .Where(x => x.Last is not null)
            .OrderByDescending(x => x.Last)
            .Select(x => x.Dir).FirstOrDefault();

        static DateTime? SafeLast(string dir)
        {
            try
            {
                var files = ApiLogReader.ListLogFiles(dir);
                return files.Count == 0 ? null : files.Max(f => File.GetLastWriteTimeUtc(f.Path));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }
    }
}
