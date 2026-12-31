using SqlAccountTroubleshooter.Core;
using SqlAccountTroubleshooter.Watch;
using Xunit;

namespace SqlAccountTroubleshooter.Tests;

public class IncidentTests
{
    /// <summary>
    /// The real case, anonymised: queries fine until 08:50, Firebird restarted at 08:57, every query fails from
    /// 08:58 and still fails at 11:30; the API is restarted at 11:40, SQLACC gets a new PID and a query succeeds at 11:41.
    /// </summary>
    private static (List<ApiEvent> Events, List<Sample> Samples) RealCase()
    {
        var events = new List<ApiEvent> { Fx.Ok(Fx.At(8, 50)) };
        for (var t = Fx.At(8, 58); t <= Fx.At(11, 30); t = t.AddMinutes(4)) events.Add(Fx.Conn(t));
        events.Add(Fx.Ok(Fx.At(11, 41)));
        var samples = new List<Sample>();
        for (var t = Fx.At(8, 0); t <= Fx.At(12, 0); t = t.AddSeconds(30))
            samples.Add(Fx.SampleAt(t, sqlaccPid: t < Fx.At(11, 40) ? 1111 : 2222, established: t < Fx.At(8, 57) || t >= Fx.At(11, 40) ? 1 : 0)
                with { FirebirdStart = t < Fx.At(8, 57) ? Fx.At(7, 0) : Fx.At(8, 57) });
        return (events, samples);
    }

    private static Snapshot StaleSnapshot()
    {
        var s = Fx.Healthy(Fx.At(9, 6));
        s.FirebirdServices = Fact<List<FirebirdServiceInfo>>.Of(new() { new("FirebirdServerDefaultInstance", ServiceRunState.Running, 901, Fx.At(8, 57), null) });
        s.SqlaccTcp = Fact<List<TcpConnection>>.Of(new());
        return s;
    }

    private static async Task Replay(IncidentDetector d, List<ApiEvent> events, List<Sample> samples, DateTimeOffset? until = null)
    {
        var stream = events.Select(e => (e.Time, (object)e)).Concat(samples.Select(s => (s.Time, (object)s)))
            .Where(x => until is null || x.Time <= until).OrderBy(x => x.Time);
        foreach (var (_, item) in stream)
        {
            if (item is ApiEvent e) await d.OnApiEventsAsync(new[] { e }, default);
            else await d.OnSampleAsync((Sample)item, default);
        }
    }

    [Fact]
    public async Task Real_case_opens_exactly_one_incident_and_closes_it_at_recovery_with_new_SQLACC_pid()
    {
        var store = new MemoryStore();
        var collects = 0;
        var d = new IncidentDetector(new WatchOptions(), store, _ => { collects++; return Task.FromResult(StaleSnapshot()); });
        var (events, samples) = RealCase();
        Incident? seen = null;
        var stream = events.Select(e => (e.Time, (object)e)).Concat(samples.Select(s => (s.Time, (object)s))).OrderBy(x => x.Time);
        foreach (var (_, item) in stream)
        {
            if (item is ApiEvent e) await d.OnApiEventsAsync(new[] { e }, default);
            else await d.OnSampleAsync((Sample)item, default);
            seen ??= d.Current;
        }

        Assert.Single(store.Saved);
        Assert.Equal(1, collects);
        Assert.NotNull(seen);
        Assert.Equal(Fx.At(8, 58), seen!.StartedAt);
        Assert.Equal(Fx.At(9, 6), seen.OpenedAt);       // third consecutive connection error
        Assert.Equal(Fx.At(11, 41), seen.ClosedAt);
        Assert.Contains("SQLACC PID changed 1111 → 2222", seen.Changes);
        Assert.Equal(DiagnosisCode.DB_SESSION_STALE, seen.Diagnosis!.Primary.Code);
        Assert.Equal(Confidence.Confirmed, seen.Diagnosis.Primary.Confidence);
        Assert.Contains(seen.Diagnosis.Triggers, t => t.Code == TriggerCode.FIREBIRD_RESTARTED);
        // 60 minutes before opening are kept, and recording continued 15 minutes after the open.
        Assert.Equal(Fx.At(8, 6), seen.Samples.First().Time);
        Assert.Contains(seen.Samples, s => s.Time == Fx.At(11, 41, 30));
        Assert.Null(d.Current); // post window finished after closing
    }

