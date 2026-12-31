using System.Globalization;
using SqlAccountTroubleshooter.Core;
using SqlAccountTroubleshooter.Watch;

namespace SqlAccountTroubleshooter.Tests;

/// <summary>Synthetic data only. No real customer, host or user appears anywhere in the tests.</summary>
internal static class Fx
{
    public static readonly TimeSpan Offset = TimeSpan.FromHours(8);
    public static DateTimeOffset At(int h, int m, int s = 0) => new(2026, 3, 10, h, m, s, Offset);

    public const string ConnError = "Error writing data to the connection.";
    public const string LoginError = "The login information in the credentials file is invalid or outdated. Please log in again to refresh your credentials.";

    public static ApiEvent Ok(DateTimeOffset t, string path = "/api/sales-invoices") => new(t, "POST", path, 200, ApiOutcome.Success, null, true);
    public static ApiEvent Conn(DateTimeOffset t) => new(t, "POST", "/api/sales-invoices", 400, ApiOutcome.ConnectionError, Scrubber.Scrub(ConnError, 400), true);
    public static ApiEvent Login(DateTimeOffset t) => new(t, "GET", "/api/customers", 400, ApiOutcome.LoginError, Scrubber.Scrub(LoginError, 400), true);
    public static ApiEvent Other(DateTimeOffset t) => new(t, "POST", "/api/customers", 400, ApiOutcome.OtherError, "OTHER_ERROR (HTTP 400)", true);

    /// <summary>A fully known healthy snapshot: SQLACC since 07:30, local Firebird since 07:00 with an established connection.</summary>
    public static Snapshot Healthy(DateTimeOffset now, int sqlaccPid = 1111) => new()
    {
        Time = now,
        Tunnel = Fact<ServiceRunState>.Of(ServiceRunState.Running),
        ApiDeployment = Fact<string>.Of("WindowsService"),
        ApiProcessRunning = Fact<bool>.Of(true),
        ApiPid = Fact<int>.Of(500),
        ApiResponds = Fact<bool>.Of(true),
        ComRegistered = Fact<bool>.Of(true),
        Sqlacc = Fact<List<ProcessInfo>>.Of(new() { new(sqlaccPid, At(7, 30), true) }),
        SqlaccTcp = Fact<List<TcpConnection>>.Of(new() { new(sqlaccPid, "127.0.0.1", 50000, "127.0.0.1", 3050, "ESTABLISHED") }),
        FirebirdServices = Fact<List<FirebirdServiceInfo>>.Of(new() { new("FirebirdServerDefaultInstance", ServiceRunState.Running, 900, At(7, 0), @"C:\fb") }),
        FirebirdPort = 3050,
        FirebirdTarget = FirebirdTargetSource.ObservedConnection,
        ApiPortFromEvidence = true,
        FirebirdIsLocal = Fact<bool>.Of(true),
        FirebirdAnswers = Fact<bool>.Of(true),
        BootTime = Fact<DateTimeOffset>.Of(At(6, 55)),
        Disks = Fact<List<DiskInfo>>.Of(new() { new("C:", 50L << 30, 200L << 30) }),
        MemoryAvailablePercent = Fact<double>.Of(40),
        Events = Fact<List<HostEvent>>.Of(new()),
        FirebirdLog = Fact<List<FirebirdLogEntry>>.Of(new()),
    };

    public static string Stamp(DateTimeOffset t) => t.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture);

    public static string Request(DateTimeOffset t, string method, string path, string query = "", string body = "") =>
        $"{Stamp(t)} [INF] HTTP Request Information:\nMethod: {method}\nPath: {path}\nQuery: {query}\nBody: {body}\n\n";

    public static string Response(DateTimeOffset t, int status, string body) =>
        $"{Stamp(t)} [INF] HTTP Response Information:\nStatus Code: {status}\nResponse Body: {body}\n\n";

    public static string ErrorBody(string message) => System.Text.Json.JsonSerializer.Serialize(new { errorMessage = message });

    public static string LogFileName(DateTimeOffset t) => $"log{t:yyyyMMddHH}.txt";

    public static string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "sqlts-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    public static Sample SampleAt(DateTimeOffset t, int sqlaccPid = 1111, bool apiRunning = true, int established = 1, bool fbRunning = true) =>
        new(t, apiRunning, 500, new() { sqlaccPid }, established, fbRunning, 900, At(7, 0), 40);
}

internal sealed class MemoryStore : IIncidentStore
{
    public Dictionary<string, string> Saved { get; } = new();
    public int SaveCount { get; private set; }
    public void Save(Incident incident)
    {
        SaveCount++;
        Saved[incident.Id] = System.Text.Json.JsonSerializer.Serialize(incident, Report.ReportBuilder.Json);
    }
    public List<Incident> LoadUnfinished(DateTimeOffset now) => new();
}
