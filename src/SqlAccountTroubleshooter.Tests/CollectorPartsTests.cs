using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using SqlAccountTroubleshooter.Core;
using Xunit;

namespace SqlAccountTroubleshooter.Tests;

public class CollectorPartsTests
{
    [Fact]
    public async Task Handshake_sends_no_credentials_and_reads_firebird_answer()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        byte[]? received = null;
        var server = Task.Run(async () =>
        {
            using var c = await listener.AcceptTcpClientAsync();
            var s = c.GetStream();
            var buf = new byte[48];
            var n = 0;
            while (n < buf.Length) n += await s.ReadAsync(buf.AsMemory(n));
            received = buf;
            var reply = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(reply, 4); // op_reject still proves Firebird answers
            await s.WriteAsync(reply);
        });
        var result = await FirebirdHandshake.TryAsync("127.0.0.1", port, TimeSpan.FromSeconds(5));
        await server;
        Assert.True(result.Known && result.Value);
        Assert.Equal(1, BinaryPrimitives.ReadInt32BigEndian(received!));                  // op_connect
        Assert.Equal(0, BinaryPrimitives.ReadInt32BigEndian(received.AsSpan(16)));        // empty database name
        Assert.Equal(0, BinaryPrimitives.ReadInt32BigEndian(received.AsSpan(24)));        // empty user identification
    }

    [Fact]
    public async Task Handshake_to_a_closed_port_is_known_false()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        var r = await FirebirdHandshake.TryAsync("127.0.0.1", port, TimeSpan.FromSeconds(3));
        Assert.True(r.Known);
        Assert.False(r.Value);
    }

    [Fact]
    public void Event_xml_keeps_only_known_kinds_and_matched_services()
    {
        static string Hex(string s) => Convert.ToHexString(Encoding.Unicode.GetBytes(s));
        var xml =
            "<Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><Provider Name='Service Control Manager'/><EventID>7036</EventID><TimeCreated SystemTime='2026-03-10T00:57:00.000Z'/></System>" +
            $"<EventData><Data Name='param1'>Firebird Server - DefaultInstance</Data><Data Name='param2'>stopped</Data><Binary>{Hex("FirebirdServerDefaultInstance/1")}</Binary></EventData></Event>" +
            "<Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><Provider Name='Service Control Manager'/><EventID>7036</EventID><TimeCreated SystemTime='2026-03-10T00:57:01.000Z'/></System>" +
            $"<EventData><Data Name='param1'>Some Other Service</Data><Data Name='param2'>running</Data><Binary>{Hex("OtherSvc/4")}</Binary></EventData></Event>" +
            "<Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><Provider Name='Microsoft-Windows-Kernel-Power'/><EventID>42</EventID><TimeCreated SystemTime='2026-03-10T00:40:00.000Z'/></System><EventData><Data Name='Reason'>7</Data></EventData></Event>" +
            "<Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><Provider Name='Application Error'/><EventID>1000</EventID><TimeCreated SystemTime='2026-03-10T00:41:00.000Z'/></System><EventData><Data>SQLACC.exe</Data><Data>5.0</Data></EventData></Event>";
        var events = EventXmlParser.Parse(xml, new HashSet<string> { "FirebirdServerDefaultInstance" }, new HashSet<string>(), "SQLACC.exe");
        Assert.Equal(new[] { HostEventKind.HostSlept, HostEventKind.SqlaccCrashed, HostEventKind.FirebirdServiceStopped }, events.Select(e => e.Kind));
        Assert.Equal(new DateTimeOffset(2026, 3, 10, 0, 40, 0, TimeSpan.Zero), events[0].Time);
    }

    [Fact]
    public void Firebird_log_keeps_operation_and_drops_hosts_addresses_and_users()
    {
        var entries = FirebirdLogParser.Parse(new[]
        {
            "SOMEHOST\tTue Mar 10 08:57:01 2026",
            "\tINET/inet_error: read errno = 10054, client host = somehost, address = 192.0.2.1/49812, user = someone",
            "",
            "SOMEHOST\tTue Mar 10 07:00:00 2026",
            "\tGuardian starting: C:\\Program Files\\Firebird\\firebird.exe",
        }, new DateTimeOffset(2026, 3, 10, 8, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 3, 10, 8, 0, 0))));
        var e = Assert.Single(entries);
        Assert.Equal("network-error", e.Category);
        Assert.Equal("INET/inet_error: read errno = 10054", e.ScrubbedText);
    }

    [Fact]
    public void Cli_configuration_gives_deployment_port_and_service()
    {
        var install = ApiInstall.FromCliConfig("{\"PORT\":5300,\"APP_NAME\":\"SqlAccountRestAPI\",\"APP_DIR\":\"C:\\\\apps\\\\api\",\"DEPLOYMENT_METHOD\":\"WindowsService\"}");
        Assert.Equal(("WindowsService", 5300, "SqlAccountRestAPI", @"C:\apps\api"), (install!.Deployment, install.Port, install.ServiceName, install.InstallDir));
        Assert.Equal(Settings.DefaultApiPort, ApiInstall.FromCliConfig("{}")!.Port);
    }
}
