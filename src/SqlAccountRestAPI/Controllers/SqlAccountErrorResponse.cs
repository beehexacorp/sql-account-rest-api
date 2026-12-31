using SqlAccountRestAPI.Core;

namespace SqlAccountRestAPI.Controllers;

/// <summary>The 400 body of the controllers with their own catch blocks. errorCode is added only for session errors.</summary>
public static class SqlAccountErrorResponse
{
    public static object Create(Exception ex)
    {
        var errorCode = SqlAccountRecoveryException.FindErrorCode(ex);
        if (errorCode == null)
            return new { error = ex.ToString(), code = 400 };
        return new { error = ex.ToString(), code = 400, errorCode };
    }

    /// <summary>
    /// The body of the global exception handler: errorMessage as before (inner message first) for ordinary errors;
    /// for a session error anywhere in the chain, its own message plus errorCode.
    /// </summary>
    public static object CreateForHandler(Exception? exception)
    {
        var recovery = SqlAccountRecoveryException.Find(exception);
        if (recovery == null)
            return new { errorMessage = exception?.InnerException?.Message ?? exception?.Message };
        return new { errorMessage = recovery.Message, errorCode = recovery.ErrorCode };
    }
}
