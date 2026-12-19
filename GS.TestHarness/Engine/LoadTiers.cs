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

using System.Text.RegularExpressions;

namespace GS.TestHarness.Engine;

/// <summary>Where a delay came from, as far as the server's own figures say, with the figures and what to change.</summary>
public sealed record LoadCause(string Name, string Evidence, string Fix)
{
    public const string LockWait = "lock wait", ThreadWake = "thread wake", LinkQueue = "link queue", LinkRoundTrip = "mount link round trip",
        Gc = "GC pause", Cpu = "CPU", Unknown = "not found";

    public bool Found => Name != Unknown;
}

/// <summary>What the tier after a Load run is, and which failed limits it takes further.</summary>
public sealed record LoadNext(int Tier, IReadOnlyList<string> Limits, RunReport From);

/// <summary>
/// The Load test's tiers. Tier 1 is the run, judged against the limits. Tier 2 runs a focused scenario for each failed limit and reads the
/// server's figures to say where the delay came from (<see cref="Analyse"/>), reviewing the code where the source is to hand. Tier 3 runs the
/// failing scenario three times to confirm that cause, compares with the earlier run and ends with the summary and the recommended fix.
/// </summary>
public static class LoadTiers
{
    public const string PulseFocus = "F-pulse", ReadsFocus = "F-reads";

    /// <summary>A tier 3 repeat runs at most this long unless <c>--minutes</c> says otherwise.</summary>
    public static readonly TimeSpan RepeatLength = TimeSpan.FromMinutes(5);

    public const int Repeats = 3;

    /// <summary>The limits a tier 1 run failed, or (tier 2) the diagnoses that found a fault.</summary>
    public static List<CheckResult> Problems(RunReport report) => report.Options.Tier switch
    {
        1 => [.. report.Results.Where(r => r.Id == "Load.Limit" && r.Outcome == Outcome.Fail)],
        2 => [.. report.Results.Where(r => r.Id == "Load.Diagnose" && r.Outcome is Outcome.Fail or Outcome.Warning)],
        _ => []
    };

    /// <summary>The tier after <paramref name="report"/>, or null when it's the last, isn't a Load run, or found nothing to take further.</summary>
    public static LoadNext? Next(RunReport report)
    {
        if (report.Kind != TestKind.Load || report.Options.Tier >= Tiers.Max) return null;
        var problems = Problems(report);
        return problems.Count == 0 ? null : new LoadNext(report.Options.Tier + 1, [.. problems.Select(p => p.Member).Distinct()], report);
    }

    /// <summary>What the tier after a Load run would do, as a sentence for the page.</summary>
    public static string Outlook(RunReport report)
    {
        if (report.Options.Tier >= Tiers.Max) return "Tier 3 is the last tier: its Summary finding gives the final analysis and the recommended fix.";
        if (Next(report) is { } next) return $"Tier {next.Tier} is available for {string.Join(", ", next.Limits)}.";
        return report.Options.Tier == 1 ? "Not needed: no limit failed." : "Not needed: tier 2 found nothing wrong to take further.";
    }

    /// <summary>Why a Load run can't be made at <paramref name="tier"/> after <paramref name="followsUp"/>, or null.</summary>
    public static string? Problem(int tier, RunReport? followsUp)
    {
        if (tier == 1) return null;
        if (followsUp is null) return $"a tier {tier} run follows up a tier {tier - 1} run: run tier 1 first.";
        if (followsUp.Kind != TestKind.Load) return $"report {followsUp.Reference} isn't a Load run.";
        if (followsUp.Options.Tier != tier - 1) return $"a tier {tier} run follows up a tier {tier - 1} run, but report {followsUp.Reference} is tier {followsUp.Options.Tier}.";
        return Next(followsUp) is null ? $"report {followsUp.Reference} found nothing tier {tier} can take further." : null;
    }

    /// <summary>The focused scenario a failed limit is taken apart with: the pulse limits one with guiding and slewing, the rest one of readers.</summary>
    public static string FocusFor(string limitId) => limitId.StartsWith("pulse", StringComparison.OrdinalIgnoreCase) ? PulseFocus : ReadsFocus;

    private static double Worst(params double?[] values) => values.Where(v => v is not null).Select(v => v!.Value).DefaultIfEmpty(0).Max();

