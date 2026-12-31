using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.Versioning;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using SqlAccountTroubleshooter.Core;

namespace SqlAccountTroubleshooter.Collectors;

/// <summary>
/// Read-only Windows collector. It never creates the SQLAcc.BizApp COM object, never reads credentials,
/// never calls /api/app/*, and never stops or restarts any process. Service ImagePaths are used in memory only to
/// recognise Firebird/API services and are never stored, logged or reported; cloudflared's ImagePath (it holds the
/// tunnel token) is never read; process command lines and app pool identities/passwords are never read. Every step has a timeout and fails alone.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class WindowsCollector : ISystemCollector
{
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(10);
    private static readonly string[] FirebirdExes = { "firebird.exe", "fbserver.exe", "fb_inet_server.exe" };
    private readonly Settings _settings;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public WindowsCollector(Settings settings) => _settings = settings;

    private sealed record ServiceEntry(string Name, string ImagePath);

    public async Task<Snapshot> SampleAsync(CancellationToken ct)
    {
        var s = new Snapshot { Time = DateTimeOffset.Now };
        var servicesTask = Guard.Run(Short, ListServices, ct);
        var tcpTask = Guard.Run(Short, Native.GetTcpTable, ct);
        var installTask = Guard.Run(Short, () => LocateApi(), ct);
        var sqlaccTask = Guard.Run(Short, () => SqlaccProcesses(), ct);
        var comTask = Guard.Run(Short, ComRegistered, ct);
        var memTask = Guard.Run(Short, Native.MemoryAvailablePercent, ct);
        var disksTask = Guard.Run(Short, Disks, ct);
        await Task.WhenAll(servicesTask, tcpTask, installTask, sqlaccTask, comTask, memTask, disksTask);

        var services = servicesTask.Result;
        var tcp = tcpTask.Result;
        s.ComRegistered = comTask.Result;
        s.MemoryAvailablePercent = memTask.Result;
        s.Disks = disksTask.Result;
        s.Sqlacc = sqlaccTask.Result;
        s.BootTime = Fact<DateTimeOffset>.Of(DateTimeOffset.Now - TimeSpan.FromMilliseconds(Environment.TickCount64));

        s.Tunnel = services.Known ? await Guard.Run(Short, () => Tunnel(services.Value!), ct) : Fact<ServiceRunState>.Unknown(services.UnknownReason!);
        s.FirebirdServices = services.Known ? await Guard.Run(Short, () => FirebirdServices(services.Value!), ct) : Fact<List<FirebirdServiceInfo>>.Unknown(services.UnknownReason!);

        var install = installTask.Result.Known ? installTask.Result.Value : null;
        await FillApi(s, install, services, ct);

        // SQLACC TCP connections and the Firebird target.
        if (!tcp.Known) s.SqlaccTcp = Fact<List<TcpConnection>>.Unknown(tcp.UnknownReason!);
        else if (!s.Sqlacc.Known) s.SqlaccTcp = Fact<List<TcpConnection>>.Unknown("SQLACC processes unknown");
        else
        {
            var pids = s.Sqlacc.Value!.Select(p => p.Pid).ToHashSet();
            s.SqlaccTcp = Fact<List<TcpConnection>>.Of(tcp.Value!.Where(c => pids.Contains(c.OwnerPid) && c.State != "LISTEN").ToList());
        }
        DetectEmbedded(s);
        ResolveFirebirdTarget(s, tcp);
        RememberedApi = ApiInstall.NextMemory(RememberedApi, s.ApiProcessRunning.Is(r => r), install, RunningApi()?.Dir);
        return s;
    }

    /// <summary>Embedded = an engine1x.dll loaded in SQLACC and no SQLACC TCP connection to a Firebird port; never inferred from a missing server.</summary>
    private void DetectEmbedded(Snapshot s)
    {
        _engineModule = null;
        _sqlaccDirs = s.Sqlacc.Known
            ? s.Sqlacc.Value!.Select(p => { try { return Native.ProcessImagePath(p.Pid); } catch (Exception) { return null; } })
                .Where(x => x is not null).Select(x => Path.GetDirectoryName(x!)!).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : new();
        if (!s.Sqlacc.Known) { s.FirebirdEmbedded = Fact<bool>.Unknown("SQLACC processes unknown"); return; }
        if (s.Sqlacc.Value!.Count == 0) { s.FirebirdEmbedded = Fact<bool>.Unknown("SQLACC is not running"); return; }
        bool? loaded = false;
        foreach (var p in s.Sqlacc.Value!)
        {
            List<string>? mods;
            try { mods = Native.LoadedModules(p.Pid); } catch (Exception) { mods = null; }
            if (mods is null) { loaded ??= null; if (loaded == false) loaded = null; continue; }
            var engine = mods.FirstOrDefault(EmbeddedFirebird.IsEngineModule);
            if (engine is not null) { loaded = true; _engineModule = engine; break; }
        }
        s.FirebirdEmbedded = EmbeddedFirebird.Decide(loaded, s.SqlaccTcp.Known ? s.SqlaccTcp.Value : null,
            _settings.FirebirdPort ?? Settings.DefaultFirebirdPort,
            engineBesideSqlacc: _sqlaccDirs.SelectMany(EmbeddedFirebird.FoldersBeside).Any(EmbeddedFirebird.HasEngineDll));
        if (!s.FirebirdEmbedded.Is(e => e)) _engineModule = null;
    }

    /// <summary>The running SqlAccountRestAPI process: PID and folder (QueryFullProcessImageName, least right). Memory only.</summary>
    private static (int Pid, string? Dir)? RunningApi()
    {
        var procs = Process.GetProcessesByName("SqlAccountRestAPI");
        if (procs.Length == 0) return null;
        string? path = null;
        try { path = Native.ProcessImagePath(procs[0].Id); } catch (Exception) { }
        return (procs[0].Id, path is null ? null : Path.GetDirectoryName(path));
    }

    public async Task<Snapshot> FullAsync(DateTimeOffset eventsSince, CancellationToken ct)
    {
        var s = await SampleAsync(ct);
        var window = DateTimeOffset.Now - eventsSince;
        var fbNames = s.FirebirdServices.Known ? s.FirebirdServices.Value!.Select(f => f.ServiceName).ToList() : new List<string>();
        var install = LocateApiSafe();
        var notes = new List<string>();
        var eventsTask = Guard.Run(TimeSpan.FromSeconds(40), () => Events(window, fbNames, install, notes), ct);
        var target = _firebirdHost;
        var handshakeTask = s.IsEmbedded
            ? Task.FromResult(Fact<bool>.Unknown("not applicable: the database runs inside SQL Account (embedded Firebird)"))
            : target is null
            ? Task.FromResult(Fact<bool>.Unknown("database host unknown: no SQLACC connection observed and no local Firebird service; set FirebirdHost in settings"))
            : FirebirdHandshake.TryAsync(target, s.FirebirdPort, TimeSpan.FromSeconds(5), ct);
        var probeTask = _settings.ProbeQuery ? ProbeQuery(s, ct) : Task.FromResult(s.ProbeQuerySucceeded);
        s.FirebirdAnswers = await handshakeTask;
        // firebird.log is read after our handshake so lines it caused can be recognised and skipped.
        var fbLogTask = Guard.Run(Short, () => FirebirdLog(s, eventsSince), ct);
        await Task.WhenAll(eventsTask, fbLogTask, probeTask);
        s.Events = eventsTask.Result;
        s.FirebirdLog = fbLogTask.Result;
        s.ProbeQuerySucceeded = probeTask.Result;
        lock (notes) s.CollectorNotes.AddRange(notes);
        return s;
    }

    /// <summary>Last SQLACC→Firebird endpoint saved by the watch; used when no connection is visible now. Never reported.</summary>
    public string? RememberedEndpoint { get; set; }
    /// <summary>"host:port" of an ESTABLISHED SQLACC→Firebird connection seen in the last sample, for the watch to remember.</summary>
    public string? LastObservedEndpoint { get; private set; }

    public ApiMemory? RememberedApi { get; set; }
    /// <summary>Path of the Firebird engine module loaded in SQLACC (embedded case), for firebird.log. Memory only.</summary>
    private string? _engineModule;
    /// <summary>SQLACC image folders (limited query, no admin needed). Memory only.</summary>
    private List<string> _sqlaccDirs = new();
    /// <summary>True when an API process runs but its image path could not be read with this account.</summary>
    private bool _apiPathUnreadable;

    public IReadOnlyList<string> CandidateLogDirs()
    {
        var dirs = new List<string>();
        if (!string.IsNullOrEmpty(_settings.LogDir)) dirs.Add(_settings.LogDir);
        try
        {
            var install = LocateApi();
            if (install is not null) dirs.AddRange(install.LogDirs());
        }
        catch (Exception) { /* any discovery failure: fall back to the other folders */ }
        dirs.Add(Environment.GetFolderPath(Environment.SpecialFolder.System));
        return dirs.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    // ---------- services ----------

    private static List<ServiceEntry> ListServices()
    {
        using var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services") ?? throw new IOException("services key");
        var list = new List<ServiceEntry>();
        foreach (var name in root.GetSubKeyNames())
        {
            // `cloudflared service install <token>` puts the tunnel token in ImagePath: never read it.
            if (name.Contains("cloudflared", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                using var k = root.OpenSubKey(name);
                if (k?.GetValue("ImagePath", null, RegistryValueOptions.None) is string ip) list.Add(new ServiceEntry(name, ip));
            }
            catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        }
        return list;
    }

    /// <summary>Executable file name from a service ImagePath, quoted or not.</summary>
    internal static string ExeName(string imagePath) => Path.GetFileName(ExePath(imagePath));

    internal static string ExePath(string imagePath)
    {
        var p = Environment.ExpandEnvironmentVariables(imagePath.Trim());
        if (p.StartsWith('"')) { var end = p.IndexOf('"', 1); return end > 0 ? p[1..end] : p.Trim('"'); }
        var exe = p.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exe > 0 ? p[..(exe + 4)] : p.Split(' ')[0];
    }

    private static ServiceRunState StateOf(string name) => Native.QueryService(name).State;

    /// <summary>By service name only ("Cloudflared" from `cloudflared service install`); its ImagePath holds a token and is not read.</summary>
    private static ServiceRunState Tunnel(List<ServiceEntry> _)
    {
        var svc = ServiceController.GetServices().FirstOrDefault(x => x.ServiceName.Contains("cloudflared", StringComparison.OrdinalIgnoreCase));
        if (svc is not null) { using (svc) return svc.Status == ServiceControllerStatus.Running ? ServiceRunState.Running : ServiceRunState.Stopped; }
        return Process.GetProcessesByName("cloudflared").Length > 0 ? ServiceRunState.Running : ServiceRunState.NotInstalled;
    }

    private static List<FirebirdServiceInfo> FirebirdServices(List<ServiceEntry> services)
    {
        var result = new List<FirebirdServiceInfo>();
        foreach (var svc in services.Where(x => FirebirdExes.Contains(ExeName(x.ImagePath), StringComparer.OrdinalIgnoreCase)))
        {
            // Least-rights query: a normal user must see a running Firebird as running (PID may stay unknown).
            var (state, pid) = Native.QueryService(svc.Name);
            if (state == ServiceRunState.NotInstalled) continue; // removed since the registry was read
            result.Add(new FirebirdServiceInfo(svc.Name, state, pid, pid is { } p ? StartTimeOf(p) : null, InstallDir(ExePath(svc.ImagePath))));
        }
        if (result.Count == 0)
        {
            // Firebird started as an application, not a service.
            foreach (var name in new[] { "firebird", "fbserver", "fb_inet_server" })
                foreach (var p in Process.GetProcessesByName(name))
                    result.Add(new FirebirdServiceInfo("(application)", ServiceRunState.Running, p.Id, StartTimeOf(p.Id), SafeDir(p)));
        }
        return result;

        static string? InstallDir(string exe)
        {
            var dir = Path.GetDirectoryName(exe);
            return dir is not null && Path.GetFileName(dir).Equals("bin", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(dir) : dir;
        }
        static string? SafeDir(Process p)
        {
            try { return Native.ProcessImagePath(p.Id) is { } exe ? Path.GetDirectoryName(exe) : null; } catch (Exception) { return null; }
        }
    }

    private static DateTimeOffset? StartTimeOf(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return new DateTimeOffset(p.StartTime); }
        catch (Exception) { return null; }
    }

    // ---------- API ----------

    /// <summary>Profile folders of every account, including LocalSystem's (under System32\config), from the ProfileList key.</summary>
    private static IEnumerable<string> ProfileDirs()
    {
        var dirs = new List<string>();
        using (var list = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList"))
            if (list is not null)
                foreach (var sid in list.GetSubKeyNames())
                {
                    using var k = list.OpenSubKey(sid);
                    if (k?.GetValue("ProfileImagePath") is string p) dirs.Add(Environment.ExpandEnvironmentVariables(p));
                }
        var usersRoot = Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) ?? @"C:\Users";
        dirs.AddRange(SafeDirs(usersRoot));
        return dirs.Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static string? ServiceImagePath(string serviceName)
    {
        if (serviceName.Contains("cloudflared", StringComparison.OrdinalIgnoreCase)) return null; // never read: holds the tunnel token
        using var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}");
        return k?.GetValue("ImagePath") as string;
    }

    private ApiInstall? LocateApi()
    {
        ApiInstall? install = null;
        // 1. sql-account CLI configuration.json under any profile's npm global folder; prefer one whose install exists.
        var candidates = new List<(ApiInstall, DateTime)>();
        foreach (var profile in ProfileDirs())
        {
            var modules = Path.Combine(profile, "AppData", "Roaming", "npm", "node_modules");
            foreach (var pkg in SafeDirs(modules).Where(d => Path.GetFileName(d).Contains("sql-account", StringComparison.OrdinalIgnoreCase)))
            {
                var cfg = Path.Combine(pkg, "data", "configuration.json");
                try
                {
                    if (File.Exists(cfg) && ApiInstall.FromCliConfig(File.ReadAllText(cfg)) is { } found)
                        candidates.Add((found, File.GetLastWriteTimeUtc(cfg)));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        var sites = IisSites();
        install = ApiInstall.Choose(candidates, c => InstallExists(c, sites));
        var configIsStale = ApiInstall.IsStale(install, c => InstallExists(c, sites));
        // 2. A service whose ImagePath is the API executable.
        if (install is null)
        {
            using var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
            if (root is not null)
                foreach (var name in root.GetSubKeyNames().Where(n => !n.Contains("cloudflared", StringComparison.OrdinalIgnoreCase)))
                {
                    using var k = root.OpenSubKey(name);
                    if (k?.GetValue("ImagePath") is string ip && ExeName(ip).Equals("SqlAccountRestAPI.exe", StringComparison.OrdinalIgnoreCase))
                    { install = new ApiInstall("WindowsService", Path.GetDirectoryName(ExePath(ip)), Settings.DefaultApiPort, name, null, name); break; }
                }
        }
        // 3. IIS site whose physical path holds the API (only path, pool and binding are read).
        if (install is null)
            foreach (var site in sites)
                if (File.Exists(Path.Combine(site.PhysicalPath, "SqlAccountRestAPI.dll")) || File.Exists(Path.Combine(site.PhysicalPath, "SqlAccountRestAPI.exe")))
                { install = new ApiInstall("IIS", site.PhysicalPath, Settings.DefaultApiPort, null, site.AppPool, null); break; }
        // 4. A running API process: its folder beats a configuration that points elsewhere (no command line is read).
        var running = RunningApi();
        _apiPathUnreadable = running is { Dir: null };
        install = ApiInstall.PreferRunning(running?.Dir, install, candidates.Select(c => c.Item1));
        // 5. Nothing found, or only a stale CLI config while the API is stopped: the hand-run install this watch saw.
        install = ApiInstall.ResolveRemembered(install, RememberedApi, apiRunning: running is not null, locatedIsStaleConfig: configIsStale);
        return install is null ? null : ResolvePort(install, sites, running?.Pid);
    }

    private static List<IisConfig.Site> IisSites()
    {
        var appHost = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "inetsrv", "config", "applicationHost.config");
        try { return File.Exists(appHost) ? IisConfig.Sites(File.ReadAllText(appHost)) : new(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Xml.XmlException) { return new(); }
    }

    private static IisConfig.Site? MatchSite(ApiInstall install, List<IisConfig.Site> sites) =>
        install.InstallDir is null ? null : sites.FirstOrDefault(x =>
            string.Equals(Path.GetFullPath(x.PhysicalPath).TrimEnd('\\'), Path.GetFullPath(install.InstallDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));

    private static bool InstallExists(ApiInstall c, List<IisConfig.Site> sites) => c.Deployment switch
    {
        "WindowsService" => c.ServiceName is not null && Native.QueryService(c.ServiceName).State != ServiceRunState.NotInstalled,
        "IIS" => MatchSite(c, sites) is not null,
        _ => Process.GetProcessesByName("SqlAccountRestAPI").Length > 0 || (c.InstallDir is not null && File.Exists(Path.Combine(c.InstallDir, "SqlAccountRestAPI.exe"))),
    };

    /// <summary>Port precedence: setting, service ImagePath first argument (args[0] in the API), CLI PORT, appsettings Kestrel:Port.</summary>
    private ApiInstall ResolvePort(ApiInstall install, List<IisConfig.Site> sites, int? apiPid)
    {
        var isIis = install.Deployment == "IIS";
        var site = isIis ? MatchSite(install, sites) : null;
        if (isIis) install = install with { AppPoolName = install.AppPoolName ?? site?.AppPool };
        int? listen = null, serviceArg = null, appSettings = null;
        if (!isIis && _settings.ApiPort is null)
        {
            if (apiPid is { } pid)
                try { listen = ApiInstall.PortFromListen(Native.GetTcpTable(), pid); } catch (Exception) { }
            if (listen is null && install.Deployment == "WindowsService" && install.ServiceName is not null &&
                ServiceImagePath(install.ServiceName) is { } ip) // in memory only
                serviceArg = ApiInstall.PortFromImagePath(ip);
            if (listen is null && serviceArg is null && !install.PortFromEvidence)
                try
                {
                    var file = install.InstallDir is null ? null : Path.Combine(install.InstallDir, "appsettings.json");
                    if (file is not null && File.Exists(file)) appSettings = ApiInstall.PortFromAppSettings(File.ReadAllText(file));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        var port = ApiInstall.ChoosePort(_settings.ApiPort, isIis,
            site is { Port: { } b, Https: false } ? b : null, // an https-only port cannot be probed over http
            listen, serviceArg, install.PortFromEvidence ? install.Port : null, appSettings);
        return port is { } p ? install with { Port = p, PortFromEvidence = true } : install with { PortFromEvidence = false };
    }

    private async Task FillApi(Snapshot s, ApiInstall? install, Fact<List<ServiceEntry>> services, CancellationToken ct)
    {
        s.ApiDeployment = install?.Deployment is { } d ? Fact<string>.Of(d)
            : _apiPathUnreadable ? Fact<string>.Unknown("the API is running but this account may not read where it is installed (run as Administrator, or pass --log-dir <folder>)")
            : Fact<string>.Unknown("API installation not found (run as Administrator, or pass --log-dir <folder>)");
        s.ApiProcessRunning = await Guard.Run(Short, () =>
        {
            var procs = Process.GetProcessesByName("SqlAccountRestAPI");
            if (procs.Length > 0) { s.ApiPid = Fact<int>.Of(procs[0].Id); return Fact<bool>.Of(true); }
            switch (install?.Deployment)
            {
                case "WindowsService" when install.ServiceName is not null:
                    var state = StateOf(install.ServiceName);
                    if (state == ServiceRunState.NotInstalled)
                    {
                        s.ApiServiceUninstalled = true;
                        return Fact<bool>.Unknown("the API service named in the configuration does not exist (removed or renamed)");
                    }
                    return Fact<bool>.Of(state == ServiceRunState.Running);
                case "WindowsStartup":
                case "Manual": // a hand-run API this tool saw running; no service or IIS install explains it
                    return Fact<bool>.Of(false);
                case "IIS":
                    if (install.AppPoolName is not null && AppPoolState(install.AppPoolName) is { } st) return Fact<bool>.Of(st == "Started");
                    return Process.GetProcessesByName("w3wp").Length > 0
                        ? Fact<bool>.Unknown("IIS worker running, but its app pool could not be matched")
                        : Fact<bool>.Unknown("no IIS worker running; IIS starts it on the first request");
                default:
                    return Fact<bool>.Unknown("API installation not found");
            }
        }, ct);

        s.ApiPortFromEvidence = install?.PortFromEvidence == true || _settings.ApiPort is not null;
        // Without evidence try the shipped default (appsettings 5280) and the code's last fallback (5000).
        var ports = s.ApiPortFromEvidence ? new[] { install?.Port ?? _settings.ApiPort!.Value } : new[] { Settings.DefaultApiPort, 5000 };
        s.ApiResponds = await Guard.Run(TimeSpan.FromSeconds(14), () =>
        {
            foreach (var port in ports)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                try
                {
                    using var resp = Http.GetAsync($"http://localhost:{port}/swagger/index.html", HttpCompletionOption.ResponseHeadersRead, cts.Token).GetAwaiter().GetResult();
                    if ((int)resp.StatusCode < 500) return Fact<bool>.Of(true);
                }
                catch (HttpRequestException) { }
                catch (TaskCanceledException) { }
            }
            return Fact<bool>.Of(false);
        }, ct);
    }

    private static string? AppPoolState(string pool)
    {
        var appcmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "inetsrv", "appcmd.exe");
        if (!File.Exists(appcmd)) return null;
        var output = RunTool(appcmd, new[] { "list", "apppool", pool, "/text:state" }, TimeSpan.FromSeconds(10));
        return output?.Trim() is { Length: > 0 } st ? st : null;
    }

    // ---------- SQLACC, COM ----------

    private List<ProcessInfo> SqlaccProcesses()
    {
        var list = new List<ProcessInfo>();
        foreach (var p in Process.GetProcessesByName(_settings.SqlaccProcessName))
        {
            DateTimeOffset? start = null; bool? responding = null;
            try { start = new DateTimeOffset(p.StartTime); } catch (Exception) { }
            try { if (p.MainWindowHandle != IntPtr.Zero) responding = p.Responding; } catch (Exception) { }
            list.Add(new ProcessInfo(p.Id, start, responding));
        }
        return list;
    }

    /// <summary>Registry only: the ProgID SQLAcc.BizApp has a CLSID. The COM object is never created.</summary>
    private static bool ComRegistered()
    {
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var hkcr = RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, view);
            using var k = hkcr.OpenSubKey(@"SQLAcc.BizApp\CLSID");
            if (k?.GetValue(null) is string { Length: > 0 }) return true;
        }
        return false;
    }

    // ---------- host ----------

    private static List<DiskInfo> Disks() => DriveInfo.GetDrives()
        .Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
        .Select(d => new DiskInfo(d.Name.TrimEnd('\\'), d.AvailableFreeSpace, d.TotalSize)).ToList();

    private string? _firebirdHost;

    /// <summary>
    /// Host/port: setting, then an observed SQLACC connection, then the endpoint the watch remembered, then 127.0.0.1
    /// as a labelled assumption when a local Firebird service exists. Local start time and service state describe the
    /// database only when the target is known to be this machine.
    /// </summary>
    private void ResolveFirebirdTarget(Snapshot s, Fact<List<TcpConnection>> tcp)
    {
        var localFbPids = s.FirebirdServices.Known ? s.FirebirdServices.Value!.Where(f => f.Pid is not null).Select(f => f.Pid!.Value).ToHashSet() : new HashSet<int>();
        var listens = tcp.Known ? tcp.Value!.Where(c => c.State == "LISTEN" && localFbPids.Contains(c.OwnerPid)).ToList() : new();
        int? listenPort = listens.Select(c => (int?)c.LocalPort).FirstOrDefault();
        var wantedPort = _settings.FirebirdPort ?? listenPort ?? Settings.DefaultFirebirdPort;
        var observed = s.SqlaccTcp.Known ? s.SqlaccTcp.Value!.FirstOrDefault(c => c.IsEstablished && c.RemotePort == wantedPort) : null;
        LastObservedEndpoint = observed is null ? null : $"{observed.RemoteAddress}:{observed.RemotePort}";

        string? host = null;
        int port = wantedPort;
        if (s.IsEmbedded)
        {
            // Embedded: no server, port or host; never assume 127.0.0.1.
            s.FirebirdTarget = FirebirdTargetSource.None;
            _firebirdHost = null;
            s.FirebirdServerPid = null;
            s.LocalFirebirdListensElsewhere = false;
            s.FirebirdIsLocal = Fact<bool>.Of(true);
            return;
        }
        if (_settings.FirebirdHost is not null) { host = _settings.FirebirdHost; s.FirebirdTarget = FirebirdTargetSource.Setting; }
        else if (observed is not null) { host = observed.RemoteAddress; port = observed.RemotePort; s.FirebirdTarget = FirebirdTargetSource.ObservedConnection; }
        else if (ParseEndpoint(RememberedEndpoint) is { } remembered) { (host, port) = remembered; s.FirebirdTarget = FirebirdTargetSource.RememberedConnection; }
        else if (s.FirebirdServices.Is(l => l.Count > 0)) { host = "127.0.0.1"; s.FirebirdTarget = FirebirdTargetSource.DefaultLocal; }
        else s.FirebirdTarget = FirebirdTargetSource.None;

        s.FirebirdPort = port;
        _firebirdHost = host;
        // With several local instances, only the one listening on the target port describes the database server.
        s.FirebirdServerPid = listens.Where(c => c.LocalPort == port).Select(c => (int?)c.OwnerPid).FirstOrDefault();
        s.LocalFirebirdListensElsewhere = s.FirebirdServerPid is null && listens.Count > 0;
        s.FirebirdIsLocal = host is null ? Fact<bool>.Unknown("database host unknown")
            : s.FirebirdTarget == FirebirdTargetSource.DefaultLocal ? Fact<bool>.Unknown("database location unknown; 127.0.0.1 was assumed")
            : Fact<bool>.Of(IsLocalAddress(host));
    }

    private static (string Host, int Port)? ParseEndpoint(string? endpoint)
    {
        if (string.IsNullOrEmpty(endpoint)) return null;
        var i = endpoint.LastIndexOf(':');
        return i > 0 && int.TryParse(endpoint[(i + 1)..], out var p) ? (endpoint[..i], p) : null;
    }

    private static bool IsLocalAddress(string host)
    {
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)) return true;
        if (!IPAddress.TryParse(host, out var ip)) return false;
        if (IPAddress.IsLoopback(ip)) return true;
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses).Any(a => a.Address.Equals(ip));
        }
        catch (NetworkInformationException) { return false; }
    }

    private List<HostEvent> Events(TimeSpan window, List<string> fbServiceNames, ApiInstall? install, List<string> notes)
    {
        var fb = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var displayNames = new List<string>();
        foreach (var n in fbServiceNames.Where(n => n != "(application)"))
        {
            fb.Add(n);
            try { using var sc = new ServiceController(n); fb.Add(sc.DisplayName); displayNames.Add(sc.DisplayName); } catch (Exception) { }
        }
        var api = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (install?.ServiceName is { } apiSvc)
        {
            api.Add(apiSvc);
            try { using var sc = new ServiceController(apiSvc); api.Add(sc.DisplayName); displayNames.Add(sc.DisplayName); } catch (Exception) { }
        }
        var appPool = install?.Deployment == "IIS" ? install.AppPoolName : null;

        var wevtutil = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "wevtutil.exe");
        var queries = new List<(string Log, string Query, string What)>
        {
            ("System", EventXmlParser.BuildQuery(EventXmlParser.SystemQueryIds, window), "power, restart, update and IIS events"),
            ("Application", EventXmlParser.BuildQuery(EventXmlParser.ApplicationQueryIds, window), "application crash/hang events"),
        };
        if (EventXmlParser.BuildScmQuery(displayNames, window) is { } scm) queries.Add(("System", scm, "Firebird/API service events"));
        var result = new List<HostEvent>();
        foreach (var (log, query, what) in queries)
        {
            var xml = RunTool(wevtutil, new[] { "qe", log, "/q:" + query, "/f:xml", $"/c:{EventXmlParser.MaxEvents}", "/rd:true" }, TimeSpan.FromSeconds(15))
                      ?? throw new System.TimeoutException();
            if (EventXmlParser.CountEvents(xml) >= EventXmlParser.MaxEvents)
                lock (notes) notes.Add($"Windows events: the {EventXmlParser.MaxEvents}-event limit was reached for {what}; older ones in the window were not read");
            result.AddRange(EventXmlParser.Parse(xml, fb, api, _settings.SqlaccProcessName + ".exe", appPool));
        }
        return result.OrderBy(e => e.Time).ToList();
    }

    private List<FirebirdLogEntry> FirebirdLog(Snapshot s, DateTimeOffset since)
    {
        // Embedded (or probably embedded): beside the loaded engine module, then SQLACC's folder and its firebird* subfolders.
        var embeddedDirs = new List<string?>();
        if (_engineModule is not null) embeddedDirs.Add(EmbeddedFirebird.LogFolder(_engineModule));
        if (!s.FirebirdServices.Is(l => l.Count > 0)) embeddedDirs.AddRange(_sqlaccDirs.SelectMany(EmbeddedFirebird.FoldersBeside));
        if (embeddedDirs.Count > 0) return ReadFirebirdLog(embeddedDirs.Distinct(StringComparer.OrdinalIgnoreCase), since);
        if (!s.FirebirdServices.Known) throw new UserReason("Firebird install unknown");
        var dirs = s.FirebirdServices.Value!.Select(f => f.InstallDir).Where(d => d is not null).Distinct().ToList();
        if (dirs.Count == 0) throw new UserReason("firebird.log not found (no local Firebird install)");
        return ReadFirebirdLog(dirs!, since);
    }

    private static List<FirebirdLogEntry> ReadFirebirdLog(IEnumerable<string?> dirs, DateTimeOffset since)
    {
        foreach (var dir in dirs)
        {
            var file = Path.Combine(dir!, "firebird.log");
            if (!File.Exists(file)) continue;
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            fs.Seek(Math.Max(0, fs.Length - 512 * 1024), SeekOrigin.Begin);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            var lines = reader.ReadToEnd().Split('\n').Select(l => l.TrimEnd('\r'));
            return FirebirdLogParser.Parse(lines, since, FirebirdHandshake.RecentAttempts);
        }
        throw new UserReason("firebird.log not found");
    }

    /// <summary>Optional `--probe-query`: one harmless SELECT through the API. Warned about in the CLI: the API may start or close SQL Account.</summary>
    private async Task<Fact<bool>> ProbeQuery(Snapshot s, CancellationToken ct)
    {
        var port = _settings.ApiPort ?? LocateApiSafe()?.Port ?? Settings.DefaultApiPort;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(60));
            var body = new StringContent("{\"Sql\":\"SELECT 1 AS N FROM RDB$DATABASE\",\"Offset\":0,\"Limit\":1}", Encoding.UTF8, "application/json");
            using var resp = await Http.PostAsync($"http://localhost:{port}/api/biz-objects/query", body, cts.Token);
            return Fact<bool>.Of(resp.IsSuccessStatusCode); // response body is not read or kept
        }
        catch (HttpRequestException) { return Fact<bool>.Of(false); }
        catch (OperationCanceledException) { return Fact<bool>.Unknown("probe query timed out"); }
    }

    private ApiInstall? LocateApiSafe()
    {
        try { return LocateApi(); } catch (Exception) { return null; }
    }

    // ---------- helpers ----------

    private static IEnumerable<string> SafeDirs(string dir)
    {
        try { return Directory.Exists(dir) ? Directory.GetDirectories(dir) : Array.Empty<string>(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Array.Empty<string>(); }
    }

    /// <summary>Runs a read-only system tool and returns stdout, or null on timeout (our own child process is then ended).</summary>
    private static string? RunTool(string exe, IEnumerable<string> args, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new IOException("tool did not start");
        var stdout = p.StandardOutput.ReadToEndAsync();
        _ = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(timeout))
        {
            try { p.Kill(); } catch (Exception) { }
            return null;
        }
        return stdout.GetAwaiter().GetResult();
    }

}
