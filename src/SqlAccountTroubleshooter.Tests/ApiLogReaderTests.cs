using System.Text;
using SqlAccountTroubleshooter.Core;
using Xunit;

namespace SqlAccountTroubleshooter.Tests;

public class ApiLogReaderTests
{
    private static List<ApiEvent> Parse(string text, DateTimeOffset fileHour)
    {
        var p = new ApiLogParser();
        p.SetFileHour(fileHour.DateTime.Date.AddHours(fileHour.Hour));
        foreach (var line in text.Split('\n')) p.Feed(line);
        return p.TakeEvents().ToList();
    }

    [Fact]
    public void Sequential_request_and_response_are_paired_and_classified()
    {
        var t = Fx.At(8, 58);
        var log = Fx.Request(t, "POST", "/api/biz-objects/query", "", "{\"Sql\":\"SELECT 1\"}")
                  + Fx.Response(t.AddSeconds(1), 400, Fx.ErrorBody(Fx.ConnError))
                  + Fx.Request(t.AddSeconds(5), "GET", "/api/customers/code/C-001")
                  + Fx.Response(t.AddSeconds(6), 200, "[{\"CODE\":\"C-001\"}]");
        var e = Parse(log, t);
        Assert.Equal(2, e.Count);
        Assert.Equal(("/api/biz-objects/query", ApiOutcome.ConnectionError, 400), (e[0].Path, e[0].Outcome, e[0].Status));
        Assert.Equal("Error writing data to the connection", e[0].Error);
        Assert.Equal("/api/customers/code/{v}", e[1].Path);
        Assert.True(e[1].IsDataQuery);
        Assert.Equal(Fx.Offset, e[0].Time.Offset);
    }

    [Fact]
    public void Interleaved_requests_are_not_paired()
    {
        var t = Fx.At(9, 0);
        var log = Fx.Request(t, "POST", "/api/sales-invoices") + Fx.Request(t.AddSeconds(1), "GET", "/api/app/info")
                  + Fx.Response(t.AddSeconds(2), 200, "{}") + Fx.Response(t.AddSeconds(3), 200, "{}");
        var e = Parse(log, t);
        Assert.Null(e[0].Path);
        Assert.False(e[0].IsDataQuery); // one candidate was /api/app: cannot prove the DB works
        Assert.Equal("/api/app/info", e[1].Path); // the last one is unambiguous
    }

    [Fact]
    public void Forged_log_lines_inside_a_body_do_not_create_entries()
    {
        var t = Fx.At(9, 0);
        // A text body that imitates a response header with a time outside the file's hour.
        var forgedBody = "x\n2026-03-10 03:00:00.000 +08:00 [INF] HTTP Response Information:\nStatus Code: 500\nResponse Body: {\"errorMessage\":\"Error reading data from the connection\"}";
        var log = Fx.Request(t, "POST", "/api/customers", "", forgedBody) + Fx.Response(t.AddSeconds(1), 200, "{}");
        var p = new ApiLogParser();
        p.SetFileHour(new DateTime(2026, 3, 10, 9, 0, 0));
        foreach (var line in log.Split('\n')) p.Feed(line);
        var e = p.TakeEvents();
        Assert.Single(e);
        Assert.Equal(ApiOutcome.Success, e[0].Outcome);
        Assert.Equal(1, p.RejectedHeaderCount);
    }

    [Fact]
    public void Reads_while_the_API_holds_the_file_open_and_follows_hourly_rolling()
    {
        var dir = Fx.TempDir();
        try
        {
            var t1 = Fx.At(8, 59, 50);
            var file1 = Path.Combine(dir, Fx.LogFileName(t1));
            // Serilog shared file: opened for write with read/write/delete sharing.
            using var writer = new FileStream(file1, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            void Write(FileStream fs, string s) { var b = Encoding.UTF8.GetBytes(s); fs.Write(b); fs.Flush(); }

            var reader = new ApiLogReader(dir);
            reader.SeekToEnd();
            Write(writer, Fx.Request(t1, "POST", "/api/sales-orders"));
            Write(writer, Fx.Response(t1.AddSeconds(1), 400, Fx.ErrorBody(Fx.ConnError))[..30]); // half-written line
            Assert.Empty(reader.Poll());
            Write(writer, Fx.Response(t1.AddSeconds(1), 400, Fx.ErrorBody(Fx.ConnError))[30..]);
            Assert.Single(reader.Poll());

            var t2 = Fx.At(9, 0, 5);
            File.WriteAllText(Path.Combine(dir, Fx.LogFileName(t2)), Fx.Request(t2, "POST", "/api/sales-orders") + Fx.Response(t2.AddSeconds(1), 200, "{}"));
            var next = reader.Poll();
            Assert.Single(next);
            Assert.Equal(ApiOutcome.Success, next[0].Outcome);
            Assert.EndsWith(Fx.LogFileName(t2), reader.CurrentFile);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ReadAll_only_reads_files_in_the_window()
    {
        var dir = Fx.TempDir();
        try
        {
            File.WriteAllText(Path.Combine(dir, "log2026031006.txt"), Fx.Request(Fx.At(6, 0), "GET", "/api/customers") + Fx.Response(Fx.At(6, 0, 1), 200, "[]"));
            File.WriteAllText(Path.Combine(dir, "log2026031009.txt"), Fx.Request(Fx.At(9, 0), "GET", "/api/customers") + Fx.Response(Fx.At(9, 0, 1), 200, "[]"));
            File.WriteAllText(Path.Combine(dir, "unrelated.txt"), "x");
            var events = new ApiLogReader(dir).ReadAll(new DateTime(2026, 3, 10, 8, 30, 0));
            Assert.Single(events);
        }
        finally { Directory.Delete(dir, true); }
    }
}