    /// <summary>
    /// Where the delay behind a failed limit came from, by the server's figures at the end of the run. The stage with the longest wait wins (a
    /// stage under 5 ms isn't a cause); with none that long, a PC or server process that was run flat out is.
    /// </summary>
    public static LoadCause Analyse(LoadSummary summary, string limitId)
    {
        const double Meaningful = 5;
        var last = summary.Server?.Last;
        if (last is null)
            return new LoadCause(LoadCause.Unknown, "The server gave no figures of its own (no gs.* actions), so only the client's timings are known.",
                "Run against a server that offers the gs.* actions (GS.Mounts, GreenSwampAlpaca), or read its logs for the time of the slow calls in the CSV of every call.");

        var candidates = new List<(string Name, double Ms, string Evidence)>();
        if (limitId.StartsWith("pulse", StringComparison.OrdinalIgnoreCase))
        {
            var axes = new[] { ("RA", last.Pulses?.Ra), ("Dec", last.Pulses?.Dec) }.Where(a => a.Item2 is not null).ToList();
            foreach (var (name, axis) in axes)
            {
                if (axis!.LockWait is { } lw) candidates.Add((LoadCause.LockWait, lw.P99, $"{name} pulses waited p99 {lw.P99:0.#} ms (max {lw.Max:0.#}) for the axis lock"));
                if (axis.Wake is { } wake) candidates.Add((LoadCause.ThreadWake, wake.P99, $"{name} pulses took p99 {wake.P99:0.#} ms (max {wake.Max:0.#}) to wake the thread that sends them"));
            }
            if (last.Link?.Express is { } express)
                candidates.Add((LoadCause.LinkQueue, express.MaximumQueueWaitMs, $"the Express lane's queue wait reached {express.MaximumQueueWaitMs:0.#} ms (average {express.AverageQueueWaitMs:0.#})"));
        }
        else if (last.Link?.Normal is { } normal)
        {
            candidates.Add((LoadCause.LinkQueue, normal.MaximumQueueWaitMs, $"the Normal lane's queue wait reached {normal.MaximumQueueWaitMs:0.#} ms (average {normal.AverageQueueWaitMs:0.#})"));
            candidates.Add((LoadCause.LinkRoundTrip, normal.Percentile95RoundTripMs, $"the Normal lane's round trip to the mount was p95 {normal.Percentile95RoundTripMs:0.#} ms (max {normal.MaximumRoundTripMs:0.#})"));
        }
        if (last.Process is { } process)
            candidates.Add((LoadCause.Gc, process.GcPauseMsMax, $"the longest garbage collection pause was {process.GcPauseMsMax:0.#} ms ({process.Gen2Collections} generation 2 collections)"));

        if (candidates.Count > 0 && candidates.MaxBy(c => c.Ms) is { } best && best.Ms >= Meaningful)
            return new LoadCause(best.Name, best.Evidence + ".", FixFor(best.Name));

        var host = summary.Host;
        var busy = Worst(host?.PcCpuAvg, host?.ServerCpuAvg);
        if (host is not null && (host.PcCpuAvg >= 90 || host.ServerCpuAvg >= 90))
            return new LoadCause(LoadCause.Cpu, $"the PC averaged {host.PcCpuAvg:0}% CPU{(host.ServerCpuAvg is { } s ? $" and the server process {s:0}%" : "")}.", FixFor(LoadCause.Cpu));
        return new LoadCause(LoadCause.Unknown,
            $"No stage of the server's own figures waited {Meaningful:0} ms or more (the longest was {Worst(candidates.Select(c => (double?)c.Ms).ToArray()):0.#} ms), and the PC wasn't flat out ({busy:0}% CPU).",
            "The delay isn't in what the server measures: look for it between the client and the server (Windows scheduling, COM marshalling, the Alpaca transport) with the CSV of every call.");
    }

    private static string FixFor(string cause) => cause switch
    {
        LoadCause.LockWait => "Don't hold the axis lock across the mount's reply: take it to read or set state and release it before the call to the link, and don't hold it for a sync or a slew.",
        LoadCause.ThreadWake => "A pulse waits for a thread to be started or woken: send it from a thread that is already running (a dedicated worker per axis waiting on an event), and don't start a thread or use the thread pool for each pulse.",
        LoadCause.LinkQueue => "Commands queue behind each other on the link: keep polls off the Express lane, make sure a pulse's start and restore go ahead of the poll, and don't send a slow command ahead of them.",
        LoadCause.LinkRoundTrip => "The mount itself is answering slowly: check the link (USB serial latency timer, the cable, the baud rate) before the server's code.",
        LoadCause.Gc => "A garbage collection stopped the process: cut allocations on the pulse and poll paths (no per-call strings, lists or closures), and consider server GC settings or concurrent GC.",
        LoadCause.Cpu => "The PC or the server process was flat out: find what is using the CPU (the server's poll rate, other processes) and look for a busy loop.",
        _ => ""
    };

    // ---------- Reading a tier 2 finding back for tier 3 ----------

    /// <summary>The cause a tier 2 <c>Load.Diagnose</c> finding names ("Cause: lock wait. …"), or null.</summary>
    public static string? CauseOf(CheckResult finding)
        => Regex.Match(finding.Message, @"^Cause: ([^.:]+?)\.") is { Success: true } m ? m.Groups[1].Value : null;

    // ---------- Reviewing the code ----------

    private static readonly Dictionary<string, string> Patterns = new()
    {
        [LoadCause.LockWait] = @"\block\s*\(|SemaphoreSlim|Monitor\.Enter|\bMutex\b|ReaderWriterLock",
        [LoadCause.ThreadWake] = @"new Thread\(|Task\.Run\(|ThreadPool\.|\bTimer\b|Thread\.Sleep|Task\.Delay\(|SetProcessInformation|PowerThrottling|timeBeginPeriod",
        [LoadCause.LinkQueue] = @"Lane\.|Express|Queue<|Channel\.Create|BlockingCollection",
        [LoadCause.LinkRoundTrip] = @"ReadTimeout|WriteTimeout|BaudRate|LatencyTimer",
        [LoadCause.Gc] = @"new List<|\.ToList\(\)|\.ToArray\(\)|string\.Format|\$""",
        [LoadCause.Cpu] = @"while\s*\(true\)|SpinWait|Thread\.Yield"
    };

    /// <summary>The code to look at for a cause, from the server's source (where the folder is set): its lines near pulse guiding, and null when there is no source to review.</summary>
    public static IReadOnlyList<string>? ReviewCode(SourceLocator? source, Codebase codebase, string cause)
    {
        if (source is null || source.RootOf(codebase) is null || !Patterns.TryGetValue(cause, out var pattern)) return null;
        var lines = new List<string>();
        var pulse = source.Search(codebase, @"PulseGuide", 400);
        var files = pulse.Select(l => l.File).Distinct().ToHashSet();
        foreach (var line in source.Search(codebase, pattern, 200))
        {
            if (line.IsComment || !files.Contains(line.File)) continue;
            lines.Add($"{line.Location}: {line.Text.Trim()}");
            if (lines.Count >= 8) break;
        }
        return lines;
    }
}
