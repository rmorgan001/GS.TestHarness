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

/// <summary>The server's own figures (the gs.* actions and GS.Mounts' mount API): read the same way over COM and Alpaca, judged by the limits, and absent without harm.</summary>
[Collection("LoadRun")]
public sealed class ServerFigureTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "gs-harness-serverfigs-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        LoadRun.OpenOverride = null;
        LoadRun.ApiLinkOverride = null;
        LoadRun.SampleInterval = TimeSpan.FromMinutes(1);
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    private const string Link = """
        { "express": { "averageQueueWaitMs": 0.4, "maximumQueueWaitMs": 3.1, "averageRoundTripMs": 1.1, "percentile95RoundTripMs": 1.9, "maximumRoundTripMs": 6.0, "timeouts": 0, "resyncs": 0, "retries": 0, "lateReplies": 0 },
        "normal": { "averageQueueWaitMs": 2.3, "maximumQueueWaitMs": 14.8, "averageRoundTripMs": 1.2, "percentile95RoundTripMs": 2.0, "maximumRoundTripMs": 9.5, "timeouts": 0, "resyncs": 0, "retries": 1, "lateReplies": 0 },
        "pollTargetMs": 100, "pollAchievedMs": 101.3 }
        """;

    /// <summary>A number as JSON writes it, whatever the PC's regional format.</summary>
    private static string N(double value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string Pulses(double dispatchP99, double dispatchMax = 7.9, double accuracyP95 = 1.1) => $$"""
        { "ra": { "count": 412, "refused": 0, "lockWait": { "p50": 0.02, "p95": 0.1, "p99": 0.4, "max": 2.1 }, "wake": { "p50": 0.05, "p95": 0.2, "p99": 0.5, "max": 1.4 },
                  "dispatch": { "p50": 0.6, "p95": 1.3, "p99": {{N(dispatchP99)}}, "max": {{N(dispatchMax)}} }, "accuracy": { "p95": {{N(accuracyP95)}}, "max": 3.0 } },
          "dec": { "count": 398, "refused": 2, "dispatch": { "p50": 0.6, "p95": 1.3, "p99": 1.0, "max": 2.0 }, "accuracy": { "p95": 0.5, "max": 1.0 } } }
        """;

    private const string Health = """[ { "name": "pulseAccuracy", "status": "ok", "value": 1.1, "unit": "ms", "amber": 2, "red": 10, "sinceUtc": "2026-12-19T03:12:44Z", "amberSeconds": 0.0, "redSeconds": 0.0 } ]""";
    private const string Process = """{ "cpuPercent": 6.2, "workingSetMb": 182, "privateMb": 150, "gcPauseMsMax": 1.8, "gcPauseMsTotal": 12, "gen2Collections": 3, "threadPoolQueueLength": 0, "threads": 41, "handles": 612, "uptimeSeconds": 900 }""";

    private static FakeTelescope Gs(double dispatchP99 = 2.2)
    {
        var fake = new FakeTelescope();
        fake.ServerActions["gs.linkstatistics"] = Link;
        fake.ServerActions["gs.pulsetimings"] = Pulses(dispatchP99);
        fake.ServerActions["gs.health"] = Health;
        fake.ServerActions["gs.process"] = Process;
        fake.ServerActions["gs.metrics.reset"] = "ok";
        return fake;
    }

    private const string Scenario = """
        { "id": "T", "name": "Test", "minutes": 1,
          "clients": [ { "name": "reader", "count": 1, "read": ["RightAscension"], "hz": 10 } ],
          "needs": { "motion": false, "mount": "simulator" } }
        """;

    /// <summary>The limits that failed, leaving out the two the harness's own timing decides: on a loaded CI runner a client call can be slow, which is not what these tests are about.</summary>
    private static List<string> ServerLimitFailures(RunReport report)
        => [.. report.Load!.Limits.Where(l => l.Status == LoadLimitRow.Fail && l.Id is not ("property-get" or "pulseguide-call")).Select(l => l.Id)];

    private async Task<(int Exit, RunReport Report)> RunAsync(FakeTelescope fake, TestTarget? target = null, double seconds = 2.5)
    {
        var store = new ReportStore(Path.Combine(_folder, "Reports"));
        var number = 0;
        LoadRun.OpenOverride = (_, _) => Task.FromResult<ITimedTelescopeSession>(new DirectSession(fake, Interlocked.Increment(ref number)));
        LoadRun.SampleInterval = TimeSpan.FromSeconds(1);
        var scenario = LoadScenarios.Parse(Scenario).Scenario! with { Minutes = seconds / 60 };
        var exit = await LoadRun.RunAsync(target ?? new TestTarget { Codebase = Codebase.GSServer, ProgId = "ASCOM.Fake.Telescope" },
            target?.Codebase ?? Codebase.GSServer, new RunOptions { CallTimeoutSeconds = 5 }, new LoadArgs { Scenario = "T" }, scenario, store, null, GateDecision.Stop);
        return (exit, Assert.Single(await store.ListAsync()));
    }

    [Fact]
    public async Task A_server_with_gs_actions_is_reset_then_read_at_the_start_every_interval_and_the_end()
    {
        var fake = Gs();
        var (_, report) = await RunAsync(fake);
        Assert.Empty(ServerLimitFailures(report));
        Assert.Equal("gs.metrics.reset", fake.ActionsCalled[0]);
        var server = report.Load!.Server!;
        Assert.Equal("gs.* actions", server.Source);
        Assert.True(server.Points.Count >= 3, $"{server.Points.Count} points"); // start, about 1 s, 2 s, and the end
        Assert.Equal(1.9, server.Last!.Link!.Express!.Percentile95RoundTripMs);
        Assert.Equal(101.3, server.Last.Link.PollAchievedMs);
        Assert.Equal(2.2, server.Last.Pulses!.Ra!.Dispatch!.P99);
        Assert.Null(server.Last.Pulses.Dec!.Wake); // an axis with no such stage gives null
        Assert.Equal("pulseAccuracy", Assert.Single(server.Last.Health!).Name);
        Assert.Equal(182, server.Last.Process!.WorkingSetMb);
        Assert.Contains("Server figures (gs.* actions)", ReportStore.ToMarkdown(report));

        // The limits that need them are now measured, and pass.
        var limits = report.Load.Limits.ToDictionary(l => l.Id);
        Assert.DoesNotContain("pulse-dispatch-p99", limits.Keys); // the second axis can't meet 5 ms on a request/reply link: typical and spread judge it
        Assert.Equal(LoadLimitRow.Info, limits["pulse-dispatch-max"].Status);   // for information only: shown, never judged
        Assert.Equal("0.6 ms", limits["pulse-dispatch-typical-ra"].Measured);   // each axis on its own
        Assert.Equal("0.6 ms", limits["pulse-dispatch-typical-dec"].Measured);
        Assert.Equal(LoadLimitRow.Pass, limits["pulse-dispatch-typical-ra"].Status);
        Assert.Equal(LoadLimitRow.Pass, limits["pulse-dispatch-typical-dec"].Status);
        Assert.Equal("1.6 ms", limits["pulse-dispatch-spread-ra"].Measured);    // RA: p99 2.2 less p50 0.6
        Assert.Equal("0.4 ms", limits["pulse-dispatch-spread-dec"].Measured);   // Dec: p99 1.0 less p50 0.6
        Assert.Equal(LoadLimitRow.Pass, limits["pulse-accuracy-p95"].Status);
        Assert.Equal(LoadLimitRow.Pass, limits["process-cpu"].Status);
        Assert.Equal(LoadLimitRow.Pass, limits["health"].Status);
        Assert.Equal(LoadLimitRow.NotMeasured, limits["abortslew-stops"].Status);
    }

    [Fact]
    public async Task A_second_axis_that_waits_for_the_first_fails_the_typical_limit_but_has_little_spread_when_it_waits_steadily()
    {
        var fake = Gs();
        // Dec always starts about 25 ms after RA: steady, so its p99 and worst are only a little above its typical.
        fake.ServerActions["gs.pulsetimings"] = Pulses(2.2).Replace("\"dec\": { \"count\": 398, \"refused\": 2, \"dispatch\": { \"p50\": 0.6, \"p95\": 1.3, \"p99\": 1.0, \"max\": 2.0 }",
            "\"dec\": { \"count\": 398, \"refused\": 2, \"dispatch\": { \"p50\": 25, \"p95\": 26, \"p99\": 26.5, \"max\": 27 }");
        var (_, report) = await RunAsync(fake);
        var typical = report.Load!.Limits.Single(l => l.Id == "pulse-dispatch-typical-dec");
        Assert.Equal(LoadLimitRow.Fail, typical.Status);
        Assert.Equal("25 ms", typical.Measured);
        Assert.Equal("p50 ≤ 12 ms", typical.Limit);
        Assert.Equal(LoadLimitRow.Pass, report.Load.Limits.Single(l => l.Id == "pulse-dispatch-typical-ra").Status);   // RA is judged on its own figure
        Assert.Equal("1.5 ms", report.Load.Limits.Single(l => l.Id == "pulse-dispatch-spread-dec").Measured);   // steady: p99 is 1.5 ms over its p50
    }

    [Fact]
    public async Task A_baseline_run_of_the_same_server_sets_its_typical_dispatch_limit_and_a_bad_one_is_refused()
    {
        var fake = Gs();
        fake.ServerActions["gs.pulsetimings"] = Pulses(2.2).Replace("\"dec\": { \"count\": 398, \"refused\": 2, \"dispatch\": { \"p50\": 0.6, \"p95\": 1.3, \"p99\": 1.0, \"max\": 2.0 }",
            "\"dec\": { \"count\": 398, \"refused\": 2, \"dispatch\": { \"p50\": 10.75, \"p95\": 11.1, \"p99\": 11.4, \"max\": 11.4 }");
        var (_, report) = await RunAsync(fake);
        var store = new ReportStore(Path.Combine(_folder, "Reports"));
        var target = report.Target;
        var scenario = LoadScenarios.Parse(Scenario).Scenario!;

        var (limits, _, problem) = await LoadRun.PrepareAsync(new LoadArgs { Scenario = "T", BaselineReports = [report.Reference] }, scenario, target, store);
        Assert.Null(problem);
        Assert.Equal(11.9, limits!.Limits.Single(l => l.Id == "pulse-dispatch-typical-dec").Max);   // 10.75 ms, plus 10%
        Assert.Equal(5, limits.Limits.Single(l => l.Id == "pulse-dispatch-typical-ra").Max);        // RA's 0.6 ms is under the floor

        var (_, _, missing) = await LoadRun.PrepareAsync(new LoadArgs { Scenario = "T", BaselineReports = ["1-RLT9999"] }, scenario, target, store);
        Assert.Contains("no saved Load report", missing);
        var elsewhere = new TestTarget { Codebase = Codebase.GSServer, ProgId = "ASCOM.Other.Telescope" };
        var (_, _, different) = await LoadRun.PrepareAsync(new LoadArgs { Scenario = "T", BaselineReports = [report.Reference] }, scenario, elsewhere, store);
        Assert.Contains("different server", different);
    }

    private const string DecP50 = "\"dec\": { \"count\": 398, \"refused\": 2, \"dispatch\": { \"p50\": 0.6, \"p95\": 1.3, \"p99\": 1.0, \"max\": 2.0 }";

    private static FakeTelescope GsWithDec(double p50)
    {
        var fake = Gs();
        fake.ServerActions["gs.pulsetimings"] = Pulses(2.2).Replace(DecP50, $"\"dec\": {{ \"count\": 398, \"refused\": 2, \"dispatch\": {{ \"p50\": {N(p50)}, \"p95\": {N(p50 + 0.5)}, \"p99\": {N(p50 + 1)}, \"max\": {N(p50 + 1.5)} }}");
        return fake;
    }

    /// <summary>A run on slots 1 and 2 of GS.Mounts, each slot a different fake mount (its progid picks it).</summary>
    private async Task<RunReport> RunSlotsAsync(FakeTelescope slot1, FakeTelescope slot2)
    {
        var store = new ReportStore(Path.Combine(_folder, "Reports"));
        var number = 0;
        LoadRun.ApiLinkOverride = () => Task.FromResult<LinkFigures?>(null);
        LoadRun.OpenOverride = (target, _) => Task.FromResult<ITimedTelescopeSession>(
            new DirectSession(target.ProgId.Contains("Mount2") ? slot2 : slot1, Interlocked.Increment(ref number)));
        LoadRun.SampleInterval = TimeSpan.FromSeconds(1);
        var scenario = LoadScenarios.Parse(Scenario).Scenario! with { Minutes = 2.5 / 60 };
        var target = new TestTarget { Codebase = Codebase.GSMounts, ProgId = "ASCOM.GS.Mount1.Telescope" };
        await LoadRun.RunAsync(target, Codebase.GSMounts, new RunOptions { CallTimeoutSeconds = 5 }, new LoadArgs { Scenario = "T", Slots = [1, 2] }, scenario, store, null, GateDecision.Stop);
        return Assert.Single(await store.ListAsync());
    }

    [Fact]
    public async Task A_run_on_several_slots_reads_each_slots_own_figures_and_judges_each_slot_on_its_own()
    {
        var report = await RunSlotsAsync(GsWithDec(0.6), GsWithDec(25));   // slot 2's Dec dispatch is typically 25 ms
        Assert.Equal([1, 2], report.Load!.SlotServers.Keys.Order());
        Assert.Equal(0.6, report.Load.SlotServers[1].Last!.Pulses!.Dec!.Dispatch!.P50);
        Assert.Equal(25, report.Load.SlotServers[2].Last!.Pulses!.Dec!.Dispatch!.P50);
        var limits = report.Load.Limits.ToDictionary(l => l.Id);
        Assert.DoesNotContain("pulse-dispatch-typical-dec", limits.Keys);   // judged by slot, not once
        Assert.Equal(LoadLimitRow.Pass, limits["pulse-dispatch-typical-dec@slot1"].Status);
        Assert.Equal(LoadLimitRow.Fail, limits["pulse-dispatch-typical-dec@slot2"].Status);
        Assert.Contains("slot 2", limits["pulse-dispatch-typical-dec@slot2"].Title);
        Assert.Equal(LoadLimitRow.Fail, report.Load.Limits.Single(l => l.Id == "pulse-dispatch-typical-dec@slot2").Status);
        var markdown = ReportStore.ToMarkdown(report);
        Assert.Contains("Server figures (slot 1, gs.* actions)", markdown);
        Assert.Contains("Server figures (slot 2, gs.* actions)", markdown);
    }

    [Fact]
    public async Task A_baseline_of_a_several_slot_run_sets_each_slots_limits_from_that_slots_own_figures()
    {
        var report = await RunSlotsAsync(GsWithDec(0.6), GsWithDec(15));
        var store = new ReportStore(Path.Combine(_folder, "Reports"));
        var scenario = LoadScenarios.Parse(Scenario).Scenario!;
        var setup = await LoadRun.PrepareAsync(new LoadArgs { Scenario = "T", BaselineReports = [report.Reference] }, scenario, report.Target, store, [1, 2]);
        Assert.Null(setup.Problem);
        Assert.Equal(5, setup.SlotLimits![1].Limits.Single(l => l.Id == "pulse-dispatch-typical-dec").Max);      // 0.6 ms: the floor
        Assert.Equal(16.5, setup.SlotLimits[2].Limits.Single(l => l.Id == "pulse-dispatch-typical-dec").Max);    // 15 ms plus 10%
        Assert.Equal(12, setup.Limits!.Limits.Single(l => l.Id == "pulse-dispatch-typical-dec").Max);             // the shared limits are as they were
        Assert.Equal(LoadLimitRow.Fail, report.Load!.Limits.Single(l => l.Id == "pulse-dispatch-typical-dec@slot2").Status);   // the run itself, judged by the default 12 ms, fails on slot 2
    }

    [Fact]
    public async Task A_single_slot_baseline_sets_only_its_own_slot_and_one_with_no_slot_to_set_is_refused()
    {
        var (_, one) = await RunAsync(GsWithDec(15), new TestTarget { Codebase = Codebase.GSMounts, ProgId = "ASCOM.GS.Mount2.Telescope" });
        var store = new ReportStore(Path.Combine(_folder, "Reports"));
        var scenario = LoadScenarios.Parse(Scenario).Scenario!;
        var target = new TestTarget { Codebase = Codebase.GSMounts, ProgId = "ASCOM.GS.Mount1.Telescope" };
        var setup = await LoadRun.PrepareAsync(new LoadArgs { Scenario = "T", BaselineReports = [one.Reference] }, scenario, target, store, [1, 2]);
        Assert.Null(setup.Problem);
        Assert.Equal([2], setup.SlotLimits!.Keys);   // the report was made on slot 2
        var elsewhere = await LoadRun.PrepareAsync(new LoadArgs { Scenario = "T", BaselineReports = [one.Reference] }, scenario, target, store, [3, 4]);
        Assert.Contains("no pulse dispatch figures for slot", elsewhere.Problem);
    }

    [Fact]
    public async Task A_baseline_run_with_no_server_figures_is_refused()
    {
        var (_, report) = await RunAsync(new FakeTelescope()); // no gs.* actions
        var store = new ReportStore(Path.Combine(_folder, "Reports"));
        var (_, _, problem) = await LoadRun.PrepareAsync(new LoadArgs { Scenario = "T", BaselineReports = [report.Reference] },
            LoadScenarios.Parse(Scenario).Scenario!, report.Target, store);
        Assert.Contains("no pulse dispatch figures", problem);
    }

    [Fact]
    public async Task A_dispatch_that_is_sometimes_late_shows_in_the_spread_figure_though_its_typical_is_fine()
    {
        var fake = Gs();
        fake.ServerActions["gs.pulsetimings"] = Pulses(2.2).Replace("\"dec\": { \"count\": 398, \"refused\": 2, \"dispatch\": { \"p50\": 0.6, \"p95\": 1.3, \"p99\": 1.0, \"max\": 2.0 }",
            "\"dec\": { \"count\": 398, \"refused\": 2, \"dispatch\": { \"p50\": 0.6, \"p95\": 1.3, \"p99\": 24, \"max\": 24.5 }");
        var (_, report) = await RunAsync(fake);
        var spread = report.Load!.Limits.Single(l => l.Id == "pulse-dispatch-spread-dec");
        Assert.Equal(LoadLimitRow.Info, spread.Status);   // far over its 5 ms, and shown without failing the run
        Assert.StartsWith("23.4 ms", spread.Measured);
        Assert.Equal(Outcome.Info, report.Results.Single(r => r.Member == "pulse-dispatch-spread-dec").Outcome);
        Assert.Equal(LoadLimitRow.Pass, report.Load.Limits.Single(l => l.Id == "pulse-dispatch-typical-dec").Status);
    }

    [Fact]
    public async Task A_red_health_check_fails_the_run_and_a_slow_dispatch_is_shown()
    {
        var fake = Gs(dispatchP99: 9);
        fake.ServerActions["gs.health"] = Health.Replace("\"redSeconds\": 0.0", "\"redSeconds\": 3.0");
        var (exit, report) = await RunAsync(fake);
        Assert.Equal(1, exit);
        Assert.Equal(Outcome.Info, report.Results.Single(r => r.Member == "pulse-dispatch-spread-ra").Outcome);   // the slow dispatch is shown; the red health check is what fails the run
        var health = report.Results.Single(r => r.Member == "health");
        Assert.Equal(Outcome.Fail, health.Outcome);
        Assert.Contains("red", health.Actual);
    }

    [Fact]
    public async Task Amber_for_more_than_one_percent_of_the_run_fails_health()
    {
        var fake = Gs();
        fake.ServerActions["gs.health"] = Health.Replace("\"amberSeconds\": 0.0", "\"amberSeconds\": 1.0"); // 1 s of 2.5 s
        var (_, report) = await RunAsync(fake);
        Assert.Equal(LoadLimitRow.Fail, report.Load!.Limits.Single(l => l.Id == "health").Status);
    }

    [Fact]
    public async Task A_server_without_gs_actions_is_measured_from_the_client_side_and_says_so()
    {
        var (_, report) = await RunAsync(new FakeTelescope());
        Assert.Empty(ServerLimitFailures(report));
        var server = report.Load!.Server!;
        Assert.Equal("none", server.Source);
        Assert.Contains(server.Notes, n => n.Contains("client side only"));
        Assert.Contains(report.Load.Limits, l => l.Id == "pulse-dispatch-typical-ra" && l.Status == LoadLimitRow.NotMeasured);
    }

    [Fact]
    public async Task Without_gs_actions_a_GS_Mounts_driver_falls_back_to_its_mount_api_for_the_link_figures_only()
    {
        var reads = 0;
        LoadRun.ApiLinkOverride = () => { reads++; return Task.FromResult<LinkFigures?>(new LinkFigures { Normal = new LaneFigures { Percentile95RoundTripMs = 2.5 } }); };
        var (_, report) = await RunAsync(new FakeTelescope(), new TestTarget { Codebase = Codebase.GSMounts, ProgId = "ASCOM.GS.Mount1.Telescope" });
        var server = report.Load!.Server!;
        Assert.Equal("MountApi", server.Source);
        Assert.True(reads >= 2);
        Assert.Equal(2.5, server.Last!.Link!.Normal!.Percentile95RoundTripMs);
        Assert.Null(server.Last.Pulses);
        Assert.Contains(server.Notes, n => n.Contains("mount API"));
        Assert.Contains(report.Load.Limits, l => l.Id == "pulse-dispatch-typical-ra" && l.Status == LoadLimitRow.NotMeasured);
    }

    [Fact]
    public async Task An_action_that_fails_or_answers_badly_is_a_note_and_the_run_goes_on()
    {
        var fake = Gs();
        fake.ServerActions["gs.health"] = "not json";
        fake.ServerActions["gs.process"] = "{ \"cpuPercent\": \"x\" }";
        var (_, report) = await RunAsync(fake);
        Assert.Empty(ServerLimitFailures(report));
        var server = report.Load!.Server!;
        Assert.Contains(server.Notes, n => n.Contains("gs.health couldn't be read"));
        Assert.Contains(server.Notes, n => n.Contains("gs.process couldn't be read"));
        Assert.NotNull(server.Last!.Link);
        Assert.Contains(report.Load.Limits, l => l.Id == "health" && l.Status == LoadLimitRow.NotMeasured);
    }

    [Fact]
    public void Working_set_growth_is_measured_after_the_first_hour_and_needs_a_long_run()
    {
        ServerFigures Make(params (double S, double Ws)[] pts) => new() { Source = "gs.* actions", Points = [.. pts.Select(p => new ServerPoint(p.S, null, p.Ws, null, null, null))] };
        Assert.Null(Make((0, 100), (600, 105)).Resolve("workingSetGrowth", 600, 10).Value);
        var grown = Make((0, 100), (3600, 200), (7200, 230)).Resolve("workingSetGrowth", 7200, 10);
        Assert.Equal(15, grown.Value!.Value, 6); // from 200 at the first hour to 230
        Assert.Null(Make().Resolve("somethingNew", 1, 1).Value);
    }

    [Fact]
    public void GS_Mounts_names_are_ASCOM_GS_MountN_Telescope_and_GS_MountN_MountApi()
    {
        Assert.Equal(3, GsMountsNames.SlotOf("ASCOM.GS.Mount3.Telescope"));
        Assert.True(GsMountsNames.IsDriver("ASCOM.GS.Mount3.Telescope"));
        Assert.Equal("ASCOM.GS.Mount5.Telescope", GsMountsNames.DriverFor(5));
        Assert.Equal(["GS.Mount3.MountApi"], GsMountsNames.ApiProgIds("ASCOM.GS.Mount3.Telescope"));
        Assert.False(GsMountsNames.IsDriver("ASCOM.GS.Mounts.Telescope3")); // the earlier name is not used
    }

    [Fact]
    public void Other_progids_are_not_GS_Mounts()
    {
        Assert.False(GsMountsNames.IsDriver("ASCOM.GS.Server.Telescope"));
        Assert.False(GsMountsNames.IsDriver("ASCOM.GS.Mount.Telescope"));
        Assert.Empty(GsMountsNames.ApiProgIds("ASCOM.Simulator.Telescope"));
    }
}
