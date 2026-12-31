using System.Globalization;
using System.Text.RegularExpressions;

namespace SqlAccountTroubleshooter.Core;

/// <summary>
/// Parses firebird.log entries ("HOST\tThu Jan  2 08:58:01 2026", or "HOST (Server)\t..." in 2.5, followed by
/// tab-indented text). Only fixed texts are kept: a recognised operation, or "OTHER" with the category.
/// Host, client, address, user and file names never leave this parser.
/// </summary>
public static partial class FirebirdLogParser
{
    private static readonly (string Phrase, string Category)[] Known =
    {
        ("Error writing data to the connection", "network-error"),
        ("Error reading data from the connection", "network-error"),
        ("connection lost to database", "network-error"),
        ("connection shutdown", "network-error"),
        ("terminated abnormally", "crash"),
        ("Shutting down the server", "shutdown"),
        ("Guardian starting", "startup"),
        ("Server starting", "startup"),
    };

    /// <param name="ownHandshakes">Times of this tool's own handshakes: network-error lines within 2 s of them are ours and are skipped.</param>
    public static List<FirebirdLogEntry> Parse(IEnumerable<string> lines, DateTimeOffset since, IReadOnlyCollection<DateTimeOffset>? ownHandshakes = null)
    {
        var result = new List<FirebirdLogEntry>();
        DateTimeOffset? current = null;
        var gotBody = false;
        foreach (var raw in lines)
        {
            var m = Header().Match(raw);
            if (m.Success)
            {
                var stamp = Regex.Replace(m.Groups[1].Value, " +", " ");
                current = DateTime.TryParseExact(stamp, "ddd MMM d HH:mm:ss yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)
                    ? new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local)) : null;
                gotBody = false;
                continue;
            }
            var text = raw.Trim();
            if (current is null || gotBody || text.Length == 0 || current < since) continue;
            gotBody = true; // first body line only: later lines carry details such as file names
            var (category, safe) = Classify(text);
            if (category == "network-error" && ownHandshakes is not null && ownHandshakes.Any(h => (h - current.Value).Duration() <= TimeSpan.FromSeconds(2)))
                continue;
            result.Add(new FirebirdLogEntry(current.Value, category, safe));
        }
        return result;
    }

    /// <summary>Returns a category and a fixed text. Unrecognised lines become "OTHER (&lt;category&gt;)".</summary>
    public static (string Category, string Text) Classify(string text)
    {
        var inet = InetError().Match(text);
        if (inet.Success) return ("network-error", $"INET/inet_error: {inet.Groups[1].Value} errno = {inet.Groups[2].Value}");
        foreach (var (phrase, category) in Known)
            if (text.Contains(phrase, StringComparison.OrdinalIgnoreCase)) return (category, phrase);
        var t = text.ToLowerInvariant();
        var cat = t.Contains("inet") || t.Contains("connection") ? "network-error"
            : t.Contains("abnormal") || t.Contains("crash") ? "crash"
            : t.Contains("shut") ? "shutdown"
            : t.Contains("start") ? "startup"
            : "other";
        return (cat, $"OTHER ({cat})");
    }

    [GeneratedRegex(@"^INET/inet_error: ([a-z]{1,12}) errno = (\d{1,6})")]
    private static partial Regex InetError();

    // Host part may contain spaces in 2.5 ("HOST (Server)"); the date follows the first tab.
    [GeneratedRegex(@"^[^\t]+\t+(\w{3} \w{3} +\d{1,2} \d{2}:\d{2}:\d{2} \d{4})\s*$")]
    private static partial Regex Header();
}
