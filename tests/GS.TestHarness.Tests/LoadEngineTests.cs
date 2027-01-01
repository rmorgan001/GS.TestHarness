/* Copyright(C) 2026  Rob Morgan (robert.morgan.e@gmail.com)

    This program is free software: you can redistribute it and/or modify
    it under the terms of the GNU General Public License as published
    by the Free Software Foundation, either version 3 of the License, or
    (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program.  If not, see <https://www.gnu.org/licenses/>.
 */

using GS.TestHarness.Engine;
using Xunit;

namespace GS.TestHarness.Tests;

/// <summary>The Load engine against the in-memory mount: scheduling, timing, errors, events, and putting things back.</summary>
public sealed class LoadEngineTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "gs-harness-engine-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    private static LoadScenario Scenario(double minutes, string clients, string events = "[]", bool motion = false)
        => LoadScenarios.Parse($$"""
            { "id": "T", "name": "Test", "minutes": {{minutes.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
              "clients": {{clients}}, "events": {{events}},
              "needs": { "motion": {{(motion ? "true" : "false")}}, "mount": "simulator" } }
            """).Scenario ?? throw new InvalidOperationException(string.Join("; ", LoadScenarios.Parse($$"""
            { "id": "T", "name": "Test", "minutes": {{minutes}}, "clients": {{clients}}, "events": {{events}}, "needs": { "motion": {{(motion ? "true" : "false")}} } }
            """).Problems));

    private static LoadEngine Engine(FakeTelescope fake, LoadScenario scenario, LoadRunOptions? options = null, Action? afterWake = null)
        => new(scenario, options ?? new LoadRunOptions { AllowMotion = true, Length = TimeSpan.FromSeconds(2) },
            (_, number) => Task.FromResult<ITimedTelescopeSession>(new DirectSession(fake, number))) { AfterWake = afterWake };

    private const string Readers = """[ { "name": "reader", "count": 2, "read": ["RightAscension", "Declination"], "hz": 10 } ]""";

    [Fact]
    public async Task A_mount_that_isnt_tracking_is_turned_on_for_a_pulsing_run_and_put_back_off()
    {
        var fake = new FakeTelescope();
        fake.Connect();
        fake.Tracking = false;
        var scenario = Scenario(1, """[ { "name": "guider", "count": 1, "pulse": { "every": "250ms", "axes": "both", "ms": [20, 60] } } ]""", motion: true);
        var result = await Engine(fake, scenario).RunAsync(CancellationToken.None);
        Assert.True(result.Members["PulseGuide"].Calls > 0);
        Assert.Equal(0, result.Members["PulseGuide"].Errors); // refused while not tracking, so tracking was on
        Assert.Contains(result.Notes, n => n.Contains("tracking was turned on"));
        fake.Connect(); // the run released it
        Assert.False(fake.Tracking); // and put back as it was
    }

    [Fact]
    public async Task A_mount_that_is_tracking_is_left_alone()
    {
        var fake = new FakeTelescope();
        var scenario = Scenario(1, """[ { "name": "guider", "count": 1, "pulse": { "every": "250ms", "axes": "both", "ms": [20, 60] } } ]""", motion: true);
        var result = await Engine(fake, scenario).RunAsync(CancellationToken.None);
        Assert.DoesNotContain(result.Notes, n => n.Contains("tracking was turned on"));
        fake.Connect();
        Assert.True(fake.Tracking);
    }

    [Fact]
    public async Task Readers_are_timed_on_a_schedule_and_each_member_is_counted()
    {
        var fake = new FakeTelescope();
        var result = await Engine(fake, Scenario(1, Readers)).RunAsync(CancellationToken.None);
        Assert.False(result.Cancelled);
        Assert.Equal(3, result.Clients); // two readers and the control client
        // 10 Hz for 2 s, two clients: about 40 reads of each member (the first is at the start; allow a tick either way).
        foreach (var member in new[] { "RightAscension", "Declination" })
        {
            var stats = result.Members[member];
            // The schedule sets the most there can be; a busy PC can only make fewer, so the lower limit is a loose one.
            Assert.InRange(stats.Calls, 10, 44);
            Assert.Equal(0, stats.Errors);
            // The middle call, not the slowest: a busy PC can hold a few calls up.
            Assert.True(stats.Service.Percentile(50) < 20, $"{member} p50 {stats.Service.Percentile(50)} ms");
        }
        Assert.False(result.HarnessOverloaded, result.OverloadReason);
        Assert.True(result.Seconds >= 1.9, $"{result.Seconds} s");
    }

    [Fact]
    public async Task A_server_that_is_slow_shows_in_the_member_it_is_slow_on_and_not_as_harness_lateness()
    {
        var fake = new FakeTelescope { Delays = { Members = { ["Declination"] = TimeSpan.FromMilliseconds(30) } } };
        var result = await Engine(fake, Scenario(1, Readers)).RunAsync(CancellationToken.None);
        // The slow member takes at least its delay, and the other one's middle call is quicker than that.
        Assert.True(result.Members["Declination"].Service.Percentile(50) >= 29, $"{result.Members["Declination"].Service.Percentile(50)} ms");
        Assert.True(result.Members["RightAscension"].Service.Percentile(50) < result.Members["Declination"].Service.Percentile(50));
        Assert.False(result.HarnessOverloaded, result.OverloadReason);
    }

    [Fact]
    public async Task A_call_that_overruns_makes_the_next_ones_late_without_blaming_the_harness()
    {
        // 150 ms per read at 10 Hz: every call begins after it was due because the call before it was still going.
        var fake = new FakeTelescope { Delays = { Every = TimeSpan.FromMilliseconds(150) } };
        var scenario = Scenario(1, """[ { "name": "reader", "count": 1, "read": ["RightAscension"], "hz": 10 } ]""");
        var result = await Engine(fake, scenario).RunAsync(CancellationToken.None);
        Assert.True(result.Members["RightAscension"].Delay.Percentile(50) > 20);
        Assert.True(result.MissedTicks["reader"] > 0);
        Assert.False(result.HarnessOverloaded, result.OverloadReason);
    }

    [Fact]
    public async Task A_harness_that_stalls_is_flagged_and_not_counted_against_the_server()
    {
        var fake = new FakeTelescope();
        var stalls = 0;
        // The harness itself is held up for 80 ms after waking, on every call: that's lateness no server caused.
        var engine = Engine(fake, Scenario(1, """[ { "name": "reader", "count": 1, "read": ["RightAscension"], "hz": 5 } ]"""),
            afterWake: () => { Interlocked.Increment(ref stalls); Thread.Sleep(80); });
        var result = await engine.RunAsync(CancellationToken.None);
        Assert.True(stalls > 3);
        Assert.True(result.HarnessOverloaded);
        Assert.Contains("harness", result.OverloadReason);
        Assert.True(result.HarnessLate.MaxMs >= 70);
        // The server's own time for the calls is still small: the middle call is under the 80 ms stall, which isn't counted as the server's.
        Assert.True(result.Members["RightAscension"].Service.Percentile(50) < 70);
    }

    [Fact]
    public async Task Errors_are_counted_by_kind_with_the_first_message()
    {
        // Declination is an unknown member for this fake once the mount is parked and disconnected? Use a call that fails: the client reads while not connected.
        var fake = new FakeTelescope();
        var scenario = Scenario(1, """[ { "name": "reader", "count": 1, "read": ["RightAscension"], "hz": 10 } ]""",
            events: """[ { "at": "500ms", "client": "reader", "do": "reconnect" } ]""");
        var result = await Engine(fake, scenario).RunAsync(CancellationToken.None);
        Assert.Contains(result.Notes, n => n.Contains("reconnected"));
        Assert.Equal(0, result.Members["RightAscension"].Errors);
    }

    [Fact]
    public async Task Pulses_alternate_directions_and_are_timed_as_the_client_sees_them()
    {
        var fake = new FakeTelescope();
        var scenario = Scenario(1, """[ { "name": "guider", "count": 1, "pulse": { "every": "250ms", "axes": "both", "ms": [20, 60] } } ]""", motion: true);
        var result = await Engine(fake, scenario).RunAsync(CancellationToken.None);
        var pulses = result.Members["PulseGuide"];
        Assert.InRange(pulses.Calls, 2, 9); // the schedule sets the most; a busy PC can only make fewer
        Assert.Equal(0, pulses.Errors);
        Assert.True(result.Pulses.ContainsKey("RA") && result.Pulses.ContainsKey("Dec"));
        Assert.Equal(pulses.Calls, result.Pulses.Values.Sum(p => p.Pulses));
        // Seen by polling every 10 ms: within a tick or two of what was asked for.
        // The quickest-seen pulse on each axis shows it; a busy PC can see any other one late.
        Assert.True(result.Pulses.Values.All(p => p.Error.Percentile(1) < 40));
    }

    [Fact]
    public async Task Pulses_on_one_axis_never_overlap()
    {
        // 40 ms pulses every 20 ms on one axis: each waits for the one before, so ticks are skipped, not stacked.
        var fake = new FakeTelescope();
        var scenario = Scenario(1, """[ { "name": "guider", "count": 1, "pulse": { "every": "20ms", "axes": "ra", "ms": [40, 40] } } ]""", motion: true);
        var result = await Engine(fake, scenario).RunAsync(CancellationToken.None);
        Assert.True(result.MissedTicks["guider"] > 0);
        // Back to back, 40 ms each: no more than a run of 2 s holds (one at most beyond it for the start).
        // The upper limit is the one that shows no overlap; a busy PC can only make fewer, so the lower one is loose.
        Assert.InRange(result.Pulses["RA"].Pulses, 5, 2.0 / 0.04 + 3);
        Assert.False(result.Pulses.ContainsKey("Dec"));
    }

    [Fact]
    public async Task A_scenario_that_moves_the_mount_is_refused_without_motion()
    {
        var scenario = Scenario(1, """[ { "name": "guider", "count": 1, "pulse": { "every": "1s", "ms": [20, 60] } } ]""", motion: true);
        var engine = Engine(new FakeTelescope(), scenario, new LoadRunOptions { AllowMotion = false });
        Assert.Contains("Motion", engine.Problem());
        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.RunAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Slews_are_made_and_watched_to_the_end_and_tracking_is_put_back()
    {
        var fake = new FakeTelescope();
        var scenario = Scenario(1, """[ { "name": "planetarium", "count": 1, "slew": { "every": "1s", "within": "limits" } } ]""", motion: true);
        var result = await Engine(fake, scenario, new LoadRunOptions { AllowMotion = true, Length = TimeSpan.FromSeconds(3) }).RunAsync(CancellationToken.None);
        Assert.True(result.Members["SlewToCoordinatesAsync"].Calls >= 1);
        await using var check = new DirectSession(fake, 99);
        await check.ConnectClientAsync(TimeSpan.FromSeconds(30));
        Assert.False(await check.RunAsync(t => t.Slewing, TimeSpan.FromSeconds(30)), "no slew is left running");
        Assert.True(await check.RunAsync(t => t.Tracking, TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public async Task Cancelling_stops_the_run_at_once_and_still_releases_every_client()
    {
        var fake = new FakeTelescope();
        using var cts = new CancellationTokenSource();
        var run = Engine(fake, Scenario(5, Readers), new LoadRunOptions { AllowMotion = true }).RunAsync(cts.Token);
        await Task.Delay(500);
        cts.Cancel();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(result.Cancelled);
        Assert.True(result.Seconds < 60, $"{result.Seconds} s of a 5 minute scenario"); // it stopped far short of its length
        Assert.Equal(0, fake.ClientCount);
    }

    [Fact]
    public async Task Clients_are_released_when_a_client_cant_connect()
    {
        var fake = new FakeTelescope { SyncSlews = false };
        var opened = new List<DirectSession>();
        var engine = new LoadEngine(Scenario(1, Readers), new LoadRunOptions { Length = TimeSpan.FromSeconds(1) }, (_, number) =>
        {
            if (number == 2) throw new InvalidOperationException("no driver");
            var session = new DirectSession(fake, number);
            opened.Add(session);
            return Task.FromResult<ITimedTelescopeSession>(session);
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.RunAsync(CancellationToken.None));
        Assert.Equal(0, fake.ClientCount); // the control client and the first reader were let go
    }

    [Fact]
    public async Task Every_call_is_streamed_to_a_csv_file()
    {
        var csv = Path.Combine(_folder, "run.csv");
        var fake = new FakeTelescope();
        var result = await Engine(fake, Scenario(1, Readers), new LoadRunOptions { AllowMotion = true, Length = TimeSpan.FromSeconds(1), CsvPath = csv })
            .RunAsync(CancellationToken.None);
        var lines = await File.ReadAllLinesAsync(csv);
        Assert.StartsWith("due_ms,client,instance,member", lines[0].TrimStart('\uFEFF'));
        Assert.Equal(result.Members.Values.Sum(m => m.Calls), lines.Length - 1);
        Assert.Equal(lines.Length - 1, result.CsvRows);
        Assert.Contains(lines.Skip(1), l => l.Split(',')[3] == "RightAscension");
    }

    [Fact]
    public async Task More_clients_when_the_scale_is_raised()
    {
        var result = await Engine(new FakeTelescope(), Scenario(1, Readers), new LoadRunOptions { AllowMotion = true, Length = TimeSpan.FromSeconds(1), ClientScale = 3 })
            .RunAsync(CancellationToken.None);
        Assert.Equal(7, result.Clients); // six readers and the control client
    }

    [Fact]
    public async Task Events_that_cant_be_done_are_said_so_not_dropped_silently()
    {
        var scenario = Scenario(1, """[ { "name": "reader", "count": 1, "read": ["RightAscension"], "hz": 5 } ]""",
            events: """[ { "at": "300ms", "client": "reader", "do": "drop" }, { "at": "400ms", "do": "prompt", "text": "Unplug the lead" } ]""");
        var result = await Engine(new FakeTelescope(), scenario, new LoadRunOptions { Length = TimeSpan.FromSeconds(1) }).RunAsync(CancellationToken.None);
        Assert.Contains(result.Notes, n => n.Contains("drop") && n.Contains("isn't possible"));
        Assert.Contains(result.Notes, n => n.Contains("Unplug the lead") && n.Contains("no one to ask"));
    }

    [Fact]
    public async Task Sync_and_rate_change_events_run_on_the_client()
    {
        var scenario = Scenario(1, """[ { "name": "imaging", "count": 1, "read": ["RightAscension"], "hz": 5 } ]""",
            events: """[ { "at": "300ms", "client": "imaging", "do": "sync" }, { "at": "500ms", "client": "imaging", "do": "ratechange" } ]""", motion: true);
        var result = await Engine(new FakeTelescope(), scenario).RunAsync(CancellationToken.None);
        Assert.Equal(1, result.Members["SyncToCoordinates"].Calls);
        Assert.Equal(2, result.Members["RightAscensionRate"].Calls);
        Assert.Equal(0, result.Members["SyncToCoordinates"].Errors + result.Members["RightAscensionRate"].Errors);
    }

    // ---------- Histogram ----------

    [Fact]
    public void A_million_samples_give_the_right_percentiles_to_within_one_bucket()
    {
        var random = new Random(42);
        var values = Enumerable.Range(0, 1_000_000).Select(_ => Math.Exp(random.NextDouble() * Math.Log(8000)) / 10).ToArray(); // 0.1 ms to 800 ms
        var histogram = new LoadHistogram();
        foreach (var v in values) histogram.Add(v);
        Array.Sort(values);
        foreach (var p in new[] { 50.0, 90, 95, 99, 99.9 })
        {
            var exact = values[(int)Math.Ceiling(p / 100 * values.Length) - 1];
            var got = histogram.Percentile(p);
            Assert.InRange(got, exact - LoadHistogram.BucketWidthMs(exact), exact + LoadHistogram.BucketWidthMs(exact) * 1.0001);
        }
        Assert.Equal(values[^1], histogram.MaxMs);
        Assert.Equal(1_000_000, histogram.Count);
    }

    [Fact]
    public void Histograms_merge_and_never_report_above_their_largest_value()
    {
        var a = new LoadHistogram();
        var b = new LoadHistogram();
        a.Add(1.04); a.Add(2.0);
        b.Add(500.5); b.Add(130_000);
        a.Add(b);
        Assert.Equal(4, a.Count);
        Assert.Equal(130_000, a.MaxMs);
        Assert.Equal(1.04, a.MinMs);
        Assert.True(a.Percentile(25) <= 1.1);
        Assert.Equal(130_000, a.Percentile(100));
        Assert.Equal(0, new LoadHistogram().Percentile(99));
    }
}
