using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SqlAccountTroubleshooter.Core;

/// <summary>
/// Line-by-line parser for the API's Serilog file output. It keeps only allowlisted fields:
/// time, method, stripped path, status and a scrubbed 4xx/5xx errorMessage. Request bodies, query
/// strings and response bodies are never stored.
/// </summary>
public sealed partial class ApiLogParser
{
    // Paths the API middleware never writes a response for (RequestResponseLoggingMiddleware.ignoredSegments).
    private static readonly string[] NoResponsePaths = { "/api/history/log-detail", "/api/history/download", "/dashboard" };
    private static readonly TimeSpan PendingExpiry = TimeSpan.FromMinutes(10);

    private enum Expect { None, Method, Path, Status, ResponseBody }

    private readonly List<(DateTimeOffset Time, string Method, string Path)> _pending = new();
    private readonly List<ApiEvent> _events = new();
    private Expect _expect = Expect.None;
    private DateTimeOffset _entryTime;
    private string? _method;
    private int _status;
    private DateTimeOffset? _lastHeader;
    private DateTime? _fileHour;

    public int RequestCount { get; private set; }
    public int RejectedHeaderCount { get; private set; }

    /// <summary>The clock hour encoded in the current file name; header lines far outside it are treated as body text.</summary>
    public void SetFileHour(DateTime? hour) => _fileHour = hour;

    public IReadOnlyList<ApiEvent> TakeEvents()
    {
        var copy = _events.ToList();
        _events.Clear();
        return copy;
    }

    public void Feed(string line)
    {
        var m = HeaderLine().Match(line);
        if (m.Success && TryAcceptHeader(m.Groups[1].Value, out var time))
        {
            _entryTime = time;
            var message = m.Groups[3].Value;
            _expect = message.StartsWith("HTTP Request Information:", StringComparison.Ordinal) ? Expect.Method
                : message.StartsWith("HTTP Response Information:", StringComparison.Ordinal) ? Expect.Status
                : Expect.None;
            return;
        }

        switch (_expect)
        {
            case Expect.Method:
                _method = line.StartsWith("Method: ", StringComparison.Ordinal) ? SafeMethod(line[8..]) : null;
                _expect = _method is null ? Expect.None : Expect.Path;
                break;
            case Expect.Path:
                _expect = Expect.None; // Query and Body lines are skipped by design.
                if (!line.StartsWith("Path: ", StringComparison.Ordinal)) break;
                var rawPath = line[6..].Trim();
                RequestCount++;
                if (NoResponsePaths.Any(p => rawPath.StartsWith(p, StringComparison.OrdinalIgnoreCase))) break;
                _pending.RemoveAll(p => _entryTime - p.Time > PendingExpiry);
                _pending.Add((_entryTime, _method!, Scrubber.StripPath(rawPath)));
                break;
            case Expect.Status:
                _expect = Expect.None;
                if (line.StartsWith("Status Code: ", StringComparison.Ordinal) &&
                    int.TryParse(line.AsSpan(13).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out _status) &&
                    _status is >= 100 and < 600)
                    _expect = Expect.ResponseBody;
                break;
            case Expect.ResponseBody:
                _expect = Expect.None;
                if (!line.StartsWith("Response Body:", StringComparison.Ordinal)) break;
                EmitResponse(_status >= 400 ? ExtractErrorMessage(line[14..]) : null);
                break;
        }
    }

    private void EmitResponse(string? rawError)
    {
        _pending.RemoveAll(p => _entryTime - p.Time > PendingExpiry);
        string? method = null, path = null;
        bool isData;
        if (_pending.Count == 1)
        {
            (_, method, path) = _pending[0];
            isData = ApiEvent.IsDataPath(path);
            _pending.Clear();
        }
        else
        {
            // Concurrent requests: the log has no correlation id, so do not pretend to know which one this is.
            isData = _pending.Count > 0 && _pending.All(p => ApiEvent.IsDataPath(p.Path));
            if (_pending.Count > 0) _pending.RemoveAt(0);
        }

        var outcome = _status < 400 ? ApiOutcome.Success : Scrubber.ClassifyError(rawError);
        _events.Add(new ApiEvent(_entryTime, method, path, _status, outcome, _status >= 400 ? Scrubber.Scrub(rawError, _status) : null, isData));
    }

