using System.Globalization;
using System.Text;
using System.Xml;

namespace SqlAccountTroubleshooter.Core;

/// <summary>
/// Turns `wevtutil qe ... /f:xml` output into allowlisted HostEvents. Message text and event data are never kept:
/// data fields are read only to match a known service or program, then dropped.
/// </summary>
public static class EventXmlParser
{
    public const int MaxEvents = 500;
    public const string SystemQueryIds = "41 or EventID=42 or EventID=107 or EventID=1 or EventID=6005 or EventID=6006 or EventID=6008 or EventID=1074 or EventID=19 or EventID=5074 or EventID=5076 or EventID=5077 or EventID=5079 or EventID=5080 or EventID=5117 or EventID=5186";
    public const string ApplicationQueryIds = "1000 or EventID=1002";

    public static string BuildQuery(string ids, TimeSpan window) =>
        $"*[System[(EventID={ids}) and TimeCreated[timediff(@SystemTime) <= {(long)window.TotalMilliseconds}]]]";

    /// <summary>
    /// Service Control Manager events (7031/7034/7036) only for the given service display names, so other services'
    /// noise cannot push relevant events past the cap. Null when there is no usable name.
    /// </summary>
    public static string? BuildScmQuery(IEnumerable<string> displayNames, TimeSpan window)
    {
        var names = displayNames.Where(n => n.Length > 0 && n.IndexOfAny(new[] { '\'', '"', '<', '>', '&' }) < 0).Distinct().ToList();
        if (names.Count == 0) return null;
        var filter = string.Join(" or ", names.Select(n => $"Data[@Name='param1']='{n}'"));
        return $"*[System[Provider[@Name='Service Control Manager'] and (EventID=7031 or EventID=7034 or EventID=7036) and TimeCreated[timediff(@SystemTime) <= {(long)window.TotalMilliseconds}]]] and *[EventData[{filter}]]";
    }

    /// <summary>Number of events in wevtutil output; equal to the cap means older events were cut off.</summary>
    public static int CountEvents(string xml)
    {
        var count = 0;
        for (var i = xml.IndexOf("<Event ", StringComparison.Ordinal); i >= 0; i = xml.IndexOf("<Event ", i + 7, StringComparison.Ordinal)) count++;
        return count;
    }

