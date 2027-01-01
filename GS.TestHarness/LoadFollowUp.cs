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

using System.Text;
using GS.TestHarness.Engine;

namespace GS.TestHarness;

/// <summary>
/// The Load test's tiers 2 and 3 (see <see cref="LoadTiers"/>). Each makes its focused or repeated runs through <see cref="LoadRun.ExecuteAsync"/>
/// without saving them, and saves one report: the last run's, with the tier's findings added.
/// </summary>
internal static class LoadFollowUp
{
    public static async Task<LoadOutcome> ExecuteAsync(LoadRunPlan plan, Func<IReadOnlyList<string>, Task<GateDecision>> askGate,
        Action<string>? status, Action<LoadProgress>? progress, CancellationToken token)
    {
        var from = plan.FollowsUp!;
        var tier = from.Options.Tier + 1;
        if (LoadTiers.Problem(tier, from) is { } problem) return new LoadOutcome { Failure = $"Can't run tier {tier}: {problem}", BadOptions = true };
        var options = plan.Options with { Tier = tier, FollowsUp = from.Id };
        status?.Invoke($"Tier {tier}, following up {from.Reference}…");
        var outcome = tier == 2
            ? await Tier2Async(plan with { Options = options }, from, askGate, status, progress, token)
            : await Tier3Async(plan with { Options = options }, from, askGate, status, progress, token);
        if (outcome.Failure is not null || outcome.Report is null || outcome.StoppedAtGate) return outcome;
        try
        {
            await plan.Store.SaveAsync(outcome.Report);
            return outcome;
        }
        catch (Exception ex)
        {
            return new LoadOutcome { Report = outcome.Report, Result = outcome.Result, SaveError = $"The report couldn't be saved to {plan.Store.Folder}: {ex.Message}" };
        }
    }

    private static CheckResult Make(string id, string member, Outcome outcome, string message, string? expected = null, string? actual = null, string? fix = null)
        => new() { Id = id, Group = "Load", Member = member, Outcome = outcome, Message = message, Expected = expected, Actual = actual, Fix = fix, Weight = TestWeights.Of(id) };

    private static async Task<(LoadScenario? Scenario, string? Problem)> ScenarioAsync(LoadPlanFiles files, string id)
    {
        if (files.Find(id + ".json") is not { } file) return (null, $"the scenario file {id}.json isn't in the built-in Load files or in your Load folder: put it there to follow up its run.");
        var (scenario, problems) = await LoadScenarios.LoadAsync(file.Path);
        return scenario is null ? (null, string.Join(" ", problems)) : (scenario, null);
    }

    // ---------- Tier 2 ----------

