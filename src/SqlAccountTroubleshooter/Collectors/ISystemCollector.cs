using System.ComponentModel;
using SqlAccountTroubleshooter.Core;

namespace SqlAccountTroubleshooter.Collectors;

public interface ISystemCollector
{
    /// <summary>Cheap 30-second sample: processes, services, TCP table, host resources. No handshake, no logs.</summary>
    Task<Snapshot> SampleAsync(CancellationToken ct);

    /// <summary>Full snapshot for check or an incident: sample + events + firebird.log + Firebird handshake (+ probe query when enabled).</summary>
    Task<Snapshot> FullAsync(DateTimeOffset eventsSince, CancellationToken ct);

    /// <summary>Directories where the API log may be, most likely first.</summary>
    IReadOnlyList<string> CandidateLogDirs();

    /// <summary>SQLACC→Firebird "host:port" remembered by the watch, used when no connection is visible now.</summary>
    string? RememberedEndpoint { get; set; }

    /// <summary>"host:port" of the SQLACC→Firebird connection seen in the last sample, or null.</summary>
    string? LastObservedEndpoint { get; }

    /// <summary>
    /// A hand-run API install the watch saw (state.json); its later absence means "not running". Each sample updates
    /// it (ApiInstall.NextMemory): set for a running Manual API, cleared when seen under another deployment.
    /// </summary>
    ApiMemory? RememberedApi { get; set; }
}

/// <summary>A fixed, privacy-safe reason written by this tool (never a path or name); Guard shows its text as is.</summary>
public sealed class UserReason(string reason) : Exception(reason);

/// <summary>Runs one collector step with a timeout. A failure or denial becomes Unknown with a reason and never affects other steps.</summary>
public static class Guard
{
    public static async Task<Fact<T>> Run<T>(TimeSpan timeout, Func<Fact<T>> step, CancellationToken ct = default)
    {
        try
        {
            return await Task.Run(step, ct).WaitAsync(timeout, ct);
        }
        catch (UserReason e) { return Fact<T>.Unknown(e.Message); }
        catch (FileNotFoundException) { return Fact<T>.Unknown("file not found"); }
        catch (DirectoryNotFoundException) { return Fact<T>.Unknown("folder not found"); }
        catch (TimeoutException) { return Fact<T>.Unknown($"timed out after {timeout.TotalSeconds:0}s"); }
        catch (UnauthorizedAccessException) { return Fact<T>.Unknown("access denied (run as Administrator)"); }
        catch (System.Security.SecurityException) { return Fact<T>.Unknown("access denied (run as Administrator)"); }
        catch (Win32Exception e) when (e.NativeErrorCode == 5) { return Fact<T>.Unknown("access denied (run as Administrator)"); }
        catch (OperationCanceledException) { return Fact<T>.Unknown("cancelled"); }
        // Exception messages can contain machine or user names: report the type only.
        catch (Exception e) { return Fact<T>.Unknown($"failed ({e.GetType().Name})"); }
    }

    public static Task<Fact<T>> Run<T>(TimeSpan timeout, Func<T> step, CancellationToken ct = default) =>
        Run(timeout, () => Fact<T>.Of(step()), ct);
}

/// <summary>Used on non-Windows hosts: every layer is unknown.</summary>
public sealed class UnsupportedCollector : ISystemCollector
{
    public Task<Snapshot> SampleAsync(CancellationToken ct) => Task.FromResult(Make());
    public Task<Snapshot> FullAsync(DateTimeOffset eventsSince, CancellationToken ct) => Task.FromResult(Make());
    public IReadOnlyList<string> CandidateLogDirs() => Array.Empty<string>();
    public string? RememberedEndpoint { get; set; }
    public string? LastObservedEndpoint => null;
    public ApiMemory? RememberedApi { get; set; }

    private static Snapshot Make()
    {
        const string reason = "not a Windows machine";
        return new Snapshot
        {
            Time = DateTimeOffset.Now,
            Tunnel = Fact<ServiceRunState>.Unknown(reason), ApiDeployment = Fact<string>.Unknown(reason),
            ApiProcessRunning = Fact<bool>.Unknown(reason), ApiPid = Fact<int>.Unknown(reason), ApiResponds = Fact<bool>.Unknown(reason),
            ComRegistered = Fact<bool>.Unknown(reason), Sqlacc = Fact<List<ProcessInfo>>.Unknown(reason),
            SqlaccTcp = Fact<List<TcpConnection>>.Unknown(reason), FirebirdServices = Fact<List<FirebirdServiceInfo>>.Unknown(reason),
            FirebirdIsLocal = Fact<bool>.Unknown(reason), FirebirdAnswers = Fact<bool>.Unknown(reason),
            BootTime = Fact<DateTimeOffset>.Unknown(reason), Disks = Fact<List<DiskInfo>>.Unknown(reason),
            MemoryAvailablePercent = Fact<double>.Unknown(reason), Events = Fact<List<HostEvent>>.Unknown(reason),
            FirebirdLog = Fact<List<FirebirdLogEntry>>.Unknown(reason),
        };
    }
}
