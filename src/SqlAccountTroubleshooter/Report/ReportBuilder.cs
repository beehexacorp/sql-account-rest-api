using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SqlAccountTroubleshooter.Core;
using SqlAccountTroubleshooter.Watch;

namespace SqlAccountTroubleshooter.Report;

/// <summary>Everything a report shows. All of it is already allowlisted data.</summary>
public sealed class CheckResult
{
    public DateTimeOffset GeneratedAt { get; init; }
    public string ToolVersion { get; init; } = "";
    public required Snapshot Snapshot { get; init; }
    public required Diagnosis Diagnosis { get; init; }
    public bool ApiLogFound { get; init; }
    public DateTimeOffset WindowStart { get; init; }
    public List<ApiEvent> ApiEvents { get; init; } = new();
    public List<Incident> Incidents { get; init; } = new();
    public List<string> Warnings { get; init; } = new();
}

public static class ReportBuilder
{
    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private sealed record Text(string Vi, string En);

    private static readonly Dictionary<DiagnosisCode, (Text What, Text Action)> Codes = new()
    {
        [DiagnosisCode.HEALTHY] = (new("API đang trả lời truy vấn bình thường.", "The API is answering queries normally."),
            new("Không cần làm gì.", "Nothing to do.")),
        [DiagnosisCode.TUNNEL_DOWN] = (new("Tunnel (cloudflared) đã cài nhưng không chạy, nên bên ngoài không gọi được API.", "The tunnel (cloudflared) is installed but not running, so the API cannot be reached from outside."),
            new("Khởi động lại service cloudflared.", "Start the cloudflared service.")),
        [DiagnosisCode.API_PROCESS_DOWN] = (new("Tiến trình API không chạy.", "The API process is not running."),
            new("Khởi động lại service, app pool hoặc ứng dụng API.", "Start the API service, app pool or application.")),
        [DiagnosisCode.API_NOT_RESPONDING] = (new("API đang chạy nhưng không trả lời.", "The API runs but does not answer."),
            new("Khởi động lại API; nếu lặp lại, gửi file export cho bộ phận hỗ trợ.", "Restart the API; if it repeats, send the export file to support.")),
        [DiagnosisCode.COM_NOT_REGISTERED] = (new("SQL Account (SQLAcc.BizApp) chưa được đăng ký trên máy.", "SQL Account (SQLAcc.BizApp) is not registered on this machine."),
            new("Cài lại hoặc sửa cài đặt SQL Account.", "Reinstall or repair SQL Account.")),
        [DiagnosisCode.SQLACC_NOT_RUNNING] = (new("API báo lỗi kết nối nhưng không có tiến trình SQLACC nào chạy.", "The API reports connection errors but no SQLACC process is running."),
            new("Gửi lại một request; nếu vẫn lỗi, khởi động lại API.", "Send one request again; if it still fails, restart the API.")),
        [DiagnosisCode.SQLACC_HUNG] = (new("Tiến trình SQLACC không phản hồi.", "The SQLACC process is not responding."),
            new("Đóng SQLACC đang treo rồi khởi động lại API.", "Close the hung SQLACC and restart the API.")),
        [DiagnosisCode.LOGIN_INVALID] = (new("SQL Account từ chối đăng nhập của API.", "SQL Account rejects the API's login."),
            new("Đăng nhập lại trong dashboard của API để cập nhật thông tin đăng nhập.", "Log in again from the API dashboard to refresh the credentials.")),
        [DiagnosisCode.DB_SESSION_STALE] = (new("SQLACC đang giữ kết nối database đã chết, API dùng lại kết nối đó nên mọi truy vấn đều lỗi.", "SQLACC holds a dead database connection and the API keeps reusing it, so every query fails."),
            new("Khởi động lại API (để SQLACC mở kết nối mới). Sau đó tìm lý do Firebird khởi động lại hoặc mạng bị ngắt.", "Restart the API (so SQLACC opens a new connection). Then find why Firebird restarted or the network dropped.")),
        [DiagnosisCode.FIREBIRD_DOWN] = (new("Database Firebird không trả lời: chính database đang hỏng.", "The Firebird database server does not answer: the database itself is down."),
            new("Khởi động service Firebird trên máy chủ database, rồi xem firebird.log.", "Start the Firebird service on the database machine, then look at firebird.log.")),
        [DiagnosisCode.FIREBIRD_PORT_UNREACHABLE] = (new("Không tới được cổng Firebird.", "The Firebird port cannot be reached."),
            new("Kiểm tra firewall, mạng và cổng Firebird (mặc định 3050).", "Check the firewall, network and Firebird port (default 3050).")),
        [DiagnosisCode.REQUEST_ERROR_ONLY] = (new("Chỉ vài request lỗi; các request khác vẫn chạy.", "Only some requests fail; others still work."),
            new("Xem nội dung request bị lỗi ở hệ thống gọi API.", "Look at the failing requests in the calling system.")),
        [DiagnosisCode.NO_TRAFFIC] = (new("Không có request nào trong khoảng thời gian kiểm tra, nên không thể nói API khỏe.", "There were no requests in the checked period, so the API cannot be called healthy."),
            new("Gửi một request thật rồi kiểm tra lại, hoặc cài chế độ theo dõi.", "Send a real request and check again, or install the watch service.")),
        [DiagnosisCode.UNKNOWN] = (new("Chưa đủ dữ liệu để kết luận.", "Not enough data to reach a conclusion."),
            new("Chạy lại bằng quyền Administrator, hoặc cài chế độ theo dõi rồi gửi file export.", "Run again as Administrator, or install the watch service and send the export file.")),
    };

