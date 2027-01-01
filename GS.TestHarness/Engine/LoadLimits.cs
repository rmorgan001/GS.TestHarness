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

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GS.TestHarness.Engine;

/// <summary>
/// One limit of <c>limits.json</c>: a figure, the most it may be, and where the figure comes from. Only the client's own timings
/// can be measured yet; a limit that needs the server, the emulator, the process or the mount is shown as <b>not measured</b>
/// (never as a pass) until those readers exist.
/// </summary>
public sealed record LoadLimit
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";

    /// <summary>Where the figure comes from: client (the harness's own timings), server, emulator, process, health or mount.</summary>
    public string Source { get; init; } = "client";

    /// <summary>"service" (the call alone) or "delay" (how late it began); client limits only.</summary>
    public string Measure { get; init; } = "service";

    /// <summary>"properties" (every member but the methods), "all", or member names such as ["PulseGuide"].</summary>
    public List<string> Members { get; init; } = ["properties"];

    /// <summary>50, 95, 99, 100 for the largest, or 0 for a figure that is not a distribution (a CPU average).</summary>
    public int Percentile { get; init; } = 99;

    /// <summary>The figure may not be more than this.</summary>
    public double Max { get; init; }

    public string Unit { get; init; } = "ms";

    /// <summary>For a limit on the server's figures: which one (pulseDispatchP50Ra, pulseDispatchP50Dec, pulseDispatchSpreadRa, pulseDispatchSpreadDec, pulseDispatchP50 and pulseDispatchSpread for the worse axis, pulseDispatchP99, pulseDispatchMax, pulseAccuracyP95, pulseAccuracyMax, processCpu, workingSetGrowth, health). One the harness doesn't read yet is shown as not measured.</summary>
    public string? Figure { get; init; }

    /// <summary>The limit only applies when the client is on the server's own PC.</summary>
    public bool SamePc { get; init; }

    /// <summary>The scenarios it applies to (empty: all).</summary>
    public List<string> Scenarios { get; init; } = [];

    /// <summary>When a baseline run sets this limit (<c>--baseline</c>): it is never set below this, so a lucky baseline can't make it stricter than the plan allows.</summary>
    public double? BaselineMin { get; init; }

    /// <summary>When a baseline run sets this limit: it is never set above this, so a bad baseline can't make it outrageous.</summary>
    public double? BaselineMax { get; init; }

    /// <summary>
    /// True for a limit that depends on the load, not only on the server (a spread, a worst case): a baseline sets it only
    /// when the baseline run was of the same scenario, because six guiders on one link spread more than one does.
    /// </summary>
    public bool BaselinePerScenario { get; init; }

    /// <summary>
    /// True for a limit that is shown, with its figure, but never fails the run: a tail figure (a spread, a worst case) that moves from run to run
    /// by more than any margin a baseline gives it, so as a gate it would fail on runs where nothing changed.
    /// </summary>
    public bool Informational { get; init; }
}

/// <summary>A limit's verdict in a report: what was measured, against what, and whether it passed.</summary>
public sealed record LoadLimitRow(string Id, string Title, string Limit, string? Measured, string Status, string? Why = null)
{
    public const string Pass = "pass", Fail = "fail", NotMeasured = "not measured", Info = "info";
}

/// <summary>The limits a run is judged against, and the file they came from.</summary>
public sealed record LoadLimitSet(IReadOnlyList<LoadLimit> Limits, string File, string Origin)
{
    /// <summary>What a server may take for a figure, from the figure it showed in a clean baseline run: 10% more, or 1 ms more if that is larger, to a tenth of a millisecond.</summary>
    public static double LimitFromBaseline(double typicalMs) => Math.Ceiling(Math.Max(typicalMs * 1.1, typicalMs + 1) * 10) / 10;

    /// <summary>
    /// These limits with each one that has a <see cref="LoadLimit.BaselineMin"/> or <see cref="LoadLimit.BaselineMax"/> set from the same figure in a baseline run of the same server
    /// (so each axis is judged against its own normal, not one number for all), and how many were set. A figure the baseline didn't measure leaves its limit as it was.
    /// A limit marked <see cref="LoadLimit.BaselinePerScenario"/> is set only when <paramref name="sameScenario"/> (the baseline run was of this scenario).
    /// </summary>
    public (LoadLimitSet Set, int Changed) WithBaseline(ServerFigures baseline, string reference, bool sameScenario = true)
    {
        var changed = 0;
        var left = 0;
        var limits = Limits.Select(l =>
        {
            if (l.Figure is null || (l.BaselineMin is null && l.BaselineMax is null)) return l;
            // A spread or worst case set by another scenario's run would be judged against the wrong load: it keeps its default.
            if (l.BaselinePerScenario && !sameScenario) { left++; return l; }
            if (baseline.Resolve(l.Figure, 0, 0).Value is not { } measured) return l;
            changed++;
            return WithBaseline(l, measured, reference);
        }).ToList();
        var note = left > 0 ? "; the spread and worst limits keep their defaults, because they need a baseline of this scenario" : "";
        return (this with { Limits = limits, Origin = changed == 0 ? Origin : $"{Origin}, dispatch limits from baseline {reference}{note}" }, changed);
    }