    [Fact]
    public async Task Two_errors_or_a_short_process_gap_do_not_open_an_incident()
    {
        var store = new MemoryStore();
        var d = new IncidentDetector(new WatchOptions(), store, _ => Task.FromResult(StaleSnapshot()));
        await d.OnApiEventsAsync(new[] { Fx.Conn(Fx.At(9, 0)), Fx.Conn(Fx.At(9, 1)), Fx.Ok(Fx.At(9, 2)), Fx.Conn(Fx.At(9, 3)) }, default);
        await d.OnSampleAsync(Fx.SampleAt(Fx.At(9, 4)) with { ApiRunning = false }, default);
        await d.OnSampleAsync(Fx.SampleAt(Fx.At(9, 4, 30)) with { ApiRunning = false }, default);
        await d.OnSampleAsync(Fx.SampleAt(Fx.At(9, 4, 50)) with { ApiRunning = null }, default); // unknown is not evidence
        await d.OnSampleAsync(Fx.SampleAt(Fx.At(9, 5)), default);
        Assert.Empty(store.Saved);
    }

    [Fact]
    public async Task Process_missing_over_60_seconds_opens_and_closes_when_back()
    {
        var store = new MemoryStore();
        var d = new IncidentDetector(new WatchOptions(), store, _ => Task.FromResult(Fx.Healthy(Fx.At(9, 1))));
        await d.OnSampleAsync(Fx.SampleAt(Fx.At(9, 0)) with { FirebirdRunning = false }, default); // never seen running: not required
        await d.OnSampleAsync(Fx.SampleAt(Fx.At(9, 0, 30)), default);
        await d.OnSampleAsync(Fx.SampleAt(Fx.At(9, 1)) with { FirebirdRunning = false }, default);
        await d.OnSampleAsync(Fx.SampleAt(Fx.At(9, 1, 30)) with { FirebirdRunning = false }, default);
        Assert.Null(d.Current);
        await d.OnSampleAsync(Fx.SampleAt(Fx.At(9, 2)) with { FirebirdRunning = false }, default);
        Assert.Equal("required process missing: Firebird", d.Current!.Reason);
        Assert.Equal(Fx.At(9, 1), d.Current.StartedAt);
        await d.OnSampleAsync(Fx.SampleAt(Fx.At(9, 3)) with { FirebirdStart = Fx.At(9, 2, 45) }, default);
        Assert.Equal(Fx.At(9, 3), d.Current!.ClosedAt);
        Assert.Contains(d.Current.Changes, c => c.StartsWith("Firebird restarted"));
    }

    [Fact]
    public async Task Incident_interrupted_by_restart_is_recovered_from_disk_and_closed_later()
    {
        var dir = Fx.TempDir();
        try
        {
            var (events, samples) = RealCase();
            var store1 = new FileIncidentStore(dir);
            var d1 = new IncidentDetector(new WatchOptions(), store1, _ => Task.FromResult(StaleSnapshot()));
            await Replay(d1, events, samples, until: Fx.At(10, 0)); // then the machine reboots
            var id = d1.Current!.Id;

            var store2 = new FileIncidentStore(dir);
            var d2 = new IncidentDetector(new WatchOptions(), store2, _ => throw new InvalidOperationException("must not reopen"));
            d2.Recover(Fx.At(10, 20), bootTime: Fx.At(10, 15));
            Assert.Equal(id, d2.Current!.Id);
            Assert.Contains(d2.Current.Notes, n => n.StartsWith("Watch was not running from 2026-03-10 10:00:00 +08:00"));
            Assert.Contains(d2.Current.Notes, n => n.Contains("Windows restarted at 2026-03-10 10:15:00 +08:00"));

            await Replay(d2, events.Where(e => e.Time > Fx.At(10, 20)).ToList(), samples.Where(s => s.Time > Fx.At(10, 20)).ToList());
            var saved = store2.LoadAll().Single();
            Assert.Equal(id, saved.Id);
            Assert.Equal(Fx.At(11, 41), saved.ClosedAt);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Retention_deletes_old_then_oldest_over_the_cap_but_keeps_the_current_incident()
    {
        var dir = Fx.TempDir();
        try
        {
            var store = new FileIncidentStore(dir);
            store.EnsureCreated();
            var inc = Path.Combine(dir, "incidents");
            void Make(string id, int daysAgo, int bytes)
            {
                var p = Path.Combine(inc, id + ".json");
                File.WriteAllBytes(p, new byte[bytes]);
                File.SetLastWriteTimeUtc(p, DateTime.UtcNow.AddDays(-daysAgo));
            }
            Make("old", 31, 10); Make("a", 3, 400); Make("b", 2, 400); Make("current", 5, 400);
            store.ApplyRetention(DateTime.UtcNow, keepId: "current", maxBytes: 900);
            Assert.Equal(new[] { "b.json", "current.json" }, Directory.GetFiles(inc).Select(Path.GetFileName).OrderBy(x => x));
        }
        finally { Directory.Delete(dir, true); }
    }
}
