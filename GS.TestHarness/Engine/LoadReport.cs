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

namespace GS.TestHarness.Engine;

/// <summary>One member's row in a Load report: how many calls, and the percentiles of their service time and of their delay from when each was due (ms).</summary>
public sealed record LoadMemberRow(string Member, long Calls, long Errors, long Hung,
    double ServiceP50, double ServiceP95, double ServiceP99, double ServiceMax,
    double DelayP50, double DelayP95, double DelayP99, double DelayMax);

/// <summary>Pulse lengths as the client saw them, against what was asked for: how far off (ms).</summary>
public sealed record LoadPulseRow(string Axis, long Pulses, double ErrorP95, double ErrorMax);

/// <summary>
/// What a Load run measured, as saved in its report (<see cref="RunReport.Load"/>): percentiles, not histograms. Every sample
/// is in the run's CSV file beside the report.
/// </summary>
public sealed record LoadSummary
{
    public string ScenarioId { get; init; } = "";
    public string ScenarioName { get; init; } = "";
    public double Seconds { get; init; }
    public int Clients { get; init; }
    public long Actions { get; init; }
    public List<LoadMemberRow> Members { get; init; } = [];
    public List<LoadErrorKind> ErrorKinds { get; init; } = [];
    public List<LoadPulseRow> Pulses { get; init; } = [];
    public Dictionary<string, long> MissedTicks { get; init; } = [];
    public bool HarnessOverloaded { get; init; }
    public string? OverloadReason { get; init; }
    public double HarnessLateP99 { get; init; }
    public double HarnessLateMax { get; init; }
    public List<string> Notes { get; init; } = [];

    /// <summary>The run's CSV of every call, by file name (in the reports folder), or null if none was kept.</summary>
    public string? CsvFile { get; init; }
    public long CsvRows { get; init; }
}

/// <summary>Makes a Load run's report: the same <see cref="RunReport"/> the other tests save, so it is stored, listed and downloaded the same way.</summary>
public static class LoadReportBuilder
{
    public static LoadSummary Summarise(LoadScenario scenario, LoadRunResult run) => new()
    {
        ScenarioId = scenario.Id,
        ScenarioName = scenario.Name,
        Seconds = run.Seconds,
        Clients = run.Clients,
        Actions = run.Actions,
        Members = [.. run.Members.Values.OrderBy(m => m.Member, StringComparer.Ordinal).Select(m => new LoadMemberRow(m.Member, m.Calls, m.Errors, m.Hung,
            m.Service.Percentile(50), m.Service.Percentile(95), m.Service.Percentile(99), m.Service.MaxMs,
            m.Delay.Percentile(50), m.Delay.Percentile(95), m.Delay.Percentile(99), m.Delay.MaxMs))],
        ErrorKinds = run.ErrorKinds,
        Pulses = [.. run.Pulses.Values.OrderBy(p => p.Axis, StringComparer.Ordinal).Select(p => new LoadPulseRow(p.Axis, p.Pulses, p.Error.Percentile(95), p.Error.MaxMs))],
        MissedTicks = run.MissedTicks.Where(k => k.Value > 0).ToDictionary(k => k.Key, k => k.Value),
        HarnessOverloaded = run.HarnessOverloaded,
        OverloadReason = run.OverloadReason,
        HarnessLateP99 = run.HarnessLate.Percentile(99),
        HarnessLateMax = run.HarnessLate.MaxMs,
        Notes = run.Notes,
        CsvFile = run.CsvPath is { } csv ? Path.GetFileName(csv) : null,
        CsvRows = run.CsvRows
    };

