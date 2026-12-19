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

/// <summary>The guided mode of the real-mount scenarios: setup first, prompts with a time to be done, and a lost link judged from the client's own record.</summary>
[Collection("LoadRun")]
public sealed class LoadGuidedTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "gs-harness-guided-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        LoadRun.OpenOverride = null;
        LoadRun.LengthOverride = null;
        LoadRun.PrompterOverride = null;
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    private sealed class Script(Func<string, TimeSpan, Task<bool>> answer) : ILoadPrompter
    {
        public List<string> Asked { get; } = [];
        public Task<bool> AskAsync(string text, TimeSpan wait, CancellationToken token) { lock (Asked) Asked.Add(text); return answer(text, wait); }
    }

    [Fact]
    public void Cameras_are_read_and_a_real_mount_scenario_needs_its_setup_first()
    {
        var (cameras, problem) = LoadGuided.ParseCameras("imaging1=ZWO ASI2600; guide=ASI120");
        Assert.Null(problem);
        Assert.Equal("ZWO ASI2600", cameras["imaging1"]);
        Assert.NotNull(LoadGuided.ParseCameras("imaging1").Problem);

        var scenario = new LoadScenario { Id = "S11", Needs = new LoadNeeds { Mount = "real", Cameras = ["imaging1", "guide"] } };
        Assert.Contains("USB topology", LoadGuided.SetupProblem(scenario, "  ", cameras));
        Assert.Contains("imaging2", LoadGuided.SetupProblem(scenario with { Needs = scenario.Needs with { Cameras = ["imaging1", "imaging2"] } }, "powered hub, port 3", cameras));
        Assert.Null(LoadGuided.SetupProblem(scenario, "powered hub, port 3", cameras));
        Assert.Null(LoadGuided.SetupProblem(new LoadScenario { Id = "S5" }, null, null));
    }

    private static readonly LoadPromptRecord Unplug = new("Unplug", "outage", 10, 12);
    private static readonly LoadPromptRecord Replug = new("Plug in", "recovery", 20, 21);

    [Fact]
    public void A_lost_link_is_judged_by_when_calls_failed_and_when_they_answered_again()
    {
        var good = LoadGuided.Judge([Unplug, Replug], [new LoadOutage("imaging 1", 12.4, 22.5)]).ToList();
        Assert.Equal(Outcome.Pass, good.Single(g => g.Member.StartsWith("outage")).Outcome);
        Assert.Equal(Outcome.Pass, good.Single(g => g.Member.StartsWith("recovery")).Outcome);
        Assert.Equal(Outcome.Skipped, good.Single(g => g.Member == "safe-stop").Outcome);

        var late = LoadGuided.Judge([Unplug], [new LoadOutage("imaging 1", 15.5, 22)]).First();
        Assert.Equal(Outcome.Fail, late.Outcome);                         // failed 3.5 s after Done: over 2 s
        var none = LoadGuided.Judge([Unplug], []).First();
        Assert.Equal(Outcome.Fail, none.Outcome);
        Assert.Contains("stale", none.Message);

        var never = LoadGuided.Judge([Replug], [new LoadOutage("imaging 1", 13, null)]).First();
        Assert.Equal(Outcome.Fail, never.Outcome);
        Assert.Contains("never recovered", never.Message);
        var slow = LoadGuided.Judge([Replug], [new LoadOutage("imaging 1", 13, 60)]).First();
        Assert.Equal(Outcome.Fail, slow.Outcome);                         // 39 s after Done: over 30 s

        var missed = LoadGuided.Judge([Unplug with { DoneSeconds = null }], []).First();
        Assert.Equal(Outcome.Skipped, missed.Outcome);
    }

    private async Task<RunReport> RunAsync(FakeTelescope fake, ILoadPrompter prompter, string scenarioJson, string? usb = null)
    {
        var store = new ReportStore(Path.Combine(_folder, "Reports"));
        var number = 0;
        LoadRun.OpenOverride = (_, _) => Task.FromResult<ITimedTelescopeSession>(new DirectSession(fake, Interlocked.Increment(ref number)));
        LoadRun.PrompterOverride = prompter;
        LoadRun.LengthOverride = TimeSpan.FromSeconds(5);
        var scenario = LoadScenarios.Parse(scenarioJson).Scenario!;
        var options = new RunOptions { AllowMotion = false, SafetyWarnings = true, Mount = MountKind.Simulator, CallTimeoutSeconds = 5 };
        var outcome = await LoadRun.ExecuteAsync(new LoadRunPlan(new TestTarget { Codebase = Codebase.GSServer, ProgId = "ASCOM.Fake.Telescope" }, Codebase.GSServer, options,
            new LoadArgs { Scenario = "T", UsbTopology = usb }, scenario, store) { Prompter = prompter }, _ => Task.FromResult(GateDecision.Proceed), null, null, CancellationToken.None);
        return outcome.Report ?? throw new InvalidOperationException(outcome.Failure);
    }

    private const string Scenario = """
        { "id": "T", "name": "Unplug", "minutes": 1,
          "clients": [ { "name": "reader", "count": 1, "read": ["RightAscension"], "hz": 20 } ],
          "events": [ { "at": "1s", "do": "prompt", "expect": "outage", "text": "Unplug now" },
                      { "at": "3s", "do": "prompt", "expect": "recovery", "text": "Plug in now" },
                      { "at": "4s", "do": "prompt", "text": "Start exposures" } ],
          "needs": { "motion": false, "mount": "simulator" } }
        """;

    [Fact]
    public async Task A_run_asks_each_step_and_lines_the_clients_failing_up_with_them()
    {
        var fake = new FakeTelescope();
        var prompter = new Script(async (text, _) =>
        {
            if (text == "Unplug now") { fake.LinkOut = true; await Task.Delay(300); return true; }
            if (text == "Plug in now") { fake.LinkOut = false; await Task.Delay(300); return true; }
            return false;       // the third step is missed
        });
        var report = await RunAsync(fake, prompter, Scenario);
        Assert.Equal(["Unplug now", "Plug in now", "Start exposures"], prompter.Asked);
        var load = report.Load!;
        Assert.Equal(3, load.Prompts.Count);
        Assert.NotNull(load.Prompts[0].DoneSeconds);
        Assert.True(load.Prompts[2].Missed);
        Assert.NotEmpty(load.Outages);
        Assert.Contains(report.Results, r => r.Id == "Load.Recovery" && r.Member.StartsWith("outage") && r.Outcome == Outcome.Pass);
        Assert.Contains(report.Results, r => r.Id == "Load.Recovery" && r.Member.StartsWith("recovery") && r.Outcome == Outcome.Pass);
        Assert.Contains(report.Results, r => r.Id == "Load.Prompt" && r.Outcome == Outcome.Warning && r.Message.Contains("Start exposures"));
        Assert.Contains("### Prompts", ReportStore.ToMarkdown(report));
    }

    [Fact]
    public async Task A_link_that_never_comes_back_fails_the_recovery()
    {
        var fake = new FakeTelescope();
        var prompter = new Script(async (text, _) =>
        {
            if (text == "Unplug now") fake.LinkOut = true;
            await Task.Delay(200);
            return text != "Start exposures";
        });
        var report = await RunAsync(fake, prompter, Scenario);
        var recovery = Assert.Single(report.Results, r => r.Id == "Load.Recovery" && r.Member.StartsWith("recovery"));
        Assert.Equal(Outcome.Fail, recovery.Outcome);
        Assert.Contains("never recovered", recovery.Message);
    }

    [Fact]
    public async Task A_real_mount_run_wont_start_until_its_setup_is_filled_in()
    {
        var real = Scenario.Replace("\"mount\": \"simulator\"", "\"mount\": \"real\", \"cameras\": [\"imaging1\"]");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(new FakeTelescope(), new Script((_, _) => Task.FromResult(true)), real));
        Assert.Contains("USB topology", ex.Message);
        ex = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(new FakeTelescope(), new Script((_, _) => Task.FromResult(true)), real, usb: "hub"));
        Assert.Contains("imaging1", ex.Message);
    }

    [Fact]
    public void The_S15_scenario_loads_and_expects_an_outage_then_a_recovery()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestFiles", "Load", "S15.json");
        var scenario = LoadScenarios.Parse(File.ReadAllText(path)).Scenario!;
        Assert.Equal("real", scenario.Needs.Mount);
        // The mount's lead, then the shared hub: two outages, each followed by a recovery.
        Assert.Equal(["outage", "recovery", "outage", "recovery"], scenario.Events.Select(e => e.Expect));
    }
}
