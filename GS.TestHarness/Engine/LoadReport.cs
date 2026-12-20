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
    double DelayP50, double DelayP95, double DelayP99, double DelayMax, long Refused = 0);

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

    /// <summary>The PC the harness ran on: runs are only compared like for like on the same one.</summary>
    public string? Machine { get; init; }

    /// <summary>The limits file the run was judged by ("limits.json (built-in)"), or null if it wasn't judged.</summary>
    public string? LimitsFile { get; init; }

    /// <summary>One row per limit that applies: what was measured, the limit, and pass, fail or not measured.</summary>
    public List<LoadLimitRow> Limits { get; init; } = [];

    /// <summary>One line, ready to paste into the performance test plan's Results table.</summary>
    public string? ResultsRow { get; init; }

    /// <summary>How the run compares with an earlier one, if there was one to compare with.</summary>
    public LoadComparison? Comparison { get; init; }

    /// <summary>What the server reported about itself (null: the run didn't ask).</summary>
    public ServerFigures? Server { get; init; }

    /// <summary>Each slot's server figures, by slot, when the run used more than one slot; empty otherwise.</summary>
    public Dictionary<int, ServerFigures> SlotServers { get; init; } = [];

    /// <summary>The prompts of a guided run and when each was shown and done.</summary>
    public List<LoadPromptRecord> Prompts { get; init; } = [];

    /// <summary>The stretches in which a client's calls failed, for a run with prompts.</summary>
    public List<LoadOutage> Outages { get; init; } = [];

    /// <summary>The cameras' roles the user named, and the USB topology (a real mount's setup).</summary>
    public Dictionary<string, string> Cameras { get; init; } = [];

    /// <summary>What the mount emulator saw, at the mount's end of the link (null: no emulator).</summary>
    public EmulatorFigures? Emulator { get; init; }

    /// <summary>The PC the run was made on.</summary>
    public PcInfo? Pc { get; init; }

    /// <summary>The harness's and the PC's CPU over the run, and the server process's where it was found.</summary>
    public HostFigures? Host { get; init; }

    /// <summary>The load generators that ran with it ("CPU 80% on 4 threads", "disk"...).</summary>
    public List<string> Generators { get; init; } = [];
}

/// <summary>Makes a Load run's report: the same <see cref="RunReport"/> the other tests save, so it is stored, listed and downloaded the same way.</summary>
public static class LoadReportBuilder
{
    /// <summary>The columns of <see cref="LoadSummary.ResultsRow"/>.</summary>
    public const string ResultsHeader = "| Scenario | Server | Date | Minutes | Connections | Property p99 (ms) | PulseGuide p99 (ms) | Errors | Hung | Result |";

    public static LoadSummary Summarise(LoadScenario scenario, LoadRunResult run) => new()
    {
        Machine = Environment.MachineName,
        ScenarioId = scenario.Id,
        ScenarioName = scenario.Name,
        Seconds = run.Seconds,
        Clients = run.Clients,
        Actions = run.Actions,
        Members = [.. run.Members.Values.OrderBy(m => m.Member, StringComparer.Ordinal).Select(m => new LoadMemberRow(m.Member, m.Calls, m.Errors, m.Hung,
            m.Service.Percentile(50), m.Service.Percentile(95), m.Service.Percentile(99), m.Service.MaxMs,
            m.Delay.Percentile(50), m.Delay.Percentile(95), m.Delay.Percentile(99), m.Delay.MaxMs, m.Refused))],
        ErrorKinds = run.ErrorKinds,
        Pulses = [.. run.Pulses.Values.OrderBy(p => p.Axis, StringComparer.Ordinal).Select(p => new LoadPulseRow(p.Axis, p.Pulses, p.Error.Percentile(95), p.Error.MaxMs))],
        MissedTicks = run.MissedTicks.Where(k => k.Value > 0).ToDictionary(k => k.Key, k => k.Value),
        HarnessOverloaded = run.HarnessOverloaded,
        OverloadReason = run.OverloadReason,
        HarnessLateP99 = run.HarnessLate.Percentile(99),
        HarnessLateMax = run.HarnessLate.MaxMs,
        Notes = run.Notes,
        Server = run.Server,
        SlotServers = new(run.SlotServers),
        Emulator = run.Emulator,
        Prompts = [.. run.Prompts.OrderBy(p => p.ShownSeconds)],
        Outages = run.Outages,
        CsvFile = run.CsvPath is { } csv ? Path.GetFileName(csv) : null,
        CsvRows = run.CsvRows
    };