    private static async Task<LoadOutcome> Tier2Async(LoadRunPlan plan, RunReport from, Func<IReadOnlyList<string>, Task<GateDecision>> askGate,
        Action<string>? status, Action<LoadProgress>? progress, CancellationToken token)
    {
        var files = new LoadPlanFiles(LoadFiles.For(plan.Store));
        var findings = new List<CheckResult>();
        LoadOutcome? main = null;
        foreach (var group in LoadTiers.Problems(from).GroupBy(p => LoadTiers.FocusFor(p.Member)))
        {
            var (scenario, why) = await ScenarioAsync(files, group.Key);
            if (scenario is null) return new LoadOutcome { Failure = why, BadOptions = true };
            if (LoadCli.CheckScenario(scenario, plan.Options.AllowMotion, plan.Options.Mount) is { } mismatch)
                return new LoadOutcome { Failure = $"{mismatch} (tier 2 runs {scenario.Id} for {string.Join(", ", group.Select(g => g.Member))}.)", BadOptions = true };
            status?.Invoke($"Tier 2: {scenario.Id} for {string.Join(", ", group.Select(g => g.Member))}…");
            var args = plan.Args with { Scenario = scenario.Id, Compare = null, Follow = null };
            var outcome = await LoadRun.ExecuteAsync(plan with { Scenario = scenario, Args = args, Save = false, FollowsUp = null }, askGate, status, progress, token);
            if (outcome.Failure is not null || outcome.StoppedAtGate || outcome.Report?.Load is not { } focus) return outcome;
            main ??= outcome;
            foreach (var problem in group)
            {
                var again = focus.Limits.FirstOrDefault(l => l.Id == problem.Member);
                var reproduced = again?.Status == LoadLimitRow.Fail;
                var cause = LoadTiers.Analyse(reproduced ? focus : from.Load!, problem.Member);
                var code = LoadTiers.ReviewCode(plan.Source, plan.Server, cause.Name);
                var where = reproduced ? $"{scenario.Id} failed it again ({again!.Measured} against {again.Limit})"
                    : again?.Status == LoadLimitRow.Pass ? $"{scenario.Id} didn't reproduce it ({again.Measured} against {again.Limit}); the cause is read from the first run's figures"
                    : $"{scenario.Id} doesn't judge this limit; the cause is read from the first run's figures";
                findings.Add(Make("Load.Diagnose", problem.Member, reproduced ? Outcome.Fail : Outcome.Warning,
                    $"Cause: {cause.Name}. {cause.Evidence} {char.ToUpperInvariant(where[0])}{where[1..]}.",
                    expected: $"Tier 1 ({from.Reference}) failed {problem.Message}",
                    actual: code is null ? "No source folder is set for this server, so the code wasn't reviewed."
                        : code.Count == 0 ? "No code near PulseGuide matched what this cause looks for."
                        : "Code to look at:" + Environment.NewLine + string.Join(Environment.NewLine, code),
                    fix: cause.Found ? cause.Fix : cause.Fix));
            }
        }
        if (main?.Report is null || main.Result is null) return new LoadOutcome { Failure = "Tier 2 had nothing to run.", BadOptions = true };
        main.Report.Results.AddRange(findings);
        return main;
    }

    // ---------- Tier 3 ----------

