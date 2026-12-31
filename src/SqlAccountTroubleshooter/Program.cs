using System.Reflection;
using SqlAccountTroubleshooter.Cli;
using SqlAccountTroubleshooter.Collectors;
using SqlAccountTroubleshooter.Core;
using SqlAccountTroubleshooter.Report;
using SqlAccountTroubleshooter.Watch;

namespace SqlAccountTroubleshooter;

public static class ExitCodes
{
    public const int Ok = 0;              // command succeeded; for check/export: API healthy
    public const int ProblemFound = 10;   // check/export: a failing layer was diagnosed
    public const int Inconclusive = 11;   // check/export: UNKNOWN or NO_TRAFFIC
    public const int Warning = 12;        // check/export: REQUEST_ERROR_ONLY or TUNNEL_DOWN
    public const int Failed = 1;          // the command itself failed
    public const int NeedsAdministrator = 5;
    public const int NotWindows = 3;
    public const int Usage = 64;
}

public static class Program
{
    private const string Usage = """
        SqlAccountTroubleshooter — read-only diagnosis for the SQL Account REST API

          (no arguments)  show the status in this window and check again every 60 s (Ctrl+C to stop)
          check           check once and show the status in this window (--out <file> also writes HTML)
          export          check once and write a redacted zip to send to support
          watch           watch continuously in this window (Ctrl+C to stop)
          install         install the watch service (needs Administrator)
          uninstall       remove the watch service (needs Administrator) [--purge-data]

        Options: --log-dir <dir> --port <n> --firebird-host <host> --firebird-port <n>
                 --hours <1-48> --out <file> --data-dir <dir> --settings <file>
                 --probe-query  (check only) POST a SELECT 1 through the API. WARNING: the API itself
                                may start or close SQL Account (SQLACC) while handling it.

        Exit codes: 0 healthy/ok, 10 problem found, 11 inconclusive, 12 warning only,
                    1 command failed, 3 not Windows, 5 needs Administrator, 64 usage error.
        """;

    public static async Task<int> Main(string[] args)
    {
        var command = args.Length == 0 || args[0].StartsWith("--", StringComparison.Ordinal) ? "check" : args[0].ToLowerInvariant();
        var doubleClicked = args.Length == 0;
        var (settings, settingsError) = Settings.Load(args);
        ApplyCommandRules(command, settings);
        try
        {
            switch (command)
            {
                case "export":
                {
                    var result = await RunCheckAsync(settings, settingsError, CancellationToken.None);
                    Console.WriteLine(ReportBuilder.Verdict(result.Diagnosis));
                    if (result.Warnings.Contains(NoLogHint)) Console.WriteLine(NoLogHint);
                    var path = settings.OutputPath ?? Path.Combine(Environment.CurrentDirectory, $"sql-account-troubleshooter-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
                    ReportBuilder.WriteZip(result, path);
                    Console.WriteLine($"Zip: {Path.GetFullPath(path)}");
                    return CheckExitCode(result.Diagnosis);
                }
                case "check":
                {
                    using var encoding = ConsoleScreen.EnsureUtf8(); // restored on exit, Ctrl+C or exception
                    if (settings.ProbeQuery)
                        Console.WriteLine("CẢNH BÁO / WARNING: --probe-query gửi một truy vấn SELECT qua API; chính API có thể mở hoặc đóng SQL Account (SQLACC). / sends one SELECT through the API; the API itself may start or close SQL Account (SQLACC).");
                    // Double-click: re-check every 60 s on an interactive console; redirected output checks once.
                    if (doubleClicked && !Console.IsOutputRedirected)
                    {
                        using var cts = new CancellationTokenSource();
                        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
                        return await CheckLoop.RunAsync(
                            async ct => await CheckOnceAsync(settings, settingsError, Console.Out, redraw: true, ct),
                            e => Console.WriteLine($"{DateTimeOffset.Now:HH:mm:ss} Lỗi kiểm tra, sẽ thử lại / Check failed, will retry: {e.GetType().Name}"),
                            (t, ct) => Task.Delay(t, ct), cts.Token);
                    }
                    return await CheckOnceAsync(settings, settingsError, Console.Out, redraw: false, CancellationToken.None);
                }
                case "watch":
                {
                    if (args.Contains("--service") && OperatingSystem.IsWindows())
                    {
                        System.ServiceProcess.ServiceBase.Run(new WatchService(settings));
                        return ExitCodes.Ok;
                    }
                    using var cts = new CancellationTokenSource();
                    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
                    var store = new FileIncidentStore(settings.EffectiveDataDir);
                    Console.WriteLine($"Watching. Data: {settings.EffectiveDataDir}. Ctrl+C to stop.");
                    await new Watcher(CreateCollector(settings), store, new WatchOptions(), m => Console.WriteLine($"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} {m}"))
                        .RunAsync(cts.Token);
                    return ExitCodes.Ok;
                }
                case "install":
                case "uninstall":
                {
                    if (!OperatingSystem.IsWindows()) { Console.Error.WriteLine("Windows only."); return ExitCodes.NotWindows; }
                    if (!ServiceInstaller.IsAdministrator())
                    {
                        Console.Error.WriteLine($"Lệnh '{command}' cần quyền Administrator: bấm chuột phải vào Command Prompt, chọn 'Run as administrator', rồi chạy lại.\n" +
                                                $"The '{command}' command needs Administrator rights: right-click Command Prompt, choose 'Run as administrator', and run it again.");
                        return ExitCodes.NeedsAdministrator;
                    }
                    return command == "install" ? ServiceInstaller.Install(settings, Console.Out) : ServiceInstaller.Uninstall(settings, Console.Out);
                }
                case "help": case "-h": case "/?":
                    Console.WriteLine(Usage);
                    return ExitCodes.Ok;
                default:
                    Console.Error.WriteLine(Usage);
                    return ExitCodes.Usage;
            }
        }
        catch (UntrustedFolderException e)
        {
            Console.Error.WriteLine(e.UserMessage);
            return ExitCodes.Failed;
        }
        catch (UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Không đủ quyền. Chạy lại bằng 'Run as administrator'. / Access denied. Run again with 'Run as administrator'.");
            return ExitCodes.NeedsAdministrator;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"Lỗi / Error: {e.GetType().Name}");
            return ExitCodes.Failed;
        }
    }

