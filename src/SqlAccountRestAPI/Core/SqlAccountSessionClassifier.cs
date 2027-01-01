using System.Runtime.InteropServices;

namespace SqlAccountRestAPI.Core;

/// <summary>
/// Decides whether an error means the SQL Account session is lost (database connection or COM server gone).
/// Unknown errors are not a lost session. The decision rests on the text: the HRESULT seen with it on Windows
/// (0x8000FFFF, E_UNEXPECTED) is generic and does not count by itself.
/// </summary>
public static class SqlAccountSessionClassifier
{
    // "Error writing data to the connection" is confirmed on Windows (story 1.1, as COMException 0x8000FFFF).
    // The others are standard Firebird texts not seen yet: isc_net_read_err (335544726),
    // isc_network_error (335544721), isc_lost_db_connection (335544741).
    private static readonly string[] LostConnectionTexts =
    {
        "Error writing data to the connection",
        "Error reading data from the connection",
        "Unable to complete network request to host",
        "Connection lost to database",
    };

    // RPC_S_SERVER_UNAVAILABLE, RPC_E_DISCONNECTED, RPC_S_CALL_FAILED, CO_E_OBJNOTCONNECTED.
    private static readonly int[] LostComHResults =
    {
        unchecked((int)0x800706BA),
        unchecked((int)0x80010108),
        unchecked((int)0x800706BE),
        unchecked((int)0x800401FD),
    };

    public static bool IsSessionLost(Exception? exception)
    {
        return IsDatabaseConnectionLost(exception) ||
            Flatten(exception).Any(e => e is COMException && LostComHResults.Contains(e.HResult));
    }

    /// <summary>
    /// Only the lost-connection texts: the database connection itself is gone. The COM codes above say the COM link
    /// is gone, which is a lost session but not this proof (spec 4.2, window exception).
    /// </summary>
    public static bool IsDatabaseConnectionLost(Exception? exception) =>
        Flatten(exception).Any(e => LostConnectionTexts.Any(t => e.Message.Contains(t, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// E_UNEXPECTED (0x8000FFFF) anywhere in the chain. Not a lost session by itself ("Catastrophic failure" was seen
    /// on a dead connection on Windows, but the code is generic); the caller checks the session before deciding.
    /// </summary>
    public static bool HasGenericComFailure(Exception? exception) =>
        Flatten(exception).Any(e => e is COMException && e.HResult == unchecked((int)0x8000FFFF));

    /// <summary>
    /// Conservative: the exact SQL Account text for a wrong password is not known yet, so only a message
    /// that names the password as invalid, incorrect or wrong counts.
    /// </summary>
    public static bool IsWrongPassword(Exception? exception)
    {
        return Flatten(exception).Any(e =>
            e.Message.Contains("password", StringComparison.OrdinalIgnoreCase) &&
            new[] { "invalid", "incorrect", "wrong" }.Any(w => e.Message.Contains(w, StringComparison.OrdinalIgnoreCase)));
    }

    private static IEnumerable<Exception> Flatten(Exception? exception)
    {
        var pending = new Stack<Exception>();
        if (exception != null) pending.Push(exception);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            yield return current;
            if (current is AggregateException aggregate)
                foreach (var inner in aggregate.InnerExceptions) pending.Push(inner);
            else if (current.InnerException != null)
                pending.Push(current.InnerException);
        }
    }
}
