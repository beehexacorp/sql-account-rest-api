using SqlAccountTroubleshooter.Core;
using SqlAccountTroubleshooter.Watch;
using Xunit;

namespace SqlAccountTroubleshooter.Tests;

/// <summary>Regressions for the final review's five new defects.</summary>
public class ReviewRound3Tests
{
    [Fact]
    public async Task Defect1_service_data_dir_has_no_trailing_separator_root_is_refused_and_a_faulted_loop_exits_1()
    {
        var dir = Fx.TempDir();
        try
        {
            Assert.Equal(dir, Settings.ServiceDataDirArgument(dir + Path.DirectorySeparatorChar).Arg);
            var (arg, err) = Settings.ServiceDataDirArgument(Path.GetPathRoot(dir)!);
            Assert.Null(arg);
            Assert.Contains("drive root", err);
        }
        finally { Directory.Delete(dir, true); }

        int? exitCode = null;
        await Watcher.ExitOnFault(Task.FromException(new IOException("bad folder")), c => exitCode = c);
        Assert.Equal(1, exitCode);
        exitCode = null;
        await Watcher.ExitOnFault(Task.CompletedTask, c => exitCode = c);
        Assert.Null(exitCode);
    }

    [Fact]
    public void Defect2_non_elevated_run_warns_when_the_services_data_exists()
    {
        var serviceDir = Fx.TempDir();
        try
        {
            Assert.Contains("run as Administrator", Program.ServiceDataWarning(false, new Settings(), serviceDir));
            Assert.Null(Program.ServiceDataWarning(true, new Settings(), serviceDir));
            Assert.Null(Program.ServiceDataWarning(false, new Settings(), Path.Combine(serviceDir, "missing")));
        }
        finally { Directory.Delete(serviceDir, true); }
    }

    [Fact]
    public void Defect3_https_only_binding_is_marked_so_it_is_not_evidence_for_the_http_probe()
    {
        const string xml = """
            <configuration><system.applicationHost><sites>
              <site name="s" id="1"><application path="/"><virtualDirectory path="/" physicalPath="C:\api" /></application>
                <bindings><binding protocol="https" bindingInformation="*:443:" /></bindings></site>
            </sites></system.applicationHost></configuration>
            """;
        Assert.Equal(new IisConfig.Site(@"C:\api", null, 443, Https: true), IisConfig.Sites(xml).Single());
    }

    [Fact]
    public void Defect4_only_running_instance_listening_on_another_port_gives_no_start_time()
    {
        var s = Fx.Healthy(Fx.At(9, 10));
        Assert.Equal(Fx.At(7, 0), s.FirebirdStartTime); // single instance, listeners unknown: fallback allowed
        s.LocalFirebirdListensElsewhere = true;
        Assert.Null(s.FirebirdStartTime);
    }

    [Fact]
    public void Defect5_a_failing_existence_check_does_not_escape_config_selection()
    {
        var bad = new ApiInstall("WindowsService", @"C:\a", 5280, "bad/name", null, "bad/name");
        var good = new ApiInstall("WindowsService", @"C:\b", 5280, "Api", null, "Api");
        var picked = ApiInstall.Choose(new[] { (bad, DateTime.UtcNow), (good, DateTime.UtcNow.AddDays(-1)) },
            i => i.ServiceName == "Api" ? true : throw new System.ComponentModel.Win32Exception(123));
        Assert.Equal(good, picked);
    }
}