    static LoadLimit WithBaseline(LoadLimit l, double measuredMs, string reference)
    {
        var wanted = LimitFromBaseline(measuredMs);
        var max = Math.Min(Math.Max(wanted, l.BaselineMin ?? 0), l.BaselineMax ?? double.MaxValue);
        var kept = max > wanted ? $", kept to the floor of {Fmt(max)} ms" : max < wanted ? $", kept to the ceiling of {Fmt(max)} ms" : "";
        return l with { Max = max, Title = $"{l.Title}, against this server's baseline: {Fmt(measuredMs)} ms in {reference}, and a margin{kept}" };
    }

    /// <summary>The methods of the interface the clients call; every other member the engine times is a property.</summary>
    public static readonly HashSet<string> Methods = new(["PulseGuide", "SlewToCoordinatesAsync", "SyncToCoordinates", "AbortSlew"], StringComparer.Ordinal);

    static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    sealed record FileShape(List<LoadLimit>? Limits);

    /// <summary>Reads a limits file; every problem is reported, and a file with any is refused.</summary>
    public static (LoadLimitSet? Set, IReadOnlyList<string> Problems) Parse(string json, string file, string origin)
    {
        FileShape? shape;
        try { shape = JsonSerializer.Deserialize<FileShape>(json, Json); }
        catch (JsonException ex) { return (null, [$"{file}: {ex.Message}"]); }
        if (shape?.Limits is not { Count: > 0 } limits) return (null, [$"{file}: it has no \"limits\"."]);
        var problems = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in limits)
        {
            // JSON null gets past the types: say so here, not as a crash after the run.
            if (l is null || l.Id is null || l.Source is null || l.Measure is null || l.Unit is null || l.Members is null || l.Scenarios is null)
            {
                problems.Add($"{file}: {(l?.Id is { Length: > 0 } id ? "limit " + id : "a limit")}: id, source, measure, unit, members and scenarios can't be null.");
                continue;
            }
            var name = l.Id.Length == 0 ? "a limit with no id" : $"limit {l.Id}";
            if (l.Id.Length == 0 || !seen.Add(l.Id)) problems.Add($"{file}: {name}: ids must be given, and be different.");
            if (l.Source is not ("client" or "server" or "emulator" or "process" or "health" or "mount"))
                problems.Add($"{file}: {name}: source \"{l.Source}\" isn't client, server, emulator, process, health or mount.");
            if (l.Measure is not ("service" or "delay")) problems.Add($"{file}: {name}: measure \"{l.Measure}\" isn't service or delay.");
            if (l.Percentile is not (0 or 50 or 95 or 99 or 100)) problems.Add($"{file}: {name}: percentile {l.Percentile} isn't 50, 95, 99, 100 (the largest) or 0 (a single figure).");
            if (l.Max <= 0) problems.Add($"{file}: {name}: max must be more than 0.");
            if (l.BaselineMin is <= 0 || l.BaselineMax is <= 0 || l.BaselineMin > l.BaselineMax)
                problems.Add($"{file}: {name}: baselineMin and baselineMax must be more than 0, with baselineMin not above baselineMax.");
            if (l.Members.Count == 0) problems.Add($"{file}: {name}: members is empty.");
        }
        return problems.Count > 0 ? (null, problems) : (new LoadLimitSet(limits, file, origin), []);
    }

    /// <summary>The limits judged slot by slot: a limit read from the server's own figures, which differ from slot to slot.</summary>
    static bool IsPerSlot(LoadLimit l) => l.Figure is not null && l.Source is "server" or "health";

    /// <summary>
    /// <paramref name="common"/> (the rows from <see cref="Evaluate"/>) with each server-figure limit judged once for every slot, against that slot's own figures and
    /// its own limit set (<paramref name="slotLimits"/>, set from that slot's baseline, else these limits): its row is named for the slot (<c>id@slot6</c>).
    /// </summary>
    public List<LoadLimitRow> PerSlot(List<LoadLimitRow> common, string scenarioId, IReadOnlyList<LoadMemberRow> members, bool clientOnServerPc,
        IReadOnlyDictionary<int, ServerFigures> servers, IReadOnlyDictionary<int, LoadLimitSet>? slotLimits, double runSeconds, HostFigures? host, EmulatorFigures? emulator)
    {
        var perSlot = Limits.Where(IsPerSlot).Select(l => l.Id).ToHashSet();
        var bySlot = servers.OrderBy(s => s.Key).Select(s => (Slot: s.Key,
            Rows: (slotLimits?.GetValueOrDefault(s.Key) ?? this).Evaluate(scenarioId, members, clientOnServerPc, s.Value, runSeconds, host, emulator).ToDictionary(r => r.Id))).ToList();
        var rows = new List<LoadLimitRow>();
        foreach (var row in common)
        {
            if (!perSlot.Contains(row.Id)) { rows.Add(row); continue; }
            foreach (var (slot, slotRows) in bySlot)
                if (slotRows.GetValueOrDefault(row.Id) is { } r) rows.Add(r with { Id = $"{r.Id}@slot{slot}", Title = $"{r.Title}, slot {slot}" });
        }
        return rows;
    }

    /// <summary>Judges a run: one row for every limit that applies to the scenario.</summary>
    public List<LoadLimitRow> Evaluate(string scenarioId, IReadOnlyList<LoadMemberRow> members, bool clientOnServerPc, ServerFigures? server = null, double runSeconds = 0, HostFigures? host = null, EmulatorFigures? emulator = null)
    {
        var rows = new List<LoadLimitRow>();
        foreach (var l in Limits)
        {
            if (l.Scenarios.Count > 0 && !l.Scenarios.Contains(scenarioId, StringComparer.OrdinalIgnoreCase)) continue;
            var limit = $"{(l.Percentile == 100 ? "max " : l.Percentile == 0 ? "" : "p" + l.Percentile + " ")}≤ {Fmt(l.Max)} {l.Unit}";
            if (l.Source != "client")
            {
                // The server's process CPU and working set can also be read from Windows (a COM server's process, or a local Alpaca server's), whatever the server reports.
                FigureResult? fromHost = l.Figure switch
                {
                    "processCpu" when host?.ServerCpuAvg is { } cpu => new FigureResult(cpu, $"read from Windows: {host.ServerProcess}", false),
                    // The mount's own end of the link is the better witness of a pulse than the server's account of it.
                    "pulseAccuracyP95" when emulator is { Matched: > 0 } => new FigureResult(emulator.LengthErrorP95, $"seen at the mount by the emulator, {emulator.Matched:N0} pulses", false),
                    "pulseAccuracyMax" when emulator is { Matched: > 0 } => new FigureResult(emulator.LengthErrorMax, $"seen at the mount by the emulator, {emulator.Matched:N0} pulses", false),
                    "workingSetGrowth" when HostGrowth(host) is { } growth => new FigureResult(growth, $"read from Windows: {host!.ServerProcess}", false),
                    _ => null
                };
                if (fromHost is null && (l.Figure is null || server is null || server.Source == "none"))
                {
                    rows.Add(new(l.Id, l.Title, limit, null, LoadLimitRow.NotMeasured,
                        l.Figure is null ? $"needs the {l.Source}'s figures, which the harness doesn't read yet" : "the server gave no figures of its own"));
                    continue;
                }
                var figure = fromHost ?? server!.Resolve(l.Figure!, runSeconds, l.Max);
                if (figure.Value is not { } value)
                {
                    rows.Add(new(l.Id, l.Title, limit, null, LoadLimitRow.NotMeasured, figure.Why));
                    continue;
                }
                rows.Add(new(l.Id, l.Title, limit, $"{Fmt(value)} {l.Unit}{(figure.Text is null ? "" : " (" + figure.Text + ")")}",
                    l.Informational ? LoadLimitRow.Info : figure.Fails || value > l.Max ? LoadLimitRow.Fail : LoadLimitRow.Pass));
                continue;
            }
            if (l.SamePc && !clientOnServerPc)
            {
                rows.Add(new(l.Id, l.Title, limit, null, LoadLimitRow.NotMeasured, "the client isn't on the server's PC"));
                continue;
            }
            var chosen = members.Where(m => m.Calls > 0 && Selects(l, m.Member)).ToList();
            if (chosen.Count == 0)
            {
                rows.Add(new(l.Id, l.Title, limit, null, LoadLimitRow.NotMeasured, "the scenario makes no such calls"));
                continue;
            }
            var worst = chosen.Select(m => (m.Member, Value: Figure(l, m))).MaxBy(x => x.Value);
            var status = l.Informational ? LoadLimitRow.Info : worst.Value <= l.Max ? LoadLimitRow.Pass : LoadLimitRow.Fail;
            rows.Add(new(l.Id, l.Title, limit, $"{Fmt(worst.Value)} {l.Unit}{(chosen.Count > 1 || l.Members[0] == "properties" ? " (" + worst.Member + ")" : "")}", status));
        }
        return rows;
    }

    /// <summary>Working set growth after the first hour, from the server process's own working set (per-minute points).</summary>
    static double? HostGrowth(HostFigures? host)
    {
        var after = host?.Points.Where(x => x.ServerWorkingSetMb is > 0 && x.Seconds >= 3600).OrderBy(x => x.Seconds).ToList();
        return after is { Count: >= 2 } ? (after[^1].ServerWorkingSetMb!.Value - after[0].ServerWorkingSetMb!.Value) / after[0].ServerWorkingSetMb!.Value * 100 : null;
    }

    // A camera's own calls (Camera.*) are the camera's, not the telescope server's: only a limit that names one judges it.
    static bool Selects(LoadLimit l, string member)
        => l.Members.Contains(member, StringComparer.Ordinal)
           || !member.StartsWith("Camera.", StringComparison.Ordinal) && (l.Members.Contains("all") || (l.Members.Contains("properties") && !Methods.Contains(member)));

    static double Figure(LoadLimit l, LoadMemberRow m) => (l.Measure, l.Percentile) switch
    {
        ("service", 50) => m.ServiceP50, ("service", 95) => m.ServiceP95, ("service", 99) => m.ServiceP99, ("service", _) => m.ServiceMax,
        (_, 50) => m.DelayP50, (_, 95) => m.DelayP95, (_, 99) => m.DelayP99, _ => m.DelayMax
    };

    static string Fmt(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>Whether a client reaching this target is on the server's own PC: a COM driver always is; an Alpaca host must be this machine.</summary>
    public static bool IsSamePc(TestTarget target)
        => target.Kind == TargetKind.Com
           || target.Host.Trim().ToLowerInvariant() is "localhost" or "127.0.0.1" or "::1" or "[::1]"
           || string.Equals(target.Host.Trim(), Environment.MachineName, StringComparison.OrdinalIgnoreCase);
}