    /// <param name="firebirdServices">Service key names and display names of Firebird services.</param>
    /// <param name="apiServices">Service key names and display names of the API service.</param>
    /// <param name="sqlaccExe">SQLACC executable name, e.g. SQLACC.exe.</param>
    /// <param name="apiAppPool">The API's IIS app pool, only when the API is deployed on IIS; WAS recycle events of other pools are dropped.</param>
    public static List<HostEvent> Parse(string xml, ISet<string> firebirdServices, ISet<string> apiServices, string sqlaccExe, string? apiAppPool = null)
    {
        var result = new List<HostEvent>();
        var settings = new XmlReaderSettings { ConformanceLevel = ConformanceLevel.Fragment, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        using var reader = XmlReader.Create(new StringReader(xml), settings);
        string? provider = null; int id = -1; DateTimeOffset? time = null;
        var data = new List<string>();
        string? binary = null;
        try
        {
            var more = reader.Read();
            while (more)
            {
                var advanced = false; // ReadElementContentAsString already moves to the next node
                if (reader.NodeType == XmlNodeType.Element)
                {
                    switch (reader.LocalName)
                    {
                        case "Event": provider = null; id = -1; time = null; data.Clear(); binary = null; break;
                        case "Provider": provider = reader.GetAttribute("Name"); break;
                        case "EventID": id = int.TryParse(reader.ReadElementContentAsString(), out var v) ? v : -1; advanced = true; break;
                        case "TimeCreated":
                            time = DateTimeOffset.TryParse(reader.GetAttribute("SystemTime"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)
                                ? t.ToLocalTime() : null;
                            break;
                        case "Data": data.Add(reader.ReadElementContentAsString()); advanced = true; break;
                        case "Binary": binary = reader.ReadElementContentAsString(); advanced = true; break;
                    }
                }
                else if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "Event" && provider is not null && time is not null)
                {
                    var kind = Map(provider, id, data, binary, firebirdServices, apiServices, sqlaccExe, apiAppPool);
                    if (kind is not null) result.Add(new HostEvent(time.Value, kind.Value, ShortSource(provider), id));
                }
                more = advanced ? !reader.EOF : reader.Read();
            }
        }
        catch (XmlException) { /* keep what was parsed */ }
        return result.OrderBy(e => e.Time).ToList();
    }

    private static HostEventKind? Map(string provider, int id, List<string> data, string? binary, ISet<string> fb, ISet<string> api, string sqlaccExe, string? apiAppPool)
    {
        var p = provider;
        if (p == "Microsoft-Windows-Kernel-Power")
            return id switch { 41 => HostEventKind.UnexpectedShutdown, 42 => HostEventKind.HostSlept, 107 => HostEventKind.HostResumed, _ => null };
        if (p == "Microsoft-Windows-Power-Troubleshooter" && id == 1) return HostEventKind.HostResumed;
        if (p == "EventLog")
            return id switch { 6005 or 6006 => HostEventKind.HostRebooted, 6008 => HostEventKind.UnexpectedShutdown, _ => null };
        if (p == "User32" && id == 1074) return HostEventKind.HostRebooted;
        if (p == "Microsoft-Windows-WindowsUpdateClient" && id == 19) return HostEventKind.WindowsUpdate;
        if (p is "WAS" or "Microsoft-Windows-WAS" && id is 5074 or 5076 or 5077 or 5079 or 5080 or 5117 or 5186)
            return apiAppPool is not null && data.Any(d => d.Equals(apiAppPool, StringComparison.OrdinalIgnoreCase)) ? HostEventKind.AppPoolRecycled : null;
        if (p == "Service Control Manager")
        {
            var name = data.FirstOrDefault() ?? "";
            var isFb = fb.Contains(name);
            var isApi = api.Contains(name);
            int? state = null;
            if (id == 7036 && binary is not null)
            {
                // Binary is the UTF-16 text "ServiceKeyName/<state>"; 4 = running, 1 = stopped.
                var decoded = DecodeUtf16Hex(binary);
                var slash = decoded.LastIndexOf('/');
                if (slash > 0)
                {
                    isFb |= fb.Contains(decoded[..slash]);
                    isApi |= api.Contains(decoded[..slash]);
                    state = int.TryParse(decoded[(slash + 1)..], out var st) ? st : null;
                }
            }
            if (!isFb && !isApi) return null;
            if (id is 7031 or 7034) return isFb ? HostEventKind.FirebirdServiceCrashed : HostEventKind.ApiServiceCrashed;
            if (id == 7036 && state == 4) return isFb ? HostEventKind.FirebirdServiceStarted : HostEventKind.ApiServiceStarted;
            if (id == 7036 && state == 1) return isFb ? HostEventKind.FirebirdServiceStopped : HostEventKind.ApiServiceStopped;
            return null;
        }
        if (p is "Application Error" or "Application Hang")
        {
            var app = data.FirstOrDefault() ?? "";
            var hang = p == "Application Hang";
            if (app.Equals(sqlaccExe, StringComparison.OrdinalIgnoreCase)) return hang ? HostEventKind.SqlaccHung : HostEventKind.SqlaccCrashed;
            if (app.Equals("firebird.exe", StringComparison.OrdinalIgnoreCase) || app.Equals("fbserver.exe", StringComparison.OrdinalIgnoreCase)
                || app.Equals("fb_inet_server.exe", StringComparison.OrdinalIgnoreCase)) return HostEventKind.FirebirdCrashed;
            if (app.Equals("SqlAccountRestAPI.exe", StringComparison.OrdinalIgnoreCase)) return HostEventKind.ApiCrashed;
        }
        return null;
    }

    private static string ShortSource(string provider) => provider.StartsWith("Microsoft-Windows-", StringComparison.Ordinal) ? provider[18..] : provider;

    private static string DecodeUtf16Hex(string hex)
    {
        try { return Encoding.Unicode.GetString(Convert.FromHexString(hex.Trim())).TrimEnd('\0'); }
        catch (FormatException) { return ""; }
    }
}
