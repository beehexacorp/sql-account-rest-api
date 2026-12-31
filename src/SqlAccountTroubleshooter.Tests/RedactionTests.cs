using System.IO.Compression;
using System.Text;
using System.Text.Json;
using SqlAccountTroubleshooter.Core;
using SqlAccountTroubleshooter.Report;
using Xunit;

namespace SqlAccountTroubleshooter.Tests;

/// <summary>Planted fake secrets must not survive the reader, the report or the zip.</summary>
public class RedactionTests
{
    private const string Password = "Pw-PLANTED-7731";
    private const string Customer = "Planted Fictional Trading";
    private const string CustomerCode = "PLANTCUST01";
    private const string SqlText = "SELECT * FROM AR_CUSTOMER WHERE CODE";
    private const string Host = "PLANTED-HOST-01";
    private const string User = "planteduser";
    private const string TunnelToken = "eyJhIjoiUExBTlRFRC1UVU5ORUwtVE9LRU4ifQ";

    private static readonly string[] Forbidden = { Password, Customer, CustomerCode, "AR_CUSTOMER", "SELECT", Host, User, TunnelToken, "10.9.8.7" };

    private static string PlantedLog(DateTimeOffset t) =>
        Fx.Request(t, "POST", $"/api/customers/{CustomerCode}", $"?password={Password}&token={TunnelToken}",
            $"{{\"Sql\":\"{SqlText} = '{CustomerCode}'\",\"Name\":\"{Customer}\",\"Password\":\"{Password}\"}}")
        + Fx.Response(t.AddSeconds(1), 400, Fx.ErrorBody($"Customer {Customer} ({CustomerCode}) rejected by {Host}\\{User}: {SqlText} = '{CustomerCode}' token {TunnelToken}"))
        + Fx.Request(t.AddSeconds(2), "POST", "/api/biz-objects/query", "", $"{{\"Sql\":\"{SqlText}\"}}")
        + Fx.Response(t.AddSeconds(3), 400, Fx.ErrorBody($"Unable to complete network request to host \"{Host}\". Failed to establish a connection. user {User} password {Password}"))
        + Fx.Request(t.AddSeconds(4), "GET", "/api/customers")
        + Fx.Response(t.AddSeconds(5), 200, $"[{{\"CODE\":\"{CustomerCode}\",\"COMPANYNAME\":\"{Customer}\"}}]");

    [Fact]
    public void Planted_secrets_do_not_reach_reader_output_report_or_zip()
    {
        var dir = Fx.TempDir();
        try
        {
            var t = Fx.At(9, 0);
            File.WriteAllText(Path.Combine(dir, Fx.LogFileName(t)), PlantedLog(t));
            var snapshot = Fx.Healthy(Fx.At(9, 30));
            snapshot.SqlaccTcp = Fact<List<TcpConnection>>.Of(new() { new(1111, "10.9.8.6", 50000, "10.9.8.7", 3050, "ESTABLISHED") });
            snapshot.FirebirdServices = Fact<List<FirebirdServiceInfo>>.Of(new() { new($"Firebird_{Customer}", ServiceRunState.Running, 900, Fx.At(7, 0), $@"C:\Users\{User}\fb") });
            snapshot.FirebirdLog = Fact<List<FirebirdLogEntry>>.Of(FirebirdLogParser.Parse(new[]
            {
                $"{Host}\tTue Mar 10 08:58:01 2026",
                $"\tINET/inet_error: read errno = 10054, client host = {Host}, address = 10.9.8.7/49812, user = {User}",
            }, Fx.At(0, 0)));

            var settings = new Settings { DataDir = Path.Combine(dir, "data") };
            var result = Program.BuildResult(settings, null, snapshot, new[] { dir }, Fx.At(8, 0), Fx.At(9, 30));

            var readerJson = JsonSerializer.Serialize(result.ApiEvents, ReportBuilder.Json);
            var html = ReportBuilder.Html(result);
            var zipPath = Path.Combine(dir, "export.zip");
            ReportBuilder.WriteZip(result, zipPath);
            var zipText = new StringBuilder();
            using (var zip = ZipFile.OpenRead(zipPath))
                foreach (var entry in zip.Entries)
                    using (var r = new StreamReader(entry.Open())) zipText.Append(r.ReadToEnd());

            Assert.Equal(3, result.ApiEvents.Count);
            Assert.Contains("Unable to complete network request to host", readerJson);
            foreach (var secret in Forbidden)
            {
                Assert.DoesNotContain(secret, readerJson, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(secret, html, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(secret, zipText.ToString(), StringComparison.OrdinalIgnoreCase);
            }
            // No raw service ImagePath, command line or install path is ever serialised.
            Assert.DoesNotContain("ImagePath", zipText.ToString());
            Assert.DoesNotContain("CommandLine", zipText.ToString());
            Assert.DoesNotContain("InstallDir", zipText.ToString());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Report_html_encodes_text()
    {
        var snapshot = Fx.Healthy(Fx.At(9, 30));
        snapshot.ApiDeployment = Fact<string>.Unknown("<script>alert(1)</script>");
        var result = Program.BuildResult(new Settings { DataDir = Fx.TempDir() }, null, snapshot, Array.Empty<string>(), Fx.At(8, 0), Fx.At(9, 30));
        var html = ReportBuilder.Html(result);
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("&lt;script&gt;", html);
    }

    [Fact]
    public void First_line_is_a_plain_bilingual_verdict()
    {
        var d = Rules.Diagnose(new DiagnosisInput { Snapshot = Fx.Healthy(Fx.At(9, 30)), ApiLogRead = true, ApiEvents = new[] { Fx.Ok(Fx.At(9, 0)) } });
        Assert.Equal("API đang trả lời truy vấn bình thường (xác nhận). / The API is answering queries normally (confirmed).", ReportBuilder.Verdict(d));
    }
}