    /// <summary>The report of a run. Its findings are what can be said without the limits (the next build step): a run that was too late, calls that failed, calls that hung.</summary>
    public static RunReport Build(string id, TestTarget target, RunOptions options, DeviceIdentity identity, DateTimeOffset started,
        LoadScenario scenario, LoadRunResult run, LoadLimitSet? limits = null, RunReport? baseline = null,
        PcInfo? pc = null, HostFigures? host = null, IReadOnlyList<string>? generators = null, IReadOnlyDictionary<string, string>? cameras = null,
        IReadOnlyDictionary<int, LoadLimitSet>? slotLimits = null)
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
        foreach (var m in run.Members.Values.Where(m => m.Refused > 0).OrderBy(m => m.Member, StringComparer.Ordinal))
            results.Add(Make("Load.Refused", m.Member, Outcome.Info,
                $"{m.Member}: {m.Refused:N0} of {m.Calls:N0} calls were refused with InvalidOperationException, which ASCOM allows when the mount is slewing or not tracking, or a pulse is already running. They are not counted as errors.",
                actual: run.RefusalExamples.GetValueOrDefault(m.Member)));
        var summary = Summarise(scenario, run) with { Pc = pc, Host = host, Generators = [.. generators ?? []], Cameras = cameras is null ? [] : new(cameras) };
        foreach (var (member, outcome, message, fix) in LoadGuided.Judge(summary.Prompts, summary.Outages))
            results.Add(Make("Load.Recovery", member, outcome, message, fix: fix));
        foreach (var p in summary.Prompts.Where(p => p.Missed && p.Expect is null))
            results.Add(Make("Load.Prompt", $"at {p.ShownSeconds:0} s", Outcome.Warning, $"\"{p.Text}\" wasn't done in {LoadGuided.PromptWait.TotalSeconds:0} s, so that step was missed.",
                fix: "Run it again and press Done within the minute."));
        if (limits is not null)
        {
            var rows = limits.Evaluate(scenario.Id, summary.Members, LoadLimitSet.IsSamePc(target), summary.Server, summary.Seconds, host, summary.Emulator);
            if (summary.SlotServers.Count > 1)
                rows = limits.PerSlot(rows, scenario.Id, summary.Members, LoadLimitSet.IsSamePc(target), summary.SlotServers, slotLimits, summary.Seconds, host, summary.Emulator);
            foreach (var row in rows)
            {
                var outcome = row.Status switch { LoadLimitRow.Pass => Outcome.Pass, LoadLimitRow.Fail => Outcome.Fail, LoadLimitRow.Info => Outcome.Info, _ => Outcome.Skipped };
                results.Add(Make("Load.Limit", row.Id, outcome,
                    row.Status == LoadLimitRow.NotMeasured ? $"{row.Title}: not measured ({row.Why})." : $"{row.Title}: {row.Measured} against {row.Limit}.",
                    expected: row.Limit, actual: row.Measured,
                    fix: outcome == Outcome.Fail ? "Look at the CSV of every call for when it happened, and at the server's own figures for that time." : null));
            }
            summary = summary with
            {
                Limits = rows, LimitsFile = $"{limits.File} ({limits.Origin})",
                Comparison = baseline?.Load is null ? null : LoadComparison.Build(baseline, summary, rows)
            };
        }
        else if (baseline?.Load is not null) summary = summary with { Comparison = LoadComparison.Build(baseline, summary, []) };
        summary = summary with { ResultsRow = ResultsRowOf(summary, started, target, results) };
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
            Load = summary
        };
    }

    static string ResultsRowOf(LoadSummary load, DateTimeOffset started, TestTarget target, List<CheckResult> results)
    {
        string F(double v) => v.ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture);
        var properties = load.Members.Where(m => !LoadLimitSet.Methods.Contains(m.Member)).ToList();
        var pulse = load.Members.FirstOrDefault(m => m.Member == "PulseGuide");
        var verdict = load.HarnessOverloaded ? "harness overloaded"
            : results.Any(r => r.Outcome is Outcome.Fail or Outcome.Error) ? "fail"
            : load.Limits.Count == 0 ? "not judged" : "pass";
        return $"| {load.ScenarioId} | {target.Display} | {started:yyyy-MM-dd} | {F(load.Seconds / 60)} | {load.Clients} | "
            + $"{(properties.Count > 0 ? F(properties.Max(m => m.ServiceP99)) : "–")} | {(pulse is null ? "–" : F(pulse.ServiceP99))} | "
            + $"{load.Members.Sum(m => m.Errors - m.Hung):N0} | {load.Members.Sum(m => m.Hung):N0} | {verdict} |";
    }

    private static void AppendPc(System.Text.StringBuilder sb, PcInfo pc)
    {
        sb.AppendLine("PC: " + string.Join("; ", new[]
        {
            pc.Machine, pc.Cpu is null ? null : $"{pc.Cpu}, {pc.LogicalCores} logical cores", pc.RamMb is { } ram ? $"{ram / 1024.0:0.#} GB RAM" : null,
            pc.SystemDisk is null ? null : $"{pc.SystemDisk} system drive", pc.Windows, pc.PowerPlan is null ? null : $"power plan {pc.PowerPlan}",
            pc.PowerSource, pc.HarnessVersion is null ? null : $"harness {pc.HarnessVersion}"
        }.Where(x => x is not null)) + ".");
        if (pc.UsbTopology is not null) sb.AppendLine().AppendLine($"USB topology: {pc.UsbTopology}");
        sb.AppendLine();
    }

    private static void AppendHost(System.Text.StringBuilder sb, HostFigures host, IReadOnlyList<string> generators)
    {
        string F(double v) => v.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
        sb.AppendLine().AppendLine($"Load generators: {(generators.Count == 0 ? "none" : string.Join(", ", generators))}.");
        sb.AppendLine().AppendLine($"CPU (share of the whole PC, sampled every second, {host.Samples:N0} samples): the harness averaged {F(host.HarnessCpuAvg)}% (p95 {F(host.HarnessCpuP95)}%, max {F(host.HarnessCpuMax)}%); " +
            $"the PC averaged {F(host.PcCpuAvg)}% (p95 {F(host.PcCpuP95)}%, max {F(host.PcCpuMax)}%)" +
            (host.ServerCpuAvg is { } s ? $"; the server ({host.ServerProcess}) averaged {F(s)}%." : "."));
        foreach (var n in host.Notes) sb.AppendLine().AppendLine($"> {n}");
    }

    private static void AppendEmulator(System.Text.StringBuilder sb, EmulatorFigures e)
    {
        string F(double v) => v.ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture);
        sb.AppendLine().AppendLine($"### Mount emulator ({string.Join(", ", e.Links)})").AppendLine();
        sb.AppendLine($"The emulator answered {e.Commands:N0} commands and saw {e.Pulses:N0} pulses ({e.Matched:N0} matched to a PulseGuide call{(e.Unseen > 0 ? $", {e.Unseen:N0} calls it never saw" : "")}).").AppendLine();
        if (e.Matched > 0)
        {
            sb.AppendLine("| Figure | p50 | p95 | p99 | Max |").AppendLine("|---|---:|---:|---:|---:|");
            sb.AppendLine($"| Pulse length error at the mount (ms) | | {F(e.LengthErrorP95)} | | {F(e.LengthErrorMax)} |");
            sb.AppendLine($"| Pulse start delay, call to command (ms) | {F(e.StartDelayP50)} | {F(e.StartDelayP95)} | {F(e.StartDelayP99)} | {F(e.StartDelayMax)} |");
        }
        foreach (var f in e.Faults) sb.AppendLine($"- Fault: {f}");
        foreach (var n in e.Notes) sb.AppendLine($"- {n}");
    }

    private static void AppendServer(System.Text.StringBuilder sb, ServerFigures server, string? slot = null)
    {
        string F(double? v) => v is { } x ? x.ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture) : "–";
        sb.AppendLine().AppendLine($"### Server figures ({(slot is null ? "" : slot + ", ")}{server.Source})").AppendLine();
        foreach (var n in server.Notes) sb.AppendLine($"> {n}").AppendLine();
        if (server.Last?.Link is { } link)
        {
            sb.AppendLine("| Lane | Queue wait avg | max | Round trip avg | p95 | max | Timeouts | Resyncs | Retries | Late |").AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
            foreach (var (name, lane) in new[] { ("Express", link.Express), ("Normal", link.Normal) })
                if (lane is not null)
                    sb.AppendLine($"| {name} | {F(lane.AverageQueueWaitMs)} | {F(lane.MaximumQueueWaitMs)} | {F(lane.AverageRoundTripMs)} | {F(lane.Percentile95RoundTripMs)} | {F(lane.MaximumRoundTripMs)} | {lane.Timeouts} | {lane.Resyncs} | {lane.Retries} | {lane.LateReplies} |");
            if (link.PollTargetMs is not null) sb.AppendLine().AppendLine($"Poll interval: target {F(link.PollTargetMs)} ms, achieved {F(link.PollAchievedMs)} ms.");
        }
        if (server.Last?.Pulses is { } pulses)
        {
            sb.AppendLine().AppendLine("| Axis | Pulses | Refused | Lock wait p99 / max | Wake p99 / max | Dispatch p99 / max | Accuracy p95 / max |").AppendLine("|---|---:|---:|---|---|---|---|");
            foreach (var (name, axis) in new[] { ("RA", pulses.Ra), ("Dec", pulses.Dec) })
                if (axis is not null)
                    sb.AppendLine($"| {name} | {axis.Count:N0} | {axis.Refused:N0} | {F(axis.LockWait?.P99)} / {F(axis.LockWait?.Max)} | {F(axis.Wake?.P99)} / {F(axis.Wake?.Max)} | {F(axis.Dispatch?.P99)} / {F(axis.Dispatch?.Max)} | {F(axis.Accuracy?.P95)} / {F(axis.Accuracy?.Max)} |");
        }
        if (server.Last?.Health is { Count: > 0 } health)
        {
            sb.AppendLine().AppendLine("| Health check | Status | Value | Amber at | Red at | Amber s | Red s |").AppendLine("|---|---|---:|---:|---:|---:|---:|");
            foreach (var h in health)
                sb.AppendLine($"| {h.Name} | {h.Status} | {F(h.Value)} {h.Unit} | {F(h.Amber)} | {F(h.Red)} | {F(h.AmberSeconds)} | {F(h.RedSeconds)} |");
        }
        if (server.Last?.Process is { } p)
            sb.AppendLine().AppendLine($"Process: CPU {F(p.CpuPercent)}%, working set {F(p.WorkingSetMb)} MB, private {F(p.PrivateMb)} MB, GC pause max {F(p.GcPauseMsMax)} ms, gen 2 collections {p.Gen2Collections}, thread pool queue max {p.ThreadPoolQueueLength}, {p.Threads} threads, {p.Handles} handles.");
        if (server.Points.Count > 2)
            sb.AppendLine().AppendLine($"Read {server.Points.Count} times over the run; working set {F(server.Points[0].WorkingSetMb)} MB at the start, {F(server.Points[^1].WorkingSetMb)} MB at the end.");
    }

    /// <summary>The Load sections of a report's Markdown.</summary>
    public static void AppendMarkdown(System.Text.StringBuilder sb, LoadSummary load)
    {
        string F(double v) => v.ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture);
        sb.AppendLine();
        sb.AppendLine($"## Load: {load.ScenarioId} {load.ScenarioName}");
        sb.AppendLine();
        if (load.Pc is { } pc) AppendPc(sb, pc);
        sb.AppendLine($"{load.Clients} connections, {load.Actions:N0} timed actions over {F(load.Seconds)} s. Times are in milliseconds, measured by the client from inside the call.");
        if (load.HarnessOverloaded) sb.AppendLine().AppendLine($"> **Harness overloaded.** {load.OverloadReason}");
        sb.AppendLine();
        sb.AppendLine("| Member | Calls | Errors | Hung | Service p50 | p95 | p99 | max | Delay p50 | p95 | p99 | max |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var m in load.Members)
            sb.AppendLine($"| {m.Member} | {m.Calls:N0} | {m.Errors:N0} | {m.Hung:N0} | {F(m.ServiceP50)} | {F(m.ServiceP95)} | {F(m.ServiceP99)} | {F(m.ServiceMax)} | {F(m.DelayP50)} | {F(m.DelayP95)} | {F(m.DelayP99)} | {F(m.DelayMax)} |");
        if (load.Limits.Count > 0)
        {
            sb.AppendLine().AppendLine($"### Limits ({load.LimitsFile})").AppendLine();
            sb.AppendLine("| Limit | Measured | Limit | Result |").AppendLine("|---|---:|---:|---|");
            foreach (var l in load.Limits)
                sb.AppendLine($"| {l.Title} | {l.Measured ?? "–"} | {l.Limit} | {l.Status}{(l.Why is null ? "" : " (" + l.Why + ")")} |");
        }
        if (load.ResultsRow is not null)
            sb.AppendLine().AppendLine("Results row for the performance test plan:").AppendLine().AppendLine(ResultsHeader).AppendLine("|---|---|---|---:|---:|---:|---:|---:|---:|---|").AppendLine(load.ResultsRow);
        if (load.Comparison is { } cmp)
        {
            sb.AppendLine().AppendLine($"### Compared with {cmp.BaselineReference} ({cmp.BaselineStarted:yyyy-MM-dd HH:mm})").AppendLine();
            foreach (var n in cmp.Notes) sb.AppendLine($"> {n}").AppendLine();
            sb.AppendLine("| Member | Figure | Before | Now | Change |").AppendLine("|---|---|---:|---:|---|");
            foreach (var r in cmp.Rows)
                sb.AppendLine($"| {r.Member} | {r.Figure} | {F(r.Before)} | {F(r.After)} | {(r.Change is { } c ? $"{c:+0%;-0%;0%} {r.Verdict}" : r.Verdict)} |");
            foreach (var c in cmp.LimitChanges) sb.AppendLine().AppendLine($"- Limit changed: {c}");
        }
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
        if (load.Host is { } host) AppendHost(sb, host, load.Generators);
        if (load.Prompts.Count > 0)
        {
            sb.AppendLine().AppendLine("### Prompts").AppendLine().AppendLine("| Shown (s) | Done (s) | Step |").AppendLine("|---:|---:|---|");
            foreach (var p in load.Prompts) sb.AppendLine($"| {p.ShownSeconds:0.0} | {(p.DoneSeconds is { } d ? d.ToString("0.0") : "missed")} | {p.Text}{(p.Expect is null ? "" : " (" + p.Expect + ")")} |");
        }
        if (load.Outages.Count > 0)
        {
            sb.AppendLine().AppendLine("### Calls failing").AppendLine().AppendLine("| Client | From (s) | Until (s) |").AppendLine("|---|---:|---:|");
            foreach (var o in load.Outages.OrderBy(o => o.StartSeconds).Take(30)) sb.AppendLine($"| {o.Client} | {o.StartSeconds:0.0} | {(o.EndSeconds is { } e ? e.ToString("0.0") : "never recovered")} |");
        }
        if (load.Cameras.Count > 0) sb.AppendLine().AppendLine("Cameras: " + string.Join("; ", load.Cameras.Select(c => $"{c.Key} = {c.Value}")));
        if (load.Emulator is { } emulator) AppendEmulator(sb, emulator);
        if (load.SlotServers.Count > 1)
            foreach (var (slot, figures) in load.SlotServers.OrderBy(s => s.Key)) AppendServer(sb, figures, $"slot {slot}");
        else if (load.Server is { } server) AppendServer(sb, server);
        if (load.CsvFile is not null) sb.AppendLine().AppendLine($"Every call ({load.CsvRows:N0} rows): `{load.CsvFile}` in the reports folder.");
    }
}