    /// <summary>A non-elevated run reads its own folder; say so when the watch service's admin-only folder exists.</summary>
    public static string? ServiceDataWarning(bool elevated, Settings settings, string? serviceDataDir = null)
    {
        serviceDataDir ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SqlAccountTroubleshooter");
        return !elevated && settings.DataDir is null && Directory.Exists(serviceDataDir)
            ? "Dịch vụ theo dõi đã ghi dữ liệu sự cố; chạy bằng quyền Administrator để đưa vào báo cáo. / The watch service has recorded incident data; run as Administrator to include it."
            : null;
    }

    /// <summary>--probe-query is honoured by `check` only; watch, the service and export never send it.</summary>
    public static void ApplyCommandRules(string command, Settings settings)
    {
        if (command != "check") settings.ProbeQuery = false;
    }

    public static int CheckExitCode(Diagnosis d) => d.Primary.Code switch
    {
        DiagnosisCode.HEALTHY => ExitCodes.Ok,
        DiagnosisCode.UNKNOWN or DiagnosisCode.NO_TRAFFIC => ExitCodes.Inconclusive,
        DiagnosisCode.REQUEST_ERROR_ONLY or DiagnosisCode.TUNNEL_DOWN => ExitCodes.Warning,
        _ => ExitCodes.ProblemFound,
    };

    public static ISystemCollector CreateCollector(Settings settings) =>
        OperatingSystem.IsWindows() ? new WindowsCollector(settings) : new UnsupportedCollector();

    public static async Task<CheckResult> RunCheckAsync(Settings settings, string? settingsError, CancellationToken ct)
    {
        var collector = CreateCollector(settings);
        collector.RememberedEndpoint = RememberedEndpoint(settings);
        var now = DateTimeOffset.Now;
        var windowStart = now - TimeSpan.FromHours(settings.Hours);
        var logDirs = collector.CandidateLogDirs();
        // Read the log first: a failure older than the window moves the start of the event search back with it.
        var log = ReadApiLog(settings, logDirs, windowStart);
        var earliest = log.Events.FirstOrDefault()?.Time ?? windowStart;
        var eventsSince = new[] { windowStart, earliest.AddMinutes(-10) }.Min();
        if (now - eventsSince > TimeSpan.FromHours(72)) eventsSince = now - TimeSpan.FromHours(72);
        var snapshot = await collector.FullAsync(eventsSince, ct);
        return Assemble(settings, settingsError, snapshot, log, windowStart, now);
    }

