using System.Text.RegularExpressions;

namespace SqlAccountTroubleshooter.Core;

/// <summary>Decides whether Firebird is embedded in SQLACC from evidence only; never from the mere absence of a server.</summary>
public static partial class EmbeddedFirebird
{
    public static bool IsEngineModule(string fileName) => EngineDll().IsMatch(Path.GetFileName(fileName));

    /// <param name="engineLoaded">An engine1x.dll is loaded in SQLACC; null when the module list could not be read.</param>
    /// <param name="sqlaccTcp">SQLACC's TCP connections; null when unknown.</param>
    /// <param name="engineBesideSqlacc">A firebird* subfolder of SQLACC's folder holds an engine DLL: supporting evidence only.</param>
    public static Fact<bool> Decide(bool? engineLoaded, IReadOnlyList<TcpConnection>? sqlaccTcp, int firebirdPort, bool engineBesideSqlacc = false)
    {
        if (engineLoaded is null && engineBesideSqlacc && sqlaccTcp is { } t && !t.Any(c => c.IsEstablished && c.RemotePort == firebirdPort))
            return Fact<bool>.Unknown("probably embedded (not confirmed; run as Administrator): an engine DLL is in SQL Account's firebird folder, but SQLACC's loaded modules could not be read");
        if (engineLoaded is null)
            return Fact<bool>.Unknown("SQLACC's loaded modules could not be read (run as Administrator); the database may be on another machine");
        if (engineLoaded == false) return Fact<bool>.Of(false);
        if (sqlaccTcp is null) return Fact<bool>.Unknown("engine DLL loaded, but SQLACC's TCP connections are unknown");
        // An engine DLL together with a connection to a Firebird port is a client/server setup, not embedded.
        return Fact<bool>.Of(!sqlaccTcp.Any(c => c.IsEstablished && c.RemotePort == firebirdPort));
    }

    /// <summary>firebird.log of an embedded engine: the module's folder, or its parent when the module is in "plugins".</summary>
    public static string LogFolder(string modulePath)
    {
        var dir = Path.GetDirectoryName(modulePath) ?? "";
        return Path.GetFileName(dir).Equals("plugins", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(dir) ?? dir : dir;
    }

    /// <summary>SQLACC's folder and its direct firebird* subfolders: where an embedded firebird.log and engine DLL live.</summary>
    public static IEnumerable<string> FoldersBeside(string sqlaccDir)
    {
        yield return sqlaccDir;
        string[] subs;
        try { subs = Directory.GetDirectories(sqlaccDir, "firebird*"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { yield break; }
        foreach (var d in subs) yield return d;
    }

    public static bool HasEngineDll(string dir)
    {
        try { return Directory.EnumerateFiles(dir, "engine*.dll").Any(IsEngineModule) || (Directory.Exists(Path.Combine(dir, "plugins")) && Directory.EnumerateFiles(Path.Combine(dir, "plugins"), "engine*.dll").Any(IsEngineModule)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    [GeneratedRegex(@"^engine\d{2}\.dll$", RegexOptions.IgnoreCase)]
    private static partial Regex EngineDll();
}
