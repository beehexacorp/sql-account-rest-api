using System.Text.Json;

namespace SqlAccountTroubleshooter.Core;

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
