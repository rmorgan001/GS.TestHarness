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

/// <summary>The Load test's tiers: tier 2 names where a failed limit's delay came from, tier 3 confirms it, and each is a numbered RLT report that follows the one below.</summary>
[Collection("LoadRun")]
public sealed class LoadTierTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "gs-harness-loadtiers-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        LoadRun.OpenOverride = null;
        LoadRun.LengthOverride = null;
        LoadRun.SampleInterval = TimeSpan.FromMinutes(1);
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    private const string Link = """
        { "express": { "averageQueueWaitMs": 0.4, "maximumQueueWaitMs": 1.1, "averageRoundTripMs": 1.1, "percentile95RoundTripMs": 1.9, "maximumRoundTripMs": 6.0, "timeouts": 0, "resyncs": 0, "retries": 0, "lateReplies": 0 },
        "normal": { "averageQueueWaitMs": 0.3, "maximumQueueWaitMs": 1.8, "averageRoundTripMs": 1.2, "percentile95RoundTripMs": 2.0, "maximumRoundTripMs": 4.5, "timeouts": 0, "resyncs": 0, "retries": 0, "lateReplies": 0 } }
        """;

    private const string Health = """[ { "name": "pulseAccuracy", "status": "ok", "value": 1.1, "unit": "ms", "amber": 2, "red": 10, "sinceUtc": "2026-12-19T03:12:44Z", "amberSeconds": 0.0, "redSeconds": 0.0 } ]""";
    private const string Process = """{ "cpuPercent": 6.2, "workingSetMb": 182, "privateMb": 150, "gcPauseMsMax": 1.8, "gcPauseMsTotal": 12, "gen2Collections": 3, "threadPoolQueueLength": 0, "threads": 41, "handles": 612, "uptimeSeconds": 900 }""";

    // Numbers go into the JSON with a point whatever this PC's region says.
    private static string Json(double value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string Pulses(double lockWaitP99, double wakeP99, double dispatchP99) => $$"""
        { "ra": { "count": 412, "refused": 0, "lockWait": { "p50": 0.02, "p95": 0.1, "p99": {{Json(lockWaitP99)}}, "max": {{Json(lockWaitP99 * 1.2)}} }, "wake": { "p50": 0.05, "p95": 0.2, "p99": {{Json(wakeP99)}}, "max": 1.4 },
                  "dispatch": { "p50": 0.6, "p95": 1.3, "p99": {{Json(dispatchP99)}}, "max": {{Json(dispatchP99 * 1.2)}} }, "accuracy": { "p95": 0.4, "max": 1.0 } } }
        """;

    private static FakeTelescope Server(double lockWait, double wake, double dispatch, string? process = null)
    {
        var fake = new FakeTelescope();
        fake.ServerActions["gs.linkstatistics"] = Link;
        fake.ServerActions["gs.pulsetimings"] = Pulses(lockWait, wake, dispatch);
        fake.ServerActions["gs.health"] = Health;
        fake.ServerActions["gs.process"] = process ?? Process;
        fake.ServerActions["gs.metrics.reset"] = "ok";
        return fake;
    }

    private const string Scenario = """
        { "id": "T", "name": "Test", "minutes": 1,
          "clients": [ { "name": "reader", "count": 1, "read": ["RightAscension"], "hz": 10 },
                       { "name": "guider", "count": 1, "pulse": { "every": "250ms", "axes": "both", "ms": [20, 60] } } ],
          "needs": { "motion": true, "mount": "simulator" } }
        """;

    private static readonly TestTarget Target = new() { Codebase = Codebase.GSServer, ProgId = "ASCOM.Fake.Telescope" };
    private static readonly RunOptions Options = new() { AllowMotion = true, SafetyWarnings = true, Mount = MountKind.Simulator, CallTimeoutSeconds = 5 };

    private ReportStore Store => new(Path.Combine(_folder, "Reports"));

    private async Task<int> RunAsync(FakeTelescope fake, LoadArgs args, LoadScenario? scenario = null)
    {
        var number = 0;
        LoadRun.OpenOverride = (_, _) => Task.FromResult<ITimedTelescopeSession>(new DirectSession(fake, Interlocked.Increment(ref number)));
        LoadRun.LengthOverride = TimeSpan.FromSeconds(2.5);
        LoadRun.SampleInterval = TimeSpan.FromSeconds(1);
        scenario ??= LoadScenarios.Parse(Scenario).Scenario!;
        args = args with { LimitsFile = args.LimitsFile ?? StrictLimits() };
        return await LoadRun.RunAsync(Target, Codebase.GSServer, Options, args, scenario, Store, null, GateDecision.Stop);
    }

    // The ladder of follow-ups starts from a limit that fails; the spread and worst-case limits are for information only in the built-in file, so these tests use a copy where they fail.
    private string StrictLimits()
    {
        var path = Path.Combine(_folder, "strict-limits.json");
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(_folder);
            var built = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestFiles", "Load", "limits.json"));
            File.WriteAllText(path, built.Replace(", \"informational\": true", ""));
        }
        return path;
    }

    private static LoadSummary Summary(string pulses, string? process = null, HostFigures? host = null)
    {
        var sample = new ServerSample
        {
            Pulses = System.Text.Json.JsonSerializer.Deserialize<PulseFigures>(pulses, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)),
            Link = System.Text.Json.JsonSerializer.Deserialize<LinkFigures>(Link, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)),
            Process = System.Text.Json.JsonSerializer.Deserialize<ProcessFigures>(process ?? Process, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))
        };
        return new LoadSummary { Server = new ServerFigures { Source = "gs.* actions", Last = sample }, Host = host };
    }

    [Fact]
    public void The_cause_is_the_stage_that_waited_longest()
    {
        Assert.Equal(LoadCause.LockWait, LoadTiers.Analyse(Summary(Pulses(200, 0.5, 205)), "pulse-dispatch-spread-ra").Name);
        Assert.Equal(LoadCause.ThreadWake, LoadTiers.Analyse(Summary(Pulses(0.3, 40, 41)), "pulse-dispatch-spread-ra").Name);
        var gc = Process.Replace("\"gcPauseMsMax\": 1.8", "\"gcPauseMsMax\": 60");
        Assert.Equal(LoadCause.Gc, LoadTiers.Analyse(Summary(Pulses(0.3, 0.5, 61), gc), "pulse-dispatch-spread-ra").Name);
        var cause = LoadTiers.Analyse(Summary(Pulses(0.3, 0.5, 8)), "pulse-dispatch-spread-ra");
        Assert.Equal(LoadCause.Unknown, cause.Name);
        Assert.False(cause.Found);
        Assert.Contains("lock", LoadTiers.Analyse(Summary(Pulses(200, 0.5, 205)), "pulse-dispatch-spread-ra").Fix);
    }

    [Fact]
    public void A_busy_PC_is_the_cause_when_no_stage_waited_and_a_server_without_figures_says_so()
    {
        var host = new HostFigures { PcCpuAvg = 96, ServerCpuAvg = 40 };
        Assert.Equal(LoadCause.Cpu, LoadTiers.Analyse(Summary(Pulses(0.3, 0.5, 6), host: host), "pulse-dispatch-spread-ra").Name);
        var none = LoadTiers.Analyse(new LoadSummary(), "property-get");
        Assert.Equal(LoadCause.Unknown, none.Name);
        Assert.Contains("no figures", none.Evidence);
    }

    [Fact]
    public void Slow_reads_are_traced_to_the_link_not_the_pulse_stages()
    {
        var link = Link.Replace("\"maximumQueueWaitMs\": 1.8", "\"maximumQueueWaitMs\": 30");
        var summary = new LoadSummary { Server = new ServerFigures { Last = new ServerSample { Link = System.Text.Json.JsonSerializer.Deserialize<LinkFigures>(link, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)) } } };
        Assert.Equal(LoadCause.LinkQueue, LoadTiers.Analyse(summary, "property-get").Name);
        Assert.Equal(LoadTiers.PulseFocus, LoadTiers.FocusFor("pulse-accuracy-p95"));
        Assert.Equal(LoadTiers.ReadsFocus, LoadTiers.FocusFor("property-get"));
    }

    [Fact]
    public async Task Tier_2_names_lock_wait_and_tier_3_confirms_it()
    {
        // A server that holds the axis lock for 200 ms: P1's pulse limit fails.
        var fake = Server(lockWait: 200, wake: 0.5, dispatch: 205);
        Assert.Equal(1, await RunAsync(fake, new LoadArgs { Scenario = "T" }));
        var first = Assert.Single(await Store.ListAsync());
        Assert.Equal("1-RLT0001", first.Reference);
        Assert.Contains(first.Results, r => r.Id == "Load.Limit" && r.Member == "pulse-dispatch-spread-ra" && r.Outcome == Outcome.Fail);
        Assert.Equal(2, LoadTiers.Next(first)!.Tier);

        // Tier 2.
        Assert.Equal(1, await RunAsync(fake, new LoadArgs { Scenario = "", Follow = "1-RLT0001" }, new LoadScenario { Id = "follow-up", Name = "Follow-up" }));
        var second = (await Store.LoadAsync("2-RLT0002"))!;
        Assert.Equal(2, second.Options.Tier);
        Assert.Equal("1-RLT0001", second.FollowsUpReference);
        Assert.Equal("F-pulse", second.Load!.ScenarioId);
        var diagnosis = Assert.Single(second.Results, r => r.Id == "Load.Diagnose" && r.Member == "pulse-dispatch-spread-ra");
        Assert.Equal(Outcome.Fail, diagnosis.Outcome);
        Assert.Equal(LoadCause.LockWait, LoadTiers.CauseOf(diagnosis));
        Assert.Contains("200", diagnosis.Message);
        Assert.Contains("axis lock", diagnosis.Message);
        Assert.Contains("No source folder", diagnosis.Actual);
        Assert.Equal(3, LoadTiers.Next(second)!.Tier);

        // Tier 3 re-runs the first run's scenario (found in the user's Load folder), three times.
        var loadFolder = Path.Combine(_folder, "Load");
        Directory.CreateDirectory(loadFolder);
        await File.WriteAllTextAsync(Path.Combine(loadFolder, "T.json"), Scenario);
        Assert.Equal(1, await RunAsync(fake, new LoadArgs { Scenario = "", Follow = "2-RLT0002" }, new LoadScenario { Id = "follow-up", Name = "Follow-up" }));
        var third = (await Store.LoadAsync("3-RLT0003"))!;
        Assert.Equal("T", third.Load!.ScenarioId);
        Assert.Equal("2-RLT0002", third.FollowsUpReference);
        var confirm = Assert.Single(third.Results, r => r.Id == "Load.Confirm" && r.Member == "pulse-dispatch-spread-ra");
        Assert.Equal(Outcome.Fail, confirm.Outcome);
        Assert.Contains("Confirmed: lock wait", confirm.Message);
        Assert.Contains("3 of 3 runs failed", confirm.Message);
        var summary = Assert.Single(third.Results, r => r.Id == "Load.Summary");
        Assert.Equal(Outcome.Fail, summary.Outcome);
        Assert.Contains("run 3 times", summary.Message);
        Assert.Contains("lock", summary.Fix);
        Assert.Null(LoadTiers.Next(third));
        Assert.Equal(3, (await Store.ListAsync()).Count);   // the repeats are not reports of their own
    }

    [Fact]
    public async Task A_follow_up_is_refused_for_a_run_with_nothing_to_follow_or_the_wrong_tier()
    {
        var fake = Server(0.1, 0.1, 1.0);
        Assert.Equal(0, await RunAsync(fake, new LoadArgs { Scenario = "T" }));
        Assert.Equal(2, await RunAsync(fake, new LoadArgs { Scenario = "", Follow = "1-RLT0001" }, new LoadScenario { Id = "x", Name = "x" }));
        Assert.Equal(2, await RunAsync(fake, new LoadArgs { Scenario = "", Follow = "1-RLT0099" }, new LoadScenario { Id = "x", Name = "x" }));
        Assert.Equal("a tier 3 run follows up a tier 2 run, but report 1-RLT0001 is tier 1.", LoadTiers.Problem(3, (await Store.LoadAsync("1-RLT0001"))!));
        Assert.Contains("run tier 1 first", LoadTiers.Problem(2, null));
    }

    [Fact]
    public void Tier_2_reviews_the_code_where_the_source_is_set()
    {
        var root = Path.Combine(_folder, "src");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "Telescope.cs"), "class T {\n  readonly object _gate = new();\n  public void PulseGuide(int d, int ms) {\n    lock (_gate) { Send(d, ms); }\n  }\n}\n");
        var locator = new SourceLocator(new Dictionary<Codebase, CodebaseOptions> { [Codebase.GSServer] = new() { Root = root } }, "");
        var lines = LoadTiers.ReviewCode(locator, Codebase.GSServer, LoadCause.LockWait);
        Assert.NotNull(lines);
        Assert.Contains(lines!, l => l.Contains("lock (_gate)") && l.StartsWith("Telescope.cs:4"));
        Assert.Null(LoadTiers.ReviewCode(SourceLocator.None, Codebase.GSServer, LoadCause.LockWait));
    }
}
