
namespace SqlAccountTroubleshooter.Core;

/// <summary>
/// Allowlist-based reduction of free text: known messages are replaced by our own canonical phrase,
/// everything else by a fixed class. Paths keep known route words only.
/// </summary>
public static class Scrubber
{
    public static readonly string[] ConnectionErrorPhrases =
    {
        "Error writing data to the connection",
        "Error reading data from the connection",
        "Unable to complete network request to host",
        "connection shutdown",
        "connection lost to database",
        "connection rejected by remote interface",
        "Connection reset by peer",
    };

    public static readonly string[] LoginErrorPhrases =
    {
        "The login information in the credentials file is invalid or outdated",
        "Login failed",
    };

    public static readonly string[] OtherKnownPhrases =
    {
        "Cannot load SQLAcc.BizApp Assembly",
        "Cannot create instance of SQLAcc.BizApp",
        "SQLAcc.BizApp is not supported on this platform",
    };

    public static ApiOutcome ClassifyError(string? message)
    {
        if (string.IsNullOrEmpty(message)) return ApiOutcome.OtherError;
        if (ConnectionErrorPhrases.Any(p => message.Contains(p, StringComparison.OrdinalIgnoreCase))) return ApiOutcome.ConnectionError;
        if (LoginErrorPhrases.Any(p => message.Contains(p, StringComparison.OrdinalIgnoreCase))) return ApiOutcome.LoginError;
        return ApiOutcome.OtherError;
    }

    /// <summary>
    /// Returns only our own canonical phrases found in the message. Anything unrecognised becomes the fixed class
    /// OTHER_ERROR with the HTTP status: no part of an unknown message is ever kept.
    /// </summary>
    public static string Scrub(string? message, int status)
    {
        if (!string.IsNullOrWhiteSpace(message))
        {
            var known = ConnectionErrorPhrases.Concat(LoginErrorPhrases).Concat(OtherKnownPhrases)
                .Where(p => message.Contains(p, StringComparison.OrdinalIgnoreCase)).ToList();
            if (known.Count > 0) return string.Join("; ", known);
        }
        return $"OTHER_ERROR (HTTP {status})";
    }

    // Known API route words; every other path segment becomes {v}.
    private static readonly HashSet<string> RouteWords = new(StringComparer.Ordinal)
    {
        "api", "app", "biz-objects", "customer-invoices", "customer-payments", "customers", "history",
        "sales-invoices", "sales-orders", "stock-adjustments", "stock-item-templates", "stock-items",
        "actions", "code", "days-ago", "docno", "download", "email", "from-date", "info", "log-detail", "logs",
        "modules", "login", "payment", "query", "transfer", "update", "notification-hub", "negotiate", "swagger", "dashboard",
    };

    /// <summary>Keeps known route words only. Query strings are dropped.</summary>
    public static string StripPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/";
        var q = path.IndexOfAny(new[] { '?', '#' });
        if (q >= 0) path = path[..q];
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => RouteWords.Contains(s.ToLowerInvariant()) ? s.ToLowerInvariant() : "{v}");
        return "/" + string.Join('/', segments);
    }
}
