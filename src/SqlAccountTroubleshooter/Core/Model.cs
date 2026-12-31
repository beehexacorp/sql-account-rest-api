using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SqlAccountTroubleshooter.Core;

/// <summary>A reading that is either known or unknown with a reason. Unknown is never treated as healthy.</summary>
public sealed record Fact<T>(bool Known, T? Value, string? UnknownReason)
{
    public static Fact<T> Of(T value) => new(true, value, null);
    public static Fact<T> Unknown(string reason) => new(false, default, reason);
    public bool Is(Func<T, bool> predicate) => Known && Value is not null && predicate(Value);
}

public enum ServiceRunState { Running, Stopped, NotInstalled }

public enum Confidence { Confirmed, Likely, Unclear }

public sealed record ProcessInfo(int Pid, DateTimeOffset? StartTime, bool? Responding);

/// <summary>One TCP connection owned by a watched process. Addresses are kept only in memory for matching; reports show port and whether the peer is local.</summary>
public sealed record TcpConnection(int OwnerPid, [property: JsonIgnore] string LocalAddress, int LocalPort, [property: JsonIgnore] string RemoteAddress, int RemotePort, string State)
{
    public bool IsEstablished => State == "ESTABLISHED";
}

/// <summary>ServiceName and InstallDir are used for matching only and never written out: instance names and paths are site-chosen.</summary>
public sealed record FirebirdServiceInfo([property: JsonIgnore] string ServiceName, ServiceRunState State, int? Pid, DateTimeOffset? StartTime, [property: JsonIgnore] string? InstallDir)
{
    public string Label { get; init; } = ServiceName is not null && Regex.IsMatch(ServiceName, "^(Firebird|FirebirdServer|FirebirdGuardianDefaultInstance|FirebirdServerDefaultInstance|\\(application\\))$") ? ServiceName : "Firebird service";
}

public sealed record DiskInfo(string Drive, long FreeBytes, long TotalBytes);

public enum HostEventKind
{
    HostSlept, HostResumed, HostRebooted, UnexpectedShutdown, WindowsUpdate, AppPoolRecycled,
    FirebirdServiceStopped, FirebirdServiceStarted, FirebirdServiceCrashed,
    ApiServiceStopped, ApiServiceStarted, ApiServiceCrashed,
    SqlaccCrashed, SqlaccHung, FirebirdCrashed, ApiCrashed,
}

/// <summary>A Windows event reduced to an allowlisted shape: time, kind, numeric id. No message text.</summary>
public sealed record HostEvent(DateTimeOffset Time, HostEventKind Kind, string Source, int EventId);

/// <summary>A firebird.log entry reduced to a category and scrubbed text.</summary>
public sealed record FirebirdLogEntry(DateTimeOffset Time, string Category, string ScrubbedText);

/// <summary>Everything collected at one moment. All fields are allowlisted; nothing here may hold bodies, SQL, host or user names.</summary>
public sealed class Snapshot
{
    public DateTimeOffset Time { get; set; }
    public Fact<ServiceRunState> Tunnel { get; set; } = Fact<ServiceRunState>.Unknown("not collected");
    public Fact<string> ApiDeployment { get; set; } = Fact<string>.Unknown("not collected");
    public Fact<bool> ApiProcessRunning { get; set; } = Fact<bool>.Unknown("not collected");
    public Fact<int> ApiPid { get; set; } = Fact<int>.Unknown("not collected");
    public Fact<bool> ApiResponds { get; set; } = Fact<bool>.Unknown("not collected");
    public Fact<bool> ComRegistered { get; set; } = Fact<bool>.Unknown("not collected");
    public Fact<List<ProcessInfo>> Sqlacc { get; set; } = Fact<List<ProcessInfo>>.Unknown("not collected");
    public Fact<List<TcpConnection>> SqlaccTcp { get; set; } = Fact<List<TcpConnection>>.Unknown("not collected");
    public Fact<List<FirebirdServiceInfo>> FirebirdServices { get; set; } = Fact<List<FirebirdServiceInfo>>.Unknown("not collected");
    /// <summary>Firebird port the tool targets (from an observed SQLACC connection, settings, or 3050).</summary>
    public int FirebirdPort { get; set; } = 3050;
    /// <summary>Where the Firebird host/port came from. DefaultLocal means nothing pointed at a server and 127.0.0.1 was assumed.</summary>
    public FirebirdTargetSource FirebirdTarget { get; set; } = FirebirdTargetSource.None;
    /// <summary>True when the database server is known to be this machine (loopback/own address seen from SQLACC, or set explicitly).</summary>
    public Fact<bool> FirebirdIsLocal { get; set; } = Fact<bool>.Unknown("not collected");
    /// <summary>Result of the credential-free op_connect handshake: "Firebird answers", not "the database file opens".</summary>
    public Fact<bool> FirebirdAnswers { get; set; } = Fact<bool>.Unknown("handshake runs only in check or on an incident");
    public Fact<DateTimeOffset> BootTime { get; set; } = Fact<DateTimeOffset>.Unknown("not collected");
    public Fact<List<DiskInfo>> Disks { get; set; } = Fact<List<DiskInfo>>.Unknown("not collected");
    public Fact<double> MemoryAvailablePercent { get; set; } = Fact<double>.Unknown("not collected");
    public Fact<List<HostEvent>> Events { get; set; } = Fact<List<HostEvent>>.Unknown("not collected");
    public Fact<List<FirebirdLogEntry>> FirebirdLog { get; set; } = Fact<List<FirebirdLogEntry>>.Unknown("not collected");
    public const string ProbeNotUsed = "--probe-query not used";
    public Fact<bool> ProbeQuerySucceeded { get; set; } = Fact<bool>.Unknown(ProbeNotUsed);
    /// <summary>True when the API port came from evidence (service arguments, CLI config, appsettings, IIS binding or a setting).</summary>
    public bool ApiPortFromEvidence { get; set; }
    /// <summary>
    /// True: Firebird runs embedded in SQLACC (an engine1x.dll is loaded and SQLACC has no TCP connection to a Firebird
    /// port). False: client/server. Unknown when modules could not be read: the database location is then unknown.
    /// </summary>
    public Fact<bool> FirebirdEmbedded { get; set; } = Fact<bool>.Unknown("not collected");
    public bool IsEmbedded => FirebirdEmbedded.Is(e => e);