    private static readonly Dictionary<TriggerCode, Text> Triggers = new()
    {
        [TriggerCode.FIREBIRD_RESTARTED] = new("Firebird đã khởi động lại", "Firebird restarted"),
        [TriggerCode.HOST_REBOOTED] = new("Máy đã khởi động lại", "The machine rebooted"),
        [TriggerCode.HOST_SLEPT] = new("Máy đã ngủ (sleep)", "The machine slept"),
        [TriggerCode.WINDOWS_UPDATE] = new("Windows Update đã cài bản cập nhật", "Windows Update installed an update"),
        [TriggerCode.APP_POOL_RECYCLED] = new("IIS đã recycle app pool", "IIS recycled the app pool"),
        [TriggerCode.DISK_FULL] = new("Ổ đĩa gần đầy", "A disk is nearly full"),
        [TriggerCode.MEMORY_LOW] = new("Thiếu bộ nhớ", "Memory is low"),
        [TriggerCode.TRIGGER_UNKNOWN] = new("Chưa rõ nguyên nhân kích hoạt", "Trigger unknown"),
    };

    private static Text ConfidenceText(Confidence c) => c switch
    {
        Confidence.Confirmed => new("xác nhận", "confirmed"),
        Confidence.Likely => new("có khả năng", "likely"),
        _ => new("chưa rõ", "unclear"),
    };

    /// <summary>The first line of the report: one plain sentence, Vietnamese then English.</summary>
    public static string Verdict(Diagnosis d)
    {
        var (what, _) = Codes[d.Primary.Code];
        var c = ConfidenceText(d.Primary.Confidence);
        return $"{what.Vi.TrimEnd('.')} ({c.Vi}). / {what.En.TrimEnd('.')} ({c.En}).";
    }

    private static string E(string? s) => WebUtility.HtmlEncode(s ?? "");
    private static string T(DateTimeOffset? t) => t is null ? "—" : Rules.Fmt(t.Value);

