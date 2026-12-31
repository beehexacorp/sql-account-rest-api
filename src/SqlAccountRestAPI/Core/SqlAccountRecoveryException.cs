namespace SqlAccountRestAPI.Core;

/// <summary>
/// errorCode values. They are added to the HTTP 400 body only for session errors; ordinary errors have none.
/// <list type="bullet">
/// <item><description>DB_CONNECTION_LOST: the connection was lost and a read failed twice, or reconnecting failed or timed out. On a write that failed before it started, nothing was sent.</description></item>
/// <item><description>WRITE_NOT_SAVED: a write lost the connection before Save(). Nothing was saved; it can be sent again.</description></item>
/// <item><description>WRITE_RESULT_UNKNOWN: a write lost the connection from Save() on, or a POST query that is not SELECT/WITH lost it. It may have been saved; check before sending again.</description></item>
/// <item><description>RECOVERY_BACKOFF: waiting after a failed reconnect. Nothing was sent; try later.</description></item>
/// <item><description>LOGIN_REQUIRED: automatic login is stopped (no or refused credentials, or the company of a lost session is unknown). Nothing was sent; a person must call /api/app/login.</description></item>
/// <item><description>COMPANY_CHANGED: after reconnecting SQL Account opened a different company. Nothing was sent; blocked until /api/app/login, also across an API restart (a hash of the company identity is stored beside the credentials).</description></item>
/// <item><description>SQLACC_NOT_RESPONDING: SQL Account does not answer (hung, or a dialog is open). Nothing was sent. The API closes only a windowless SQLACC process that it started itself; it never closes one a person uses.</description></item>
/// <item><description>SQLACC_IN_USE: the reconnect landed in an SQL Account the API did not start (for example one a person has open) whose session does not work. The API never logs in there. Nothing was sent; a person must close SQL Account, then send again.</description></item>
/// <item><description>RECOVERY_IN_PROGRESS: the request waited the limit (30 s) for a reconnect or for other requests. Nothing was sent; try again.</description></item>
/// </list>
/// For writes, every code except WRITE_RESULT_UNKNOWN means nothing was saved. Only WRITE_NOT_SAVED says sending again will help now.
/// </summary>
public static class SqlAccountErrorCodes
{
    public const string DbConnectionLost = "DB_CONNECTION_LOST";
    public const string WriteNotSaved = "WRITE_NOT_SAVED";
    public const string WriteResultUnknown = "WRITE_RESULT_UNKNOWN";
    public const string RecoveryBackoff = "RECOVERY_BACKOFF";
    public const string LoginRequired = "LOGIN_REQUIRED";
    public const string SqlAccountNotResponding = "SQLACC_NOT_RESPONDING";
    public const string CompanyChanged = "COMPANY_CHANGED";
    public const string SqlAccountInUse = "SQLACC_IN_USE";
    public const string RecoveryInProgress = "RECOVERY_IN_PROGRESS";
}

/// <summary>An error about the SQL Account session, with an errorCode for the caller.</summary>
public class SqlAccountRecoveryException : Exception
{
    public string ErrorCode { get; }

    public SqlAccountRecoveryException(string errorCode, string message, Exception? inner = null)
        : base(message, inner)
    {
        ErrorCode = errorCode;
    }

    /// <summary>The first recovery error in the chain, or null for ordinary errors.</summary>
    public static SqlAccountRecoveryException? Find(Exception? exception)
    {
        for (var e = exception; e != null; e = e.InnerException)
            if (e is SqlAccountRecoveryException recovery) return recovery;
        return null;
    }

    /// <summary>The errorCode of the first recovery error in the chain, or null for ordinary errors.</summary>
    public static string? FindErrorCode(Exception? exception) => Find(exception)?.ErrorCode;
}