    private bool TryAcceptHeader(string stamp, out DateTimeOffset time)
    {
        if (!DateTimeOffset.TryParseExact(stamp, "yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out time))
            return false;
        // A line inside a body that only looks like a log line is rejected when it is outside the file's hour
        // or jumps backwards in time. A forged line with a plausible time can still pass; it can only add
        // allowlisted fields, never leak body text.
        var forged = (_fileHour is { } h && (time.DateTime < h.AddMinutes(-5) || time.DateTime > h.AddMinutes(65)))
                     || (_lastHeader is { } last && time < last.AddSeconds(-5));
        if (forged) { RejectedHeaderCount++; return false; }
        _lastHeader = time;
        return true;
    }

    private static string? SafeMethod(string s)
    {
        s = s.Trim().ToUpperInvariant();
        return s is "GET" or "POST" or "PUT" or "DELETE" or "PATCH" or "HEAD" or "OPTIONS" ? s : null;
    }

    private static string? ExtractErrorMessage(string body)
    {
        body = body.Trim();
        if (body.Length == 0 || body.Length > 65536 || body[0] != '{') return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("errorMessage", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    [GeneratedRegex(@"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} [+-]\d{2}:\d{2}) \[(VRB|DBG|INF|WRN|ERR|FTL)\] (.*)$")]
    private static partial Regex HeaderLine();
}

/// <summary>Reads log&lt;yyyyMMddHH&gt;.txt files, while the API is writing them, and follows hourly rolling.</summary>
public sealed partial class ApiLogReader
{
    private readonly ApiLogParser _parser = new();
    private readonly string _directory;
    private string? _currentFile;
    private long _position;
    private readonly StringBuilder _partial = new();

    public ApiLogReader(string directory) => _directory = directory;

    public string Directory => _directory;
    public string? CurrentFile => _currentFile;
    public long Position => _position;

    /// <summary>Resumes after a restart at a saved position; falls back to the end of the newest file.</summary>
    public void Restore(string? file, long position)
    {
        if (file is not null && File.Exists(file) && string.Equals(System.IO.Path.GetDirectoryName(file), _directory, StringComparison.OrdinalIgnoreCase))
        { _currentFile = file; _position = position; }
        else SeekToEnd();
    }
    public ApiLogParser Parser => _parser;

    public static IReadOnlyList<(string Path, DateTime Hour)> ListLogFiles(string directory)
    {
        if (!System.IO.Directory.Exists(directory)) return Array.Empty<(string, DateTime)>();
        return System.IO.Directory.EnumerateFiles(directory, "log*.txt")
            .Select(p => (Path: p, M: LogFileName().Match(System.IO.Path.GetFileName(p))))
            .Where(x => x.M.Success)
            .Select(x => (x.Path, Hour: DateTime.ParseExact(x.M.Groups[1].Value, "yyyyMMddHH", CultureInfo.InvariantCulture), Seq: x.M.Groups[2].Value))
            .OrderBy(x => x.Hour).ThenBy(x => x.Seq)
            .Select(x => (x.Path, x.Hour)).ToList();
    }

    /// <summary>One-off read of every file whose hour is at or after <paramref name="sinceLocal"/>.</summary>
    public IReadOnlyList<ApiEvent> ReadAll(DateTime sinceLocal)
    {
        foreach (var (path, hour) in ListLogFiles(_directory).Where(f => f.Hour >= sinceLocal.Date.AddHours(sinceLocal.Hour)))
        {
            _currentFile = path; _position = 0; _partial.Clear();
            ReadNew(path, hour, flushPartial: true);
        }
        return _parser.TakeEvents();
    }

    /// <summary>
    /// For a failure already present at the window start: reads older hourly files, newest first and one at a time,
    /// until one holds a successful data query (or <paramref name="maxFiles"/> files were read). Returns the events
    /// of the files read, oldest first, and the time of the first readable entry.
    /// </summary>
    public static (List<ApiEvent> Events, DateTimeOffset? FirstReadable) ReadBackUntilSuccess(string directory, DateTime beforeHourLocal, int maxFiles = 48)
    {
        var older = ListLogFiles(directory).Where(f => f.Hour < beforeHourLocal).Reverse().Take(maxFiles).ToList();
        var chunks = new List<IReadOnlyList<ApiEvent>>();
        foreach (var (path, hour) in older)
        {
            var reader = new ApiLogReader(directory) { _currentFile = path };
            reader.ReadNew(path, hour, flushPartial: true);
            var events = reader._parser.TakeEvents();
            chunks.Add(events);
            if (events.Any(e => e.Outcome == ApiOutcome.Success && e.IsDataQuery)) break;
        }
        chunks.Reverse();
        var all = chunks.SelectMany(c => c).ToList();
        return (all, all.FirstOrDefault()?.Time);
    }

    /// <summary>Starts tailing at the end of the newest file, so only new lines are read.</summary>
    public void SeekToEnd()
    {
        var last = ListLogFiles(_directory).LastOrDefault();
        if (last.Path is null) return;
        _currentFile = last.Path;
        try { _position = new FileInfo(last.Path).Length; } catch (IOException) { _position = 0; }
    }

    /// <summary>Reads lines added since the last call, including any newer hourly files.</summary>
    public IReadOnlyList<ApiEvent> Poll()
    {
        var files = ListLogFiles(_directory);
        var idx = _currentFile is null ? -1 : files.ToList().FindIndex(f => string.Equals(f.Path, _currentFile, StringComparison.OrdinalIgnoreCase));
        if (_currentFile is not null && idx < 0)
        {
            // Current file was removed by retention: continue with files newer than it.
            var currentHour = HourOf(_currentFile);
            files = files.Where(f => f.Hour > currentHour).ToList();
            idx = -1; _currentFile = null;
        }
        if (idx >= 0) ReadNew(files[idx].Path, files[idx].Hour, flushPartial: false);
        foreach (var f in files.Skip(idx + 1))
        {
            FlushPartial();
            _currentFile = f.Path; _position = 0;
            ReadNew(f.Path, f.Hour, flushPartial: false);
        }
        return _parser.TakeEvents();
    }

    private void ReadNew(string path, DateTime hour, bool flushPartial)
    {
        _parser.SetFileHour(hour);
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length < _position) { _position = 0; _partial.Clear(); } // truncated or replaced
            fs.Seek(_position, SeekOrigin.Begin);
            using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 65536, leaveOpen: true);
            var buf = new char[65536];
            int n;
            while ((n = reader.Read(buf, 0, buf.Length)) > 0)
            {
                var start = 0;
                for (var i = 0; i < n; i++)
                {
                    if (buf[i] != '\n') continue;
                    _partial.Append(buf, start, i - start);
                    FeedLine();
                    start = i + 1;
                }
                // Guard memory on huge single-line bodies: only the head of a line can matter.
                if (_partial.Length < 1 << 20) _partial.Append(buf, start, Math.Min(n - start, (1 << 20) - _partial.Length));
            }
            _position = fs.Position;
        }
        catch (FileNotFoundException) { }
        catch (IOException) { }
        if (flushPartial) FlushPartial();
    }

    private void FlushPartial()
    {
        if (_partial.Length > 0) FeedLine();
    }

    private void FeedLine()
    {
        var line = _partial.ToString().TrimEnd('\r');
        _partial.Clear();
        _parser.Feed(line);
    }

    private static DateTime HourOf(string path)
    {
        var m = LogFileName().Match(System.IO.Path.GetFileName(path));
        return m.Success ? DateTime.ParseExact(m.Groups[1].Value, "yyyyMMddHH", CultureInfo.InvariantCulture) : DateTime.MinValue;
    }

    [GeneratedRegex(@"^log(\d{10})(_\d{3})?\.txt$", RegexOptions.IgnoreCase)]
    private static partial Regex LogFileName();
}