    /// <summary>Remembered SQLACC→Firebird endpoint from the watch (admin-only folder). Never shown in reports.</summary>
    private static string? RememberedEndpoint(Settings settings)
    {
        try { return new FileIncidentStore(settings.EffectiveDataDir).LoadState()?.FirebirdEndpoint; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public const string NoLogHint = "API log not found: run as Administrator, or pass --log-dir <folder>";

    public sealed record ApiLogRead(string? Dir, List<ApiEvent> Events, List<string> Warnings, DateTimeOffset? FirstReadable);

    /// <summary>Reads the window; if a connection/login failure is unresolved and no data query succeeded in the window, reads older files back to a success.</summary>
    public static ApiLogRead ReadApiLog(Settings settings, IEnumerable<string> logDirs, DateTimeOffset windowStart)
    {
        var warnings = new List<string>();
        var dirs = settings.LogDir is not null ? new[] { settings.LogDir }.Concat(logDirs) : logDirs;
        var logDir = ApiInstall.PickLogDir(dirs);
        if (logDir is null)
        {
            warnings.Add(NoLogHint); // never print a folder we guessed
            return new(null, new(), warnings, null);
        }
        var reader = new ApiLogReader(logDir);
        var all = reader.ReadAll(windowStart.LocalDateTime);
        var events = all.Where(e => e.Time >= windowStart).ToList();
        var beforeWindow = all.Where(e => e.Time < windowStart).ToList(); // same hourly file, earlier minutes
        if (reader.Parser.RejectedHeaderCount > 0) warnings.Add($"{reader.Parser.RejectedHeaderCount} log line(s) that only looked like log entries were ignored");
        DateTimeOffset? firstReadable = events.FirstOrDefault()?.Time;

        var hasSuccess = events.Any(e => e.Outcome == ApiOutcome.Success && e.IsDataQuery);
        var hasFailure = events.Any(e => e.Outcome is ApiOutcome.ConnectionError or ApiOutcome.LoginError);
        if (hasFailure && !hasSuccess)
        {
            var older = new List<ApiEvent>();
            DateTimeOffset? first = null;
            if (!beforeWindow.Any(e => e.Outcome == ApiOutcome.Success && e.IsDataQuery))
            {
                var local = windowStart.LocalDateTime;
                (older, first) = ApiLogReader.ReadBackUntilSuccess(logDir, local.Date.AddHours(local.Hour));
            }
            events = older.Concat(beforeWindow).Concat(events).ToList();
            firstReadable = first ?? beforeWindow.FirstOrDefault()?.Time ?? firstReadable;
        }
        return new(logDir, events, warnings, firstReadable);
    }

    /// <summary>Reads the API log and stored incidents, then runs the rules. Separate from collection so it runs on any OS.</summary>
    public static CheckResult BuildResult(Settings settings, string? settingsError, Snapshot snapshot, IEnumerable<string> logDirs, DateTimeOffset windowStart, DateTimeOffset now) =>
        Assemble(settings, settingsError, snapshot, ReadApiLog(settings, logDirs, windowStart), windowStart, now);

    private static CheckResult Assemble(Settings settings, string? settingsError, Snapshot snapshot, ApiLogRead log, DateTimeOffset windowStart, DateTimeOffset now)
    {
        var warnings = new List<string>(log.Warnings);
        if (settingsError is not null) warnings.Add(settingsError);
        var store = new FileIncidentStore(settings.EffectiveDataDir);
        List<Incident> incidents;
        try { incidents = store.LoadAll().Where(i => now - i.OpenedAt < FileIncidentStore.MaxAge).ToList(); }
        catch (UnauthorizedAccessException) { incidents = new(); warnings.Add("Stored incidents: access denied (run as Administrator to include them)"); }

        if (ServiceDataWarning(FolderTrust.IsElevated(), settings) is { } serviceData) warnings.Add(serviceData);
        var diagnosis = Rules.Diagnose(new DiagnosisInput { Snapshot = snapshot, ApiEvents = log.Events, ApiLogRead = log.Dir is not null, SqlaccTcpSeenEarlier = false });
        if (diagnosis.FailureStartIsLowerBound && log.FirstReadable is { } first)
            warnings.Add($"The failure began before {Rules.Fmt(first)}, the first readable API log entry (the API keeps about 31 hourly files)");
        return new CheckResult
        {
            GeneratedAt = now,
            ToolVersion = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "dev",
            Snapshot = snapshot,
            Diagnosis = diagnosis,
            ApiLogFound = log.Dir is not null,
            WindowStart = new[] { windowStart, log.Events.FirstOrDefault()?.Time ?? windowStart }.Min(),
            ApiEvents = log.Events,
            Incidents = incidents,
            Warnings = warnings,
        };
    }

    /// <summary>
    /// One check printed as the status screen. An HTML file is written only with --out. In loop mode the screen is
    /// redrawn and shows the time of this check and of the next one.
    /// </summary>
    public static async Task<int> CheckOnceAsync(Settings settings, string? settingsError, TextWriter output, bool redraw, CancellationToken ct,
        Func<Settings, string?, CancellationToken, Task<CheckResult>>? run = null, bool? color = null)
    {
        var result = await (run ?? RunCheckAsync)(settings, settingsError, ct);
        var useColor = color ?? (ReferenceEquals(output, Console.Out) && ConsoleScreen.UseColor());
        string? header = null;
        if (redraw)
        {
            try { Console.Clear(); } catch (Exception) { /* no console: just print */ }
            var now = DateTimeOffset.Now;
            header = $"Kiểm tra lúc / Checked at {now:HH:mm:ss}; lần sau / next at {(now + CheckLoop.Interval):HH:mm:ss}. Ctrl+C để dừng / to stop.";
        }
        ConsoleScreen.Write(output, result, ReferenceEquals(output, Console.Out) ? ConsoleScreen.Width() : ConsoleScreen.FallbackWidth, useColor, header);
        if (settings.OutputPath is { } outPath)
        {
            var full = Path.GetFullPath(outPath);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, ReportBuilder.Html(result));
            output.WriteLine($"Báo cáo / Report: {full}");
        }
        output.Flush();
        return CheckExitCode(result.Diagnosis);
    }
}