    /// <summary>True when the API's Windows service is positively gone (ERROR_SERVICE_DOES_NOT_EXIST).</summary>
    public bool ApiServiceUninstalled { get; set; }
    /// <summary>PID listening on the target Firebird port, when it is a local Firebird service; picks the right instance.</summary>
    public int? FirebirdServerPid { get; set; }
    /// <summary>True when local Firebird LISTEN rows are known and none is on the target port: no local instance serves it.</summary>
    public bool LocalFirebirdListensElsewhere { get; set; }
    /// <summary>Limits a collector hit (e.g. event cap reached); shown under "could not check".</summary>
    public List<string> CollectorNotes { get; set; } = new();

    /// <summary>Local Firebird facts (service state, start time) describe the database server only when it is known to be local.</summary>
    public bool LocalFirebirdIsTheServer => FirebirdIsLocal.Is(l => l) && FirebirdTarget != FirebirdTargetSource.DefaultLocal;

    /// <summary>
    /// Start time of the Firebird instance serving the target port: the only running instance, or with several the one
    /// whose PID listens on the port. Unknown (null) when that cannot be determined.
    /// </summary>
    public DateTimeOffset? FirebirdStartTime
    {
        get
        {
            if (!FirebirdServices.Known) return null;
            var running = FirebirdServices.Value!.Where(s => s.State == ServiceRunState.Running).ToList();
            if (FirebirdServerPid is { } pid) return running.FirstOrDefault(s => s.Pid == pid)?.StartTime;
            if (LocalFirebirdListensElsewhere) return null;
            return running.Count == 1 ? running[0].StartTime : null;
        }
    }

    public DateTimeOffset? SqlaccStartTime =>
        Sqlacc.Known && Sqlacc.Value!.Count > 0 ? Sqlacc.Value.Where(p => p.StartTime is not null).Select(p => p.StartTime).Min() : null;
}

public enum FirebirdTargetSource { None, Setting, ObservedConnection, RememberedConnection, DefaultLocal }

public enum ApiOutcome { Success, ConnectionError, LoginError, OtherError }

/// <summary>One API response, reduced to allowlisted fields.</summary>
/// <param name="Path">Values stripped; null when the request could not be paired unambiguously.</param>
/// <param name="Error">Scrubbed message, only for 4xx/5xx.</param>
/// <param name="IsDataQuery">True when the response belongs to a data endpoint (not app/history/hub). For an unpaired
/// response it is true only when every request it could belong to was a data endpoint.</param>
public sealed record ApiEvent(DateTimeOffset Time, string? Method, string? Path, int Status, ApiOutcome Outcome, string? Error, bool IsDataQuery)
{
    public static bool IsDataPath(string path) => path.StartsWith("/api/", StringComparison.Ordinal)
        && !path.StartsWith("/api/app", StringComparison.Ordinal) && !path.StartsWith("/api/history", StringComparison.Ordinal);
}
