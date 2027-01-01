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
using GS.TestHarness.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GS.TestHarness.Tests;

/// <summary>The Load Test tab: a Load run goes through <see cref="RunService"/> (one run at a time, Stop, progress), and each test's lists show only its own runs.</summary>
[Collection("LoadRun")] // the run takes its clients from one static override
public sealed class LoadTabTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "GS.TestHarness.LoadTabTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        LoadRun.OpenOverride = null;
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    private (RunService Run, ReportStore Store) Create()
    {
        var store = new ReportStore(Path.Combine(_folder, "Reports"));
        var servers = new ServerList(Path.Combine(_folder, "servers.json"), null, NullLogger<ServerList>.Instance);
        var fake = new FakeTelescope();
        var number = 0;
        LoadRun.OpenOverride = (_, _) => Task.FromResult<ITimedTelescopeSession>(new DirectSession(fake, Interlocked.Increment(ref number)));
        var run = new RunService(new TestRunner(SourceLocator.None), store, new HomeService(NullLogger<HomeService>.Instance),
            new SuggestionStore(store), new ConnectionService(NullLogger<ConnectionService>.Instance), servers, NullLogger<RunService>.Instance);
        return (run, store);
    }

    private static LoadScenario Scenario(double seconds) => LoadScenarios.Parse("""
        { "id": "T", "name": "Test", "minutes": 1,
          "clients": [ { "name": "reader", "count": 2, "read": ["RightAscension"], "hz": 10 } ],
          "needs": { "motion": false, "mount": "simulator" } }
        """).Scenario! with { Minutes = seconds / 60 };

    private static readonly TestTarget Target = new() { Codebase = Codebase.GSServer, ProgId = "ASCOM.Fake.Telescope" };

    private static Task Finished(RunService run)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        run.Changed += () => { if (!run.IsRunning) done.TrySetResult(); };
        return done.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task A_load_run_started_on_the_service_is_saved_with_progress_and_its_kind()
    {
        var (run, store) = Create();
        var progress = 0;
        run.Changed += () => { if (run.LoadProgress is not null) progress++; };
        var finished = Finished(run);
        Assert.True(run.StartLoad(Target, Codebase.GSServer, new RunOptions { CallTimeoutSeconds = 5 }, new LoadArgs { Scenario = "T" }, Scenario(2)));
        Assert.True(run.IsRunning);
        Assert.Equal(TestKind.Load, run.Kind);
        // One run at a time: a second start is refused while the first goes on.
        Assert.False(run.StartLoad(Target, Codebase.GSServer, new RunOptions(), new LoadArgs { Scenario = "T" }, Scenario(2)));
        await finished;

        var report = Assert.IsType<RunReport>(run.LastReport);
        Assert.Equal(TestKind.Load, report.Kind);
        Assert.NotNull(await store.LoadAsync(report.Id));
        Assert.Contains(report.Load!.Members, m => m.Member == "RightAscension" && m.Calls > 5);
        Assert.True(progress > 0);
        Assert.Equal("Finished and saved.", run.Status);
    }

    [Fact]
    public async Task Stop_ends_a_load_run_and_the_partial_report_is_saved()
    {
        var (run, store) = Create();
        var finished = Finished(run);
        // Stop when the run says its load is under way, not after a fixed wait.
        var underWay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        run.Changed += () => { if (run.LoadProgress is not null) underWay.TrySetResult(); };
        Assert.True(run.StartLoad(Target, Codebase.GSServer, new RunOptions { CallTimeoutSeconds = 5 }, new LoadArgs { Scenario = "T" }, Scenario(60)));
        await underWay.Task.WaitAsync(TimeSpan.FromSeconds(30));
        run.Stop();
        await finished;
        var report = Assert.IsType<RunReport>(run.LastReport);
        Assert.True(report.Cancelled);
        Assert.NotNull(await store.LoadAsync(report.Id));
    }

    [Fact]
    public void A_load_runs_failed_findings_become_reviews_and_summary_areas_in_its_own_list()
    {
        var report = new RunReport
        {
            Id = "L1", Test = TestKind.Load, Target = Target, Options = new RunOptions(), Started = DateTimeOffset.Now,
            Results =
            {
                new CheckResult { Id = "Load.Errors", Group = "Load", Member = "PulseGuide", Outcome = Outcome.Fail, Message = "12 calls failed" },
                new CheckResult { Id = "Load.Run", Group = "Load", Member = "Run", Outcome = Outcome.Info, Message = "ran" }
            }
        };
        var runs = RunPageState.Shown([report], TestKind.Load);
        var set = RecommendationBuilder.Build(runs);
        Assert.Contains(set.Recommendations, r => r.Id == "Load.Errors" && r.Member == "PulseGuide");
        Assert.NotNull(RunGroups.Find(RunGroups.Build(runs), RunGroups.Build(runs)[0].Key));
        Assert.Equal("load/", RunPageState.PrefixOf(TestKind.Load));
    }

    [Fact]
    public void Each_tests_list_shows_only_its_own_runs()
    {
        RunReport Make(TestKind kind) => new()
        {
            Id = kind.ToString(), Test = kind, Target = Target, Options = new RunOptions(), Started = DateTimeOffset.Now,
            ConformULog = kind == TestKind.ConformU ? "x.txt" : null
        };
        var all = new[] { Make(TestKind.Conformance), Make(TestKind.ConformU), Make(TestKind.Load) };
        Assert.Equal(["Load"], RunPageState.Shown(all, TestKind.Load).Select(r => r.Id));
        Assert.Equal(["Conformance"], RunPageState.Shown(all, false).Select(r => r.Id));
        Assert.Equal(["ConformU"], RunPageState.Shown(all, true).Select(r => r.Id));
        Assert.Equal(TestKind.Load, RunPageState.KindOfPage("load/reports"));
        Assert.Equal(RunPageTab.Load, RunPageState.TabOf(TestKind.Load));
    }
}
