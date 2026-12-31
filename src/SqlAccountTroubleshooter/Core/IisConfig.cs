using System.Xml;
using System.Xml.Linq;

namespace SqlAccountTroubleshooter.Core;

/// <summary>
/// Reads sites from IIS applicationHost.config: root physical path, root application pool and the HTTP(S) binding port.
/// Only these attributes are read; app pool identities, user names and passwords are never touched. In memory only.
/// </summary>
public static class IisConfig
{
    /// <param name="Https">True when the port is from an https binding (no http binding): the HTTP probe cannot use it.</param>
    public sealed record Site(string PhysicalPath, string? AppPool, int? Port, bool Https = false);

    public static List<Site> Sites(string xml)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        XDocument doc;
        using (var reader = XmlReader.Create(new StringReader(xml), settings)) doc = XDocument.Load(reader);
        var defaultPool = doc.Descendants("applicationDefaults").FirstOrDefault()?.Attribute("applicationPool")?.Value;
        var result = new List<Site>();
        foreach (var site in doc.Descendants("site"))
        {
            var app = site.Elements("application").FirstOrDefault(a => (string?)a.Attribute("path") == "/");
            var vdir = app?.Elements("virtualDirectory").FirstOrDefault(v => (string?)v.Attribute("path") == "/");
            var path = (string?)vdir?.Attribute("physicalPath");
            if (path is null) continue;
            var bindings = site.Element("bindings")?.Elements("binding").ToList() ?? new();
            var http = bindings.FirstOrDefault(b => (string?)b.Attribute("protocol") == "http");
            var binding = http ?? bindings.FirstOrDefault(b => (string?)b.Attribute("protocol") == "https");
            result.Add(new Site(Environment.ExpandEnvironmentVariables(path),
                (string?)app!.Attribute("applicationPool") ?? defaultPool, PortOf((string?)binding?.Attribute("bindingInformation")), http is null && binding is not null));
        }
        return result;
    }

    /// <summary>bindingInformation is "ip:port:host" (IPv6 ip in brackets).</summary>
    public static int? PortOf(string? bindingInformation)
    {
        if (bindingInformation is null) return null;
        var parts = bindingInformation.Split(':');
        if (parts.Length < 3) return null;
        return int.TryParse(parts[^2], out var port) && port is > 0 and < 65536 ? port : null;
    }
}