/// <summary>How a run compares with an earlier one: each member's p99s, and the limits that changed.</summary>
public sealed record LoadComparison
{
    public string BaselineId { get; init; } = "";
    public string BaselineReference { get; init; } = "";
    public DateTimeOffset BaselineStarted { get; init; }
    public List<LoadComparisonRow> Rows { get; init; } = [];
    public List<string> LimitChanges { get; init; } = [];
    public List<string> Notes { get; init; } = [];

    /// <summary>A figure that moved by more than this share of the earlier one counts as changed.</summary>
    public const double Noticeable = 0.2;

    public static LoadComparison Build(RunReport baseline, LoadSummary now, IReadOnlyList<LoadLimitRow> nowLimits)
    {
        var before = baseline.Load!;
        var result = new LoadComparison { BaselineId = baseline.Id, BaselineReference = baseline.Reference, BaselineStarted = baseline.Started };
        if (before.ScenarioId != now.ScenarioId) result.Notes.Add($"The earlier run was scenario {before.ScenarioId}, not {now.ScenarioId}: the figures are not like for like.");
        if (!string.Equals(before.Machine, now.Machine, StringComparison.OrdinalIgnoreCase)) result.Notes.Add($"The earlier run was on {before.Machine ?? "another PC"}.");
        foreach (var m in now.Members)
        {
            var b = before.Members.FirstOrDefault(x => x.Member == m.Member);
            if (b is null) continue;
            result.Rows.Add(new LoadComparisonRow(m.Member, "service p99", b.ServiceP99, m.ServiceP99));
            result.Rows.Add(new LoadComparisonRow(m.Member, "delay p99", b.DelayP99, m.DelayP99));
            if (b.Errors != m.Errors) result.Rows.Add(new LoadComparisonRow(m.Member, "errors", b.Errors, m.Errors));
        }
        foreach (var n in nowLimits)
        {
            var b = before.Limits.FirstOrDefault(x => x.Id == n.Id);
            if (b is not null && b.Status != n.Status) result.LimitChanges.Add($"{n.Title}: {b.Status} → {n.Status}");
        }
        return result;
    }
}

/// <summary>One figure, before and after. Lower is better for all of them.</summary>
public sealed record LoadComparisonRow(string Member, string Figure, double Before, double After)
{
    [JsonIgnore]
    public double? Change => Before > 0 ? (After - Before) / Before : null;

    [JsonIgnore]
    public string Verdict => Change is { } c ? (c > LoadComparison.Noticeable ? "slower" : c < -LoadComparison.Noticeable ? "faster" : "same") : After > Before ? "worse" : "same";
}
