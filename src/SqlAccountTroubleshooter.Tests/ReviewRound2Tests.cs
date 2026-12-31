using SqlAccountTroubleshooter.Core;
using SqlAccountTroubleshooter.Watch;
using Xunit;

namespace SqlAccountTroubleshooter.Tests;

/// <summary>Regressions for review round 2 (item numbers in test names).</summary>
public class ReviewRound2Tests
{
    private static IncidentDetector Detector(MemoryStore store) =>
        new(new WatchOptions(), store, _ => Task.FromResult(Fx.Healthy(Fx.At(9, 1))));

    [Fact]
    public async Task Item3_one_unknown_sample_does_not_split_a_process_outage()
    {
        var store = new MemoryStore();
        var d = Detector(store);
        await d.OnSampleAsync(Fx.SampleAt(Fx.At(9, 0)) with { ApiRunning = false }, default);
        await d.OnSampleAsync(Fx.SampleAt(Fx.At(9, 0, 30)) with { ApiRunning = null }, default);
        await d.OnSampleAsync(Fx.SampleAt(Fx.At(9, 1)) with { ApiRunning = false }, default);
        Assert.Equal(Fx.At(9, 0), d.Current!.StartedAt); // missing-since kept through the unknown sample
        await d.OnSampleAsync(Fx.SampleAt(Fx.At(9, 1, 30)) with { ApiRunning = null }, default);
        await d.OnSampleAsync(Fx.SampleAt(Fx.At(9, 2)) with { ApiRunning = false }, default);
        Assert.True(d.Current.IsOpen);
        await d.OnSampleAsync(Fx.SampleAt(Fx.At(9, 3)), default);
        Assert.Equal(Fx.At(9, 3), d.Current.ClosedAt);
        Assert.Single(store.Saved);
    }

    [Fact]
    public async Task Item3_a_positively_uninstalled_service_resolves_at_once()
    {
        var d = Detector(new MemoryStore());
        await d.OnSampleAsync(Fx.SampleAt(Fx.At(9, 0)) with { ApiRunning = false }, default);
        await d.OnSampleAsync(Fx.SampleAt(Fx.At(9, 1)) with { ApiRunning = false }, default);
        await d.OnSampleAsync(Fx.SampleAt(Fx.At(9, 1, 30)) with { ApiRunning = null, ApiUninstalled = true }, default);
        Assert.Equal(Fx.At(9, 1, 30), d.Current!.ClosedAt);
        Assert.Equal("API service was uninstalled", d.Current.CloseReason);
    }

    [Fact]
    public async Task Combined_reason_lists_each_cause_once()
    {
        var d = Detector(new MemoryStore());
        await d.OnSampleAsync(Fx.SampleAt(Fx.At(9, 0)) with { ApiRunning = false }, default);
        await d.OnSampleAsync(Fx.SampleAt(Fx.At(9, 1)) with { ApiRunning = false }, default);
        await d.OnApiEventsAsync(new[] { Fx.Conn(Fx.At(9, 2)), Fx.Conn(Fx.At(9, 3)), Fx.Conn(Fx.At(9, 4)), Fx.Conn(Fx.At(9, 5)) }, default);
        await d.OnSampleAsync(Fx.SampleAt(Fx.At(9, 6)) with { ApiRunning = false }, default);
        Assert.Equal("required process missing: API; then 3 connection-error responses without a successful data query", d.Current!.Reason);
    }

    [Fact]
    public void Item4_iis_binding_gives_the_port_and_pool_of_the_matching_site()
    {
        const string xml = """
            <configuration><system.applicationHost>
              <applicationPools><add name="ApiPool" /></applicationPools>
              <sites>
                <site name="Default Web Site" id="1">
                  <application path="/"><virtualDirectory path="/" physicalPath="C:\inetpub\wwwroot" /></application>
                  <bindings><binding protocol="http" bindingInformation="*:80:" /></bindings>
                </site>
                <site name="Api" id="2">
                  <application path="/" applicationPool="ApiPool"><virtualDirectory path="/" physicalPath="C:\apps\api" /></application>
                  <bindings><binding protocol="https" bindingInformation="[::]:8443:" /><binding protocol="http" bindingInformation="*:5281:api.example.test" /></bindings>
                </site>
              </sites>
              <applicationDefaults applicationPool="DefaultAppPool" />
            </system.applicationHost></configuration>
            """;
        var sites = IisConfig.Sites(xml);
        Assert.Equal(new IisConfig.Site(@"C:\inetpub\wwwroot", "DefaultAppPool", 80), sites[0]);
        Assert.Equal(new IisConfig.Site(@"C:\apps\api", "ApiPool", 5281), sites[1]);
        Assert.Equal(8443, IisConfig.PortOf("[::]:8443:"));
        Assert.Null(IisConfig.PortOf("garbage"));
    }

    [Fact]
    public void Item5_cli_config_matching_an_existing_install_wins_over_a_newer_stale_one()
    {
        var live = new ApiInstall("WindowsService", @"C:\a", 5280, "LiveApi", null, "LiveApi");
        var stale = new ApiInstall("WindowsService", @"C:\b", 5290, "GoneApi", null, "GoneApi");
        var now = DateTime.UtcNow;
        Assert.Equal(live, ApiInstall.Choose(new[] { (stale, now), (live, now.AddDays(-30)) }, i => i.ServiceName == "LiveApi"));
        Assert.Equal(stale, ApiInstall.Choose(new[] { (stale, now), (live, now.AddDays(-30)) }, _ => false)); // none exists: newest
        Assert.Null(ApiInstall.Choose(Array.Empty<(ApiInstall, DateTime)>(), _ => true));
    }

    [Fact]
    public void Item6_several_local_instances_use_only_the_one_listening_on_the_target_port()
    {
        var s = Fx.Healthy(Fx.At(9, 10));
        s.FirebirdServices = Fact<List<FirebirdServiceInfo>>.Of(new()
        {
            new("FirebirdServerDefaultInstance", ServiceRunState.Running, 901, Fx.At(8, 57), null),
            new("FirebirdServerOther", ServiceRunState.Running, 902, Fx.At(7, 0), null),
        });
        Assert.Null(s.FirebirdStartTime); // cannot tell which instance serves the database
        s.FirebirdServerPid = 902;
        Assert.Equal(Fx.At(7, 0), s.FirebirdStartTime);
        s.FirebirdServerPid = 901;
        Assert.Equal(Fx.At(8, 57), s.FirebirdStartTime);
    }

    [Fact]
    public void Item7_install_options_are_recorded_and_merged_into_settings_json()
    {
        var dir = Fx.TempDir();
        try
        {
            var file = Path.Combine(dir, "settings.json");
            File.WriteAllText(file, "{\"FirebirdHost\":\"10.0.0.9\",\"LogDir\":\"C:\\\\old\"}");
            var (s, _) = Settings.Load(new[] { "install", "--port", "5300", "--log-dir", @"C:\logs", "--data-dir", dir }, _ => null);
            Assert.Equal(new Dictionary<string, object> { ["ApiPort"] = 5300, ["LogDir"] = @"C:\logs" }, s.ServiceOptionsGiven);

            Settings.MergeIntoFile(file, s.ServiceOptionsGiven);
            var (reloaded, err) = Settings.Load(new[] { "watch", "--data-dir", dir }, _ => null);
            Assert.Null(err);
            Assert.Equal((5300, @"C:\logs", "10.0.0.9"), (reloaded.ApiPort!.Value, reloaded.LogDir, reloaded.FirebirdHost));
        }
        finally { Directory.Delete(dir, true); }
    }
}
