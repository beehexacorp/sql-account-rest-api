using System.Runtime.CompilerServices;
using SqlAccountRestAPI.Helpers;

namespace SqlAccountRestAPI.Tests;

/// <summary>
/// Before any test runs, points the credentials file (and the files kept beside it) at a temp folder, so no test can
/// read or overwrite a real stored login in the user's profile.
/// </summary>
internal static class TestCredentialsFolder
{
    [ModuleInitializer]
    internal static void Redirect() =>
        SqlAccountLoginHelper._credentialsPath =
            Path.Combine(Path.GetTempPath(), "SqlAccountRestAPI.Tests-" + Guid.NewGuid().ToString("N"), "credentials.enc");
}