    private static async Task<LoadOutcome> Tier3Async(LoadRunPlan plan, RunReport from, Func<IReadOnlyList<string>, Task<GateDecision>> askGate,
        Action<string>? status, Action<LoadProgress>? progress, CancellationToken token)
    {
        var first = from.Options.FollowsUp is { } up ? await plan.Store.LoadAsync(up) : null;
        var scenarioId = first?.Load?.ScenarioId;
        if (scenarioId is null) return new LoadOutcome { Failure = $"The tier 1 run behind {from.Reference} isn't saved any more, so its scenario isn't known.", BadOptions = true };
        var (scenario, why) = await ScenarioAsync(new LoadPlanFiles(LoadFiles.For(plan.Store)), scenarioId);
        if (scenario is null) return new LoadOutcome { Failure = why, BadOptions = true };
        if (LoadCli.CheckScenario(scenario, plan.Options.AllowMotion, plan.Options.Mount) is { } mismatch)
            return new LoadOutcome { Failure = mismatch, BadOptions = true };

        var capped = plan.Args.Minutes is null && scenario.Length > LoadTiers.RepeatLength;
        var minutes = plan.Args.Minutes ?? Math.Max(1, (int)Math.Ceiling(Math.Min(scenario.Minutes, LoadTiers.RepeatLength.TotalMinutes))); // whole minutes, and never none
        var causes = LoadTiers.Problems(from).Select(p => (Limit: p.Member, Cause: LoadTiers.CauseOf(p) ?? LoadCause.Unknown)).ToList();

        var runs = new List<LoadOutcome>();
        for (var i = 1; i <= LoadTiers.Repeats; i++)
        {
            status?.Invoke($"Tier 3: {scenario.Id}, run {i} of {LoadTiers.Repeats} ({minutes} min)…");
            var args = plan.Args with { Scenario = scenario.Id, Minutes = minutes, Follow = null };
            var outcome = await LoadRun.ExecuteAsync(plan with { Scenario = scenario, Args = args, Save = false, FollowsUp = null }, askGate, status, progress, token);
            if (outcome.Failure is not null || outcome.StoppedAtGate || outcome.Report?.Load is null) return runs.Count == 0 ? outcome : outcome with { Report = null };
            runs.Add(outcome);
            if (outcome.Report.Cancelled) break;
        }

        var findings = new List<CheckResult>();
        var confirmed = new List<(string Limit, LoadCause Cause)>();
        var notConfirmed = new List<string>();
        foreach (var (limit, expected) in causes)
        {
            var rows = runs.Select(r => r.Report!.Load!.Limits.FirstOrDefault(l => l.Id == limit)).ToList();
            var failed = runs.Where((r, i) => rows[i]?.Status == LoadLimitRow.Fail).ToList();
            var seen = failed.Select(r => LoadTiers.Analyse(r.Report!.Load!, limit)).ToList();
            var same = seen.Count(c => string.Equals(c.Name, expected, StringComparison.OrdinalIgnoreCase));
            var worst = rows.Where(r => r?.Measured is not null).Select(r => r!.Measured!).ToList();
            var text = $"{failed.Count} of {runs.Count} runs failed this limit ({string.Join("; ", worst)}); the cause was {expected} in {same} of them.";
            if (failed.Count >= 2 && same >= 2)
            {
                var cause = seen.First(c => string.Equals(c.Name, expected, StringComparison.OrdinalIgnoreCase));
                confirmed.Add((limit, cause));
                findings.Add(Make("Load.Confirm", limit, Outcome.Fail, $"Confirmed: {expected}. {text}", expected: $"Tier 2 ({from.Reference}) named {expected}.", actual: cause.Evidence, fix: cause.Fix));
            }
            else if (failed.Count == 0)
                findings.Add(Make("Load.Confirm", limit, Outcome.Info, $"Not reproduced: {text}", expected: $"Tier 2 ({from.Reference}) named {expected}.",
                    actual: "The limit held in every repeat: the first run's failure may have been the PC, not the server."));
            else
            {
                notConfirmed.Add(limit);
                findings.Add(Make("Load.Confirm", limit, Outcome.Warning, $"Not confirmed: {text}", expected: $"Tier 2 ({from.Reference}) named {expected}.",
                    actual: failed.Count < 2 ? "It failed in only one repeat, so it isn't consistent." : $"It failed repeatedly but the cause read from the figures was {string.Join(", ", seen.Select(c => c.Name).Distinct())}.",
                    fix: "Run tier 2 again (the cause may be intermittent) or read the CSV of every call for when it happened."));
            }
        }

        var last = runs[^1].Report!;
        var sb = new StringBuilder();
        sb.Append($"{scenario.Id} was run {runs.Count} times for {minutes} min each");
        sb.Append(capped ? $" (the scenario is {scenario.Minutes} min; tier 3 re-runs at most {LoadTiers.RepeatLength.TotalMinutes:0} min per repeat unless --minutes says otherwise). " : ". ");
        sb.Append(confirmed.Count > 0 ? $"Confirmed: {string.Join("; ", confirmed.Select(c => $"{c.Limit} is {c.Cause.Name}"))}. " : "Nothing was confirmed. ");
        if (notConfirmed.Count > 0) sb.Append($"Not confirmed: {string.Join(", ", notConfirmed)}. ");
        if (last.Load!.Comparison is { } cmp)
        {
            var slower = cmp.Rows.Count(r => r.Verdict is "slower" or "worse");
            sb.Append($"Against {cmp.BaselineReference}: {(slower > 0 ? $"{slower} figure(s) slower" : "nothing slower")}.");
        }
        findings.Add(Make("Load.Summary", scenario.Id, confirmed.Count > 0 ? Outcome.Fail : notConfirmed.Count > 0 ? Outcome.Warning : Outcome.Info, sb.ToString().Trim(),
            expected: $"Every limit held in {scenario.Id}.",
            actual: string.Join(Environment.NewLine, causes.Select(c => $"{c.Limit}: {c.Cause}")),
            fix: confirmed.Count > 0 ? string.Join(Environment.NewLine, confirmed.Select(c => $"{c.Limit} ({c.Cause.Name}): {c.Cause.Fix}")) : null));

        last.Results.AddRange(findings);
        return runs[^1];
    }
}

/// <summary>The Load files, found by name (so tier 2 and 3 pick their scenarios the way a run does).</summary>
internal sealed class LoadPlanFiles(LoadFiles files)
{
    public LoadFile? Find(string name) => files.Find(name);
}