    public static string Html(CheckResult r)
    {
        var d = r.Diagnosis;
        var (what, action) = Codes[d.Primary.Code];
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html lang=\"vi\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">");
        sb.Append("<title>SQL Account API troubleshooter</title><style>");
        sb.Append("body{font-family:Segoe UI,Arial,sans-serif;max-width:960px;margin:24px auto;padding:0 16px;color:#1a1a1a;background:#fff;line-height:1.45}");
        sb.Append("h1{font-size:1.35rem;margin:0 0 8px}h2{font-size:1.1rem;margin-top:28px;border-bottom:1px solid #ddd;padding-bottom:4px}");
        sb.Append(".verdict{padding:14px 16px;border-radius:8px;border-left:6px solid #888;background:#f5f5f5}.bad{border-color:#c62828;background:#fdecea}.ok{border-color:#2e7d32;background:#edf7ed}.warn{border-color:#ed6c02;background:#fff4e5}");
        sb.Append("table{border-collapse:collapse;width:100%;font-size:.92rem}td,th{border:1px solid #ddd;padding:4px 8px;text-align:left;vertical-align:top}th{background:#fafafa}.muted{color:#666;font-size:.88rem}code{background:#f2f2f2;padding:0 4px}");
        sb.Append("</style></head><body>");

        var cls = d.Primary.Code switch
        {
            DiagnosisCode.HEALTHY => "ok",
            DiagnosisCode.NO_TRAFFIC or DiagnosisCode.UNKNOWN or DiagnosisCode.REQUEST_ERROR_ONLY or DiagnosisCode.TUNNEL_DOWN => "warn",
            _ => "bad",
        };
        sb.Append($"<div class=\"verdict {cls}\"><h1>{E(Verdict(d))}</h1>");
        sb.Append($"<div>Mã / Code: <code>{E(d.Primary.Code.ToString())}</code> · Tầng / Layer: <b>{E(d.Primary.Layer)}</b></div>");
        sb.Append($"<div><b>Nên làm / What to do:</b> {E(action.Vi)} / {E(action.En)}</div></div>");

        sb.Append("<h2>Thời gian / Times</h2><table>");
        Row(sb, "Tạo báo cáo / Generated", T(r.GeneratedAt));
        Row(sb, "Khoảng kiểm tra / Window", $"{T(r.WindowStart)} → {T(r.GeneratedAt)}");
        Row(sb, "Bắt đầu lỗi / Failure start", d.FailureStartIsLowerBound ? $"trước / before {T(d.FailureStart)}" : T(d.FailureStart));
        Row(sb, "Kết thúc / End", d.FailureStart is null ? "—" : d.FailureEnd is null ? "đang lỗi / still failing" : T(d.FailureEnd));
        Row(sb, "Truy vấn thành công gần nhất / Last successful query", T(d.LastSuccess));
        Row(sb, "Số phản hồi API trong khoảng / API responses in window", d.ResponsesInWindow.ToString());
        sb.Append("</table>");

        sb.Append("<h2>Bằng chứng / Evidence</h2><ul>");
        foreach (var e in d.Primary.Evidence) sb.Append($"<li>{E(e)}</li>");
        sb.Append("</ul>");
        if (d.Triggers.Count > 0)
        {
            sb.Append("<h2>Nguyên nhân kích hoạt / Trigger</h2><ul>");
            foreach (var t in d.Triggers)
                sb.Append($"<li><code>{E(t.Code.ToString())}</code> {E(Triggers[t.Code].Vi)} / {E(Triggers[t.Code].En)} ({E(ConfidenceText(t.Confidence).En)}): {E(t.Evidence)}</li>");
            sb.Append("</ul>");
        }
        if (d.Others.Count > 0)
        {
            sb.Append("<h2>Phát hiện khác / Other findings</h2><ul>");
            foreach (var f in d.Others) sb.Append($"<li><code>{E(f.Code.ToString())}</code> {E(Codes[f.Code].What.En)} {E(string.Join("; ", f.Evidence))}</li>");
            sb.Append("</ul>");
        }

        sb.Append("<h2>Các tầng / Layers</h2><table><tr><th>Tầng / Layer</th><th>Kết quả / Result</th></tr>");
        var s = r.Snapshot;
        Row(sb, "Tunnel", F(s.Tunnel, v => v.ToString()));
        Row(sb, "API (kiểu cài / deployment)", F(s.ApiDeployment, v => v));
        Row(sb, "API (tiến trình / process)", F(s.ApiProcessRunning, v => v ? "running" : "NOT running"));
        Row(sb, "API (GET /swagger)", F(s.ApiResponds, v => v ? "answers" : "NO answer"));
        Row(sb, "COM SQLAcc.BizApp", F(s.ComRegistered, v => v ? "registered (object not created)" : "NOT registered"));
        Row(sb, "SQLACC", F(s.Sqlacc, v => v.Count == 0 ? "not running" : string.Join(", ", v.Select(p => $"PID {p.Pid} started {T(p.StartTime)}{(p.Responding == false ? " NOT responding" : "")}"))));
        if (s.IsEmbedded)
        {
            const string na = "không áp dụng / not applicable: database chạy bên trong SQL Account / the database runs inside SQL Account (embedded Firebird)";
            Row(sb, "Firebird", na);
        }
        else
        {
            Row(sb, "Firebird location", F(s.FirebirdEmbedded, v => v ? "embedded" : "server (client/server)"));
            Row(sb, "SQLACC → Firebird TCP", F(s.SqlaccTcp, v => v.Count == 0 ? "no TCP connection" : string.Join(", ", v.Select(c => $"PID {c.OwnerPid} → port {c.RemotePort} {c.State}"))));
            Row(sb, "Firebird service", F(s.FirebirdServices, v => v.Count == 0 ? "no Firebird service on this machine" : string.Join(", ", v.Select(f => $"{f.Label}: {f.State}{(f.StartTime is null ? "" : " since " + T(f.StartTime))}"))));
            Row(sb, $"Firebird answers (port {s.FirebirdPort})", F(s.FirebirdAnswers, v => v ? "answers (the server responds; this does not prove the database file opens)" : "NO answer"));
            Row(sb, "Database on this machine", F(s.FirebirdIsLocal, v => v ? "yes" : "no (another machine)"));
        }
        Row(sb, "Probe query (--probe-query)", F(s.ProbeQuerySucceeded, v => v ? "succeeded" : "FAILED"));
        Row(sb, "Windows boot", F(s.BootTime, v => T(v)));
        Row(sb, "Disks", F(s.Disks, v => string.Join(", ", v.Select(x => $"{x.Drive} {x.FreeBytes / (1024 * 1024 * 1024.0):0.0} GB free"))));
        Row(sb, "Memory available", F(s.MemoryAvailablePercent, v => $"{v:0.#}%"));
        sb.Append("</table>");

        sb.Append("<h2>Dòng thời gian / Timeline</h2><table><tr><th>Giờ / Time</th><th>Sự kiện / Event</th></tr>");
        foreach (var (time, text) in Timeline(r)) Row(sb, T(time), text);
        sb.Append("</table>");

        if (r.Incidents.Count > 0)
        {
            sb.Append("<h2>Sự cố đã ghi / Recorded incidents</h2><table><tr><th>Bắt đầu / Start</th><th>Mở / Opened</th><th>Đóng / Closed</th><th>Mã / Code</th><th>Lý do / Reason</th><th>Thay đổi / Changes</th></tr>");
            foreach (var i in r.Incidents.OrderByDescending(x => x.OpenedAt))
                sb.Append($"<tr><td>{E(T(i.StartedAt))}</td><td>{E(T(i.OpenedAt))}</td><td>{E(i.ClosedAt is null ? "đang mở / open" : T(i.ClosedAt))}</td><td>{E(i.Diagnosis?.Primary.Code.ToString())}</td><td>{E(i.Reason)}</td><td>{E(string.Join("; ", i.Changes.Concat(i.Notes)))}</td></tr>");
            sb.Append("</table>");
        }

        sb.Append("<h2>Không kiểm tra được / Could not check</h2><ul>");
        if (d.NotChecked.Count == 0) sb.Append("<li>—</li>");
        foreach (var n in d.NotChecked) sb.Append($"<li>{E(n)}</li>");
        foreach (var w in r.Warnings) sb.Append($"<li>{E(w)}</li>");
        sb.Append("<li>Kiểm tra thụ động chỉ thấy lỗi khi có request thật. / The passive check only sees failures when real requests arrive.</li>");
        sb.Append("</ul>");
        sb.Append($"<p class=\"muted\">SqlAccountTroubleshooter {E(r.ToolVersion)}. Chỉ đọc; không chứa body, query string, SQL, tên máy hay tên người dùng. / Read-only; contains no bodies, query strings, SQL, machine or user names.</p>");
        sb.Append("</body></html>");
        return sb.ToString();
    }

