using System.Text.Json;
using System.Text.Json.Serialization;

namespace SqlAccountTroubleshooter.Core;

/// <summary>Overrides from settings.json (data folder) and the command line. Every field is optional.</summary>
public sealed class Settings
{
    public string? LogDir { get; set; }
    public int? ApiPort { get; set; }
    public string? FirebirdHost { get; set; }
    public int? FirebirdPort { get; set; }
    public string SqlaccProcessName { get; set; } = "SQLACC";
    [JsonIgnore] // command line only: a settings file must never redirect writes/deletes or enable side effects
    public string? DataDir { get; set; }
    [JsonIgnore] // command line only: a settings file must never redirect writes/deletes or enable side effects
    public string? OutputPath { get; set; }
    [JsonIgnore] // command line only: a settings file must never redirect writes/deletes or enable side effects
    public bool ProbeQuery { get; set; }
    public int Hours { get; set; } = 2;
    [JsonIgnore] // command line only: a settings file must never redirect writes/deletes or enable side effects
    public bool NoOpen { get; set; }
    [JsonIgnore] // command line only: a settings file must never redirect writes/deletes or enable side effects
    public bool PurgeData { get; set; }

    public const int DefaultApiPort = 5280;
    public const int DefaultFirebirdPort = 3050;

    /// <summary>
    /// ProgramData for elevated and LocalSystem runs (the service and `install`); a normal user's own
    /// %LOCALAPPDATA% otherwise, since it can neither write nor read the admin-only folder.
    /// </summary>
    public static string DefaultDataDir => OperatingSystem.IsWindows() && Cli.FolderTrust.IsElevated()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SqlAccountTroubleshooter")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SqlAccountTroubleshooter");

    /// <summary>
    /// The --data-dir value for the service command line: full path without a trailing separator (a trailing "\" would
    /// escape the closing quote). A drive root is refused (null + reason).
    /// </summary>
    public static (string? Arg, string? Error) ServiceDataDirArgument(string dir)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
        if (string.Equals(Path.TrimEndingDirectorySeparator(Path.GetPathRoot(full) ?? ""), full, StringComparison.OrdinalIgnoreCase))
            return (null, $"--data-dir cannot be a drive root: {dir}");
        return (full, null);
    }

    /// <summary>Settings given on the command line that the watch service needs too (saved by `install`).</summary>
    [JsonIgnore]
    public Dictionary<string, object> ServiceOptionsGiven { get; } = new();

    /// <summary>
    /// Merges <paramref name="values"/> into a settings.json (existing keys kept, given keys replaced) and writes it atomically.
    /// Only call on a file inside a folder already verified as trusted.
    /// </summary>
    public static void MergeIntoFile(string path, IReadOnlyDictionary<string, object> values)
    {
        var obj = new System.Text.Json.Nodes.JsonObject();
        if (File.Exists(path))
        {
            try { obj = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path)) as System.Text.Json.Nodes.JsonObject ?? obj; }
            catch (JsonException) { /* replaced by a valid file */ }
        }
        foreach (var (k, v) in values)
            obj[k] = v switch
            {
                int i => System.Text.Json.Nodes.JsonValue.Create(i),
                string str => System.Text.Json.Nodes.JsonValue.Create(str),
                _ => throw new ArgumentException($"unsupported setting type for {k}"),
            };
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, path, overwrite: true);
    }

    public string EffectiveDataDir => DataDir ?? DefaultDataDir;

    public bool IsDefaultDataDir => string.Equals(Path.GetFullPath(EffectiveDataDir).TrimEnd(Path.DirectorySeparatorChar),
        Path.GetFullPath(DefaultDataDir).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Loads settings.json from the data folder (only port/host/log-dir style fields), then applies command-line options.
    /// <paramref name="untrustedReason"/> returns why a folder must not be trusted (null = trusted); a settings file in an
    /// untrusted folder is ignored. By default this check runs on Windows for elevated processes.
    /// </summary>
    public static (Settings Settings, string? Error) Load(IReadOnlyList<string> args, Func<string, string?>? untrustedReason = null)
    {
        untrustedReason ??= DefaultTrustCheck;
        var settings = new Settings();
        string? settingsFile = null;
        for (var i = 0; i < args.Count - 1; i++)
            if (args[i] == "--settings") settingsFile = args[i + 1];
        var dataDirArg = Value(args, "--data-dir");
        var explicitFile = settingsFile is not null;
        settingsFile ??= Path.Combine(dataDirArg ?? DefaultDataDir, "settings.json");
        string? error = null;
        try
        {
            var problem = explicitFile ? null : untrustedReason(Path.GetDirectoryName(settingsFile)!);
            if (problem is not null && File.Exists(settingsFile))
                error = $"settings.json ignored: its folder is not trusted ({problem})";
            else if (File.Exists(settingsFile))
                settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(settingsFile), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new Settings();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            settings = new Settings();
            error = $"settings file not used: {e.GetType().Name}";
        }

        for (var i = 0; i < args.Count; i++)
        {
            string? Next() => i + 1 < args.Count ? args[++i] : null;
            switch (args[i])
            {
                case "--log-dir": if (Next() is { } ld) settings.ServiceOptionsGiven["LogDir"] = settings.LogDir = ld; break;
                case "--port": if (int.TryParse(Next(), out var p) && p is > 0 and < 65536) settings.ServiceOptionsGiven["ApiPort"] = (settings.ApiPort = p).Value; break;
                case "--firebird-host": if (Next() is { } fh) settings.ServiceOptionsGiven["FirebirdHost"] = settings.FirebirdHost = fh; break;
                case "--firebird-port": if (int.TryParse(Next(), out var f) && f is > 0 and < 65536) settings.ServiceOptionsGiven["FirebirdPort"] = (settings.FirebirdPort = f).Value; break;
                case "--sqlacc-process": if (Next() is { } sp) settings.ServiceOptionsGiven["SqlaccProcessName"] = settings.SqlaccProcessName = sp; break;
                case "--data-dir": settings.DataDir = Next(); break;
                case "--out": settings.OutputPath = Next(); break;
                case "--hours": settings.Hours = int.TryParse(Next(), out var h) && h is > 0 and <= 48 ? h : settings.Hours; break;
                case "--probe-query": settings.ProbeQuery = true; break;
                case "--no-open": settings.NoOpen = true; break;
                case "--purge-data": settings.PurgeData = true; break;
            }
        }
        return (settings, error);
    }

    private static string? DefaultTrustCheck(string dir) =>
        OperatingSystem.IsWindows() && Cli.FolderTrust.IsElevated() ? Cli.FolderTrust.Problem(dir) : null;

    private static string? Value(IReadOnlyList<string> args, string name)
    {
        for (var i = 0; i < args.Count - 1; i++) if (args[i] == name) return args[i + 1];
        return null;
    }
}