    /// <summary>The report of a run. Its findings are what can be said without the limits (the next build step): a run that was too late, calls that failed, calls that hung.</summary>
    public static RunReport Build(string id, TestTarget target, RunOptions options, DeviceIdentity identity, DateTimeOffset started,
        LoadScenario scenario, LoadRunResult run)
    {
        var results = new List<CheckResult>();
        CheckResult Make(string testId, string member, Outcome outcome, string message, string? expected = null, string? actual = null, string? fix = null)
            => new() { Id = testId, Group = "Load", Member = member, Outcome = outcome, Message = message, Expected = expected, Actual = actual, Fix = fix, Weight = TestWeights.Of(testId) };

        var calls = run.Members.Values.Sum(m => m.Calls);
        results.Add(Make("Load.Run", scenario.Id, Outcome.Info,
            $"{scenario.Id} {scenario.Name}: {run.Clients} connections made {calls:N0} timed calls in {run.Seconds:0.#} s{(run.Cancelled ? " (stopped early)" : "")}."));
        if (run.HarnessOverloaded)
            results.Add(Make("Load.HarnessOverloaded", scenario.Id, Outcome.Fail, "The harness fell behind its own schedule.",
                expected: $"Fewer than {LoadEngine.OverloadShare:P0} of calls begin more than {LoadEngine.HarnessLateMs:0} ms late with the client free.",
                actual: run.OverloadReason,
                fix: "Run the harness on a less busy PC, or with fewer clients (--clients), then judge the server's figures again."));
        foreach (var m in run.Members.Values.Where(m => m.Errors > 0).OrderBy(m => m.Member, StringComparer.Ordinal))
        {
            var kinds = run.ErrorKinds.Where(k => k.Member == m.Member && k.Kind != "Hung").ToList();
            var other = m.Errors - m.Hung;
            if (other > 0)
                results.Add(Make("Load.Errors", m.Member, Outcome.Fail, $"{m.Member}: {other:N0} of {m.Calls:N0} calls failed.",
                    expected: "No errors under load.",
                    actual: string.Join(Environment.NewLine, kinds.Select(k => $"{k.Kind} ×{k.Count}: {k.FirstMessage}"))));
            if (m.Hung > 0)
                results.Add(Make("Load.Hung", m.Member, Outcome.Error, $"{m.Member}: {m.Hung:N0} calls didn't answer in time.",
                    expected: "Every call answers.",
                    actual: run.ErrorKinds.FirstOrDefault(k => k.Member == m.Member && k.Kind == "Hung") is { } hung ? $"{hung.Kind} ×{hung.Count}" : null));
        }
        return new RunReport
        {
            Id = id,
            Test = TestKind.Load,
            Target = target,
            Options = options,
            Identity = identity,
            Started = started,
            Finished = DateTimeOffset.Now,
            Cancelled = run.Cancelled,
            Results = results,
            Load = Summarise(scenario, run)
        };
    }

    /// <summary>The Load sections of a report's Markdown.</summary>
    public static void AppendMarkdown(System.Text.StringBuilder sb, LoadSummary load)
    {
        string F(double v) => v.ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture);
        sb.AppendLine();
        sb.AppendLine($"## Load: {load.ScenarioId} {load.ScenarioName}");
        sb.AppendLine();
        sb.AppendLine($"{load.Clients} connections, {load.Actions:N0} timed actions over {F(load.Seconds)} s. Times are in milliseconds, measured by the client from inside the call.");
        if (load.HarnessOverloaded) sb.AppendLine().AppendLine($"> **Harness overloaded.** {load.OverloadReason}");
        sb.AppendLine();
        sb.AppendLine("| Member | Calls | Errors | Hung | Service p50 | p95 | p99 | max | Delay p50 | p95 | p99 | max |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var m in load.Members)
            sb.AppendLine($"| {m.Member} | {m.Calls:N0} | {m.Errors:N0} | {m.Hung:N0} | {F(m.ServiceP50)} | {F(m.ServiceP95)} | {F(m.ServiceP99)} | {F(m.ServiceMax)} | {F(m.DelayP50)} | {F(m.DelayP95)} | {F(m.DelayP99)} | {F(m.DelayMax)} |");
        sb.AppendLine().AppendLine("Delay is how late a call began against when it was due (the client beginning late plus any wait behind its own earlier call).");
        if (load.Pulses.Count > 0)
        {
            sb.AppendLine().AppendLine("Pulse lengths as the client saw them (IsPulseGuiding polled every 10 ms, so for information only; error is from the length asked for):").AppendLine();
            sb.AppendLine("| Axis | Pulses | Error p95 | Error max |").AppendLine("|---|---:|---:|---:|");
            foreach (var p in load.Pulses) sb.AppendLine($"| {p.Axis} | {p.Pulses:N0} | {F(p.ErrorP95)} | {F(p.ErrorMax)} |");
        }
        if (load.MissedTicks.Count > 0)
            sb.AppendLine().AppendLine("Scheduled calls given up on after a client fell behind: " + string.Join(", ", load.MissedTicks.Select(k => $"{k.Key} {k.Value:N0}")) + ".");
        sb.AppendLine().AppendLine($"The harness's own lateness: p99 {F(load.HarnessLateP99)} ms, worst {F(load.HarnessLateMax)} ms.");
        if (load.ErrorKinds.Count > 0)
        {
            sb.AppendLine().AppendLine("Errors:").AppendLine();
            foreach (var k in load.ErrorKinds) sb.AppendLine($"- {k.Member}: {k.Kind} ×{k.Count}: {k.FirstMessage.ReplaceLineEndings(" ")}");
        }
        if (load.Notes.Count > 0)
        {
            sb.AppendLine().AppendLine("Notes:").AppendLine();
            foreach (var n in load.Notes) sb.AppendLine($"- {n}");
        }
        if (load.CsvFile is not null) sb.AppendLine().AppendLine($"Every call ({load.CsvRows:N0} rows): `{load.CsvFile}` in the reports folder.");
    }
}