    private static IEnumerable<(DateTimeOffset, string)> Timeline(CheckResult r)
    {
        var items = new List<(DateTimeOffset, string)>();
        var s = r.Snapshot;
        if (s.BootTime.Known && s.BootTime.Value >= r.WindowStart) items.Add((s.BootTime.Value, "Windows started"));
        if (s.Sqlacc.Known) foreach (var p in s.Sqlacc.Value!.Where(p => p.StartTime >= r.WindowStart)) items.Add((p.StartTime!.Value, $"SQLACC PID {p.Pid} started"));
        if (s.FirebirdStartTime is { } fb && fb >= r.WindowStart) items.Add((fb, "Firebird process started"));
        if (s.Events.Known) foreach (var e in s.Events.Value!) items.Add((e.Time, $"{e.Kind} ({e.Source} {e.EventId})"));
        if (s.FirebirdLog.Known) foreach (var l in s.FirebirdLog.Value!) items.Add((l.Time, $"firebird.log {l.Category}: {l.ScrubbedText}"));
        // API responses: collapse runs with the same outcome to keep the table short.
        ApiEvent? runStart = null; var runCount = 0; ApiEvent? prev = null;
        foreach (var e in r.ApiEvents.Append(null))
        {
            if (e is not null && prev is not null && e.Outcome == prev.Outcome) { runCount++; prev = e; continue; }
            if (runStart is not null)
                items.Add((runStart.Time, runCount == 1 ? Describe(runStart) : $"{Describe(runStart)} … ×{runCount} until {T(prev!.Time)}"));
            runStart = e; prev = e; runCount = 1;
        }
        return items.OrderBy(i => i.Item1);

        static string Describe(ApiEvent e) =>
            $"API {e.Method ?? "?"} {e.Path ?? "(path not paired)"} → {e.Status} {e.Outcome}{(string.IsNullOrEmpty(e.Error) ? "" : ": " + e.Error)}";
    }

    private static string F<T>(Fact<T> f, Func<T, string> show) =>
        f.Known ? show(f.Value!) : $"không rõ / unknown: {f.UnknownReason}";

    private static void Row(StringBuilder sb, string k, string v) => sb.Append($"<tr><td>{E(k)}</td><td>{E(v)}</td></tr>");

    /// <summary>Zip with the report and the allowlisted data behind it. Nothing else is added.</summary>
    public static void WriteZip(CheckResult r, string zipPath)
    {
        var tmp = zipPath + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            void Add(string name, string content)
            {
                var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                using var w = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                w.Write(content);
            }
            Add("report.html", Html(r));
            Add("diagnosis.json", JsonSerializer.Serialize(new { r.GeneratedAt, r.Diagnosis, r.Snapshot, r.ApiLogFound, r.WindowStart }, Json));
            Add("api-events.json", JsonSerializer.Serialize(r.ApiEvents, Json));
            foreach (var i in r.Incidents) Add($"incidents/{i.Id}.json", JsonSerializer.Serialize(i, Json));
        }
        File.Move(tmp, zipPath, overwrite: true);
    }
}
