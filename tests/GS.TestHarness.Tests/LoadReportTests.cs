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

/// <summary>A Load run's report: built from the run, saved as an RLT report, written as Markdown, and what --run Load exits with.</summary>
[Collection("LoadRun")] // --run Load takes its clients from one static override
public sealed class LoadReportTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "gs-harness-loadreport-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        LoadRun.OpenOverride = null;
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    private const string Scenario = """
        { "id": "T", "name": "Test", "minutes": 1,
          "clients": [ { "name": "reader", "count": 2, "read": ["RightAscension", "Declination"], "hz": 10 },
                       { "name": "guider", "count": 1, "pulse": { "every": "250ms", "axes": "both", "ms": [20, 60] } } ],
          "needs": { "motion": true, "mount": "simulator" } }
        """;

    private async Task<(int Exit, ReportStore Store, string Markdown)> RunAsync(FakeTelescope fake, string scenarioJson = Scenario, bool motion = true, int? clients = null)
    {
        var store = new ReportStore(Path.Combine(_folder, "Reports"));
        var number = 0;
        LoadRun.OpenOverride = (_, _) => Task.FromResult<ITimedTelescopeSession>(new DirectSession(fake, Interlocked.Increment(ref number)));
        var scenario = LoadScenarios.Parse(scenarioJson).Scenario!;
        var md = Path.Combine(_folder, "report.md");
        var args = new LoadArgs { Scenario = "T", Minutes = null, Clients = clients };
        var options = new RunOptions { AllowMotion = motion, SafetyWarnings = true, Mount = MountKind.Simulator, CallTimeoutSeconds = 5 };
        // 2 s, not a minute.
        var shortScenario = scenario with { Minutes = 2.0 / 60 };
        var exit = await LoadRun.RunAsync(new TestTarget { Codebase = Codebase.GSServer, ProgId = "ASCOM.Fake.Telescope" }, Codebase.GSServer, options, args, shortScenario, store, md, GateDecision.Stop);
        return (exit, store, File.Exists(md) ? await File.ReadAllTextAsync(md) : "");
    }

    [Fact]
    public async Task A_clean_run_saves_an_RLT_report_with_its_figures_and_a_csv_and_exits_0()
    {
        var (exit, store, markdown) = await RunAsync(new FakeTelescope());
        Assert.Equal(0, exit);
        var report = Assert.Single(await store.ListAsync());
        Assert.Equal(TestKind.Load, report.Kind);
        Assert.Equal("1-RLT0001", report.Reference);
        Assert.Equal("T", report.Load!.ScenarioId);
        Assert.Contains(report.Load.Members, m => m.Member == "RightAscension" && m.Calls > 20 && m.ServiceP99 < 50);
        Assert.Contains(report.Load.Members, m => m.Member == "PulseGuide");
        Assert.NotEmpty(report.Load.Pulses);
        Assert.Contains(report.Results, r => r.Id == "Load.Run" && r.Outcome == Outcome.Info);
        Assert.DoesNotContain(report.Results, r => r.Outcome is Outcome.Fail or Outcome.Error);

        // Saved, loaded back by reference, with its Load figures; the CSV of every call is beside it.
        var back = (await store.LoadAsync("1-RLT0001"))!;
        Assert.Equal(report.Load.Members.Count, back.Load!.Members.Count);
        Assert.Equal(report.Load.CsvFile, back.Load.CsvFile);
        var csv = Path.Combine(store.Folder, report.Load.CsvFile!);
        Assert.True(File.Exists(csv));
        Assert.Equal(report.Load.CsvRows, (await File.ReadAllLinesAsync(csv)).Length - 1);

        Assert.Contains("# Load test:", markdown);
        Assert.Contains("| RightAscension |", markdown);
        Assert.Contains("Pulse lengths as the client saw them", markdown);
        Assert.Contains(report.Load.CsvFile!, markdown);

        // Deleting the report takes its CSV with it.
        store.Delete(report.Id);
        Assert.False(File.Exists(csv));
    }

    [Fact]
    public async Task Calls_that_fail_make_a_failed_report_and_exit_1()
    {
        // Every PulseGuide fails with a driver error: a real failure, not a refusal.
        var (exit, store, markdown) = await RunAsync(new FakeTelescope(Defect.PulseGuideFails));
        Assert.Equal(1, exit);
        var report = Assert.Single(await store.ListAsync());
        var failed = Assert.Single(report.Results, r => r.Outcome == Outcome.Fail);
        Assert.Equal(("Load.Errors", "PulseGuide"), (failed.Id, failed.Member));
        Assert.Contains("DriverException", failed.Actual);
        Assert.Contains("Errors:", markdown);
    }

    [Fact]
    public async Task Pulses_the_mount_refuses_are_counted_as_refused_not_as_errors_and_are_left_out_of_the_timings()
    {
        // ASCOM lets PulseGuide refuse with InvalidOperationException (slewing, not tracking, or a pulse already running).
        // Here tracking is off and can't be turned on, so every pulse is refused.
        var fake = new FakeTelescope(Defect.TrackingSetWhenCantSet);
        await using (var setup = new DirectSession(fake, 90))
        {
            await setup.ConnectClientAsync(TimeSpan.FromSeconds(5));
            await setup.RunAsync(t => t.Tracking = false, TimeSpan.FromSeconds(5));
        }
        var (exit, store, _) = await RunAsync(fake);
        var report = Assert.Single(await store.ListAsync());
        Assert.True(exit == 0, string.Join("; ", report.Results.Where(r => r.Outcome is Outcome.Fail or Outcome.Error).Select(r => $"{r.Id} {r.Member}: {r.Message}")));
        Assert.DoesNotContain(report.Results, r => r.Id == "Load.Errors");
        var info = Assert.Single(report.Results, r => r.Id == "Load.Refused");
        Assert.Equal(("PulseGuide", Outcome.Info), (info.Member, info.Outcome));
        Assert.Contains("not tracking", info.Actual);
        var row = report.Load!.Members.Single(m => m.Member == "PulseGuide");
        Assert.True(row.Refused > 0);
        Assert.Equal(0, row.Errors);
        Assert.Equal(0, row.ServiceP99);   // a refusal isn't a pulse start, so it isn't timed with the pulses that were made
    }

    [Fact]
    public async Task A_scenario_that_moves_the_mount_is_refused_without_motion_and_nothing_is_saved()
    {
        var (exit, store, _) = await RunAsync(new FakeTelescope(), motion: false);
        Assert.Equal(2, exit);
        Assert.Empty(await store.ListAsync());
    }

    [Fact]
    public async Task A_mount_already_slewing_stops_the_run_before_any_client_is_made()
    {
        var fake = new FakeTelescope();
        await using (var setup = new DirectSession(fake, 90))
        {
            await setup.ConnectClientAsync(TimeSpan.FromSeconds(5));
            await setup.RunAsync(t => t.MoveAxis(ASCOM.Common.DeviceInterfaces.TelescopeAxis.Primary, 1), TimeSpan.FromSeconds(5));
        }
        var (exit, store, _) = await RunAsync(fake);
        Assert.Equal(3, exit); // the default gate policy is Stop
        Assert.Empty(await store.ListAsync());
    }

    [Fact]
    public async Task Follow_up_and_the_emulator_are_refused_until_they_exist()
    {
        var store = new ReportStore(Path.Combine(_folder, "Reports"));
        var scenario = LoadScenarios.Parse(Scenario).Scenario!;
        foreach (var args in new[]
        {
            new LoadArgs { Scenario = "T", Follow = "1-RLT0001" }
        })
            Assert.Equal(2, await LoadRun.RunAsync(new TestTarget(), Codebase.GSServer, new RunOptions(), args, scenario, store, null, GateDecision.Stop));
    }

    [Fact]
    public async Task A_bad_limits_file_or_compare_reference_is_refused_before_anything_connects()
    {
        var store = new ReportStore(Path.Combine(_folder, "Reports"));
        Directory.CreateDirectory(_folder);
        var bad = Path.Combine(_folder, "bad.json");
        await File.WriteAllTextAsync(bad, "{ \"limits\": [ { \"id\": \"a\", \"max\": 0, \"percentile\": 42 } ] }");
        var scenario = LoadScenarios.Parse(Scenario).Scenario! with { Minutes = 2.0 / 60 };
        var opened = 0;
        LoadRun.OpenOverride = (_, _) => { opened++; throw new InvalidOperationException("must not connect"); };
        var options = new RunOptions { AllowMotion = true, Mount = MountKind.Simulator };
        var target = new TestTarget { Codebase = Codebase.GSServer, ProgId = "ASCOM.Fake.Telescope" };
        foreach (var args in new[]
        {
            new LoadArgs { Scenario = "T", LimitsFile = bad },
            new LoadArgs { Scenario = "T", LimitsFile = Path.Combine(_folder, "missing.json") },
            new LoadArgs { Scenario = "T", Compare = "1-RLT0099" }
        })
            Assert.Equal(2, await LoadRun.RunAsync(target, Codebase.GSServer, options, args, scenario, store, null, GateDecision.Stop));
        Assert.Equal(0, opened);
    }

    [Fact]
    public async Task A_run_is_judged_by_the_limits_and_a_slow_property_fails_it()
    {
        var fake = new FakeTelescope { Delays = { Members = { ["RightAscension"] = TimeSpan.FromMilliseconds(25) } } };
        var (exit, store, markdown) = await RunAsync(fake);
        Assert.Equal(1, exit);
        var report = Assert.Single(await store.ListAsync());
        var property = Assert.Single(report.Results, r => r.Id == "Load.Limit" && r.Member == "property-get");
        Assert.Equal(Outcome.Fail, property.Outcome);
        Assert.Contains("RightAscension", report.Load!.Limits.Single(l => l.Id == "property-get").Measured);
        // The limits that need the server, the emulator or the process are skipped as not measured, not passed.
        Assert.Equal(Outcome.Skipped, report.Results.Single(r => r.Member == "pulse-dispatch-typical-ra").Outcome);
        Assert.Contains(report.Load.Limits, l => l.Id == "process-cpu" && l.Status == LoadLimitRow.NotMeasured);
        Assert.DoesNotContain(report.Load.Limits, l => l.Id == "cold-start"); // S9's
        Assert.Contains("| Property get, client on the same PC |", markdown);
        Assert.Contains("fail |", report.Load.ResultsRow);
        Assert.StartsWith("| T |", report.Load.ResultsRow);
    }

    [Fact]
    public async Task A_second_run_of_the_scenario_is_compared_with_the_first_and_a_chosen_report_can_be_named()
    {
        var (_, store, _) = await RunAsync(new FakeTelescope());
        var first = Assert.Single(await store.ListAsync());
        Assert.Null(first.Load!.Comparison);

        // The same scenario again: compared with the earlier run, here slower.
        var slow = new FakeTelescope { Delays = { Members = { ["RightAscension"] = TimeSpan.FromMilliseconds(25) } } };
        var scenario = LoadScenarios.Parse(Scenario).Scenario! with { Minutes = 2.0 / 60 };
        var number = 0;
        LoadRun.OpenOverride = (_, _) => Task.FromResult<ITimedTelescopeSession>(new DirectSession(slow, Interlocked.Increment(ref number)));
        var options = new RunOptions { AllowMotion = true, SafetyWarnings = true, Mount = MountKind.Simulator, CallTimeoutSeconds = 5 };
        var target = new TestTarget { Codebase = Codebase.GSServer, ProgId = "ASCOM.Fake.Telescope" };
        await LoadRun.RunAsync(target, Codebase.GSServer, options, new LoadArgs { Scenario = "T" }, scenario, store, null, GateDecision.Stop);
        var second = (await store.ListAsync()).Single(r => r.Id != first.Id);
        var cmp = Assert.IsType<LoadComparison>(second.Load!.Comparison);
        Assert.Equal(first.Id, cmp.BaselineId);
        Assert.Contains(cmp.Rows, r => r.Member == "RightAscension" && r.Figure == "service p99" && r.Verdict == "slower");
        Assert.Contains(cmp.LimitChanges, c => c.Contains("pass → fail"));

        // --compare names one; the first run was before any comparison existed, so ask for it by reference.
        await LoadRun.RunAsync(target, Codebase.GSServer, options, new LoadArgs { Scenario = "T", Compare = first.Reference }, scenario, store, null, GateDecision.Stop);
        var third = (await store.ListAsync()).OrderByDescending(r => r.Started).First();
        Assert.Equal(first.Id, third.Load!.Comparison!.BaselineId);
    }
}
