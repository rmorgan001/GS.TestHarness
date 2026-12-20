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

using System.Text.Json;
using System.Text.Json.Serialization;

namespace GS.TestHarness.Engine;

// The figures the servers report about themselves: the gs.* ASCOM actions on GS.Mounts (over COM) and GreenSwampAlpaca (over Alpaca),
// one JSON shape and one reader for both (field names in camelCase, times in milliseconds).

/// <summary>One lane of the link (Express or Normal): what <c>IMountApiLaneStatistics</c> and <c>gs.linkstatistics</c> give.</summary>
public sealed record LaneFigures
{
    public double AverageQueueWaitMs { get; init; }
    public double MaximumQueueWaitMs { get; init; }
    public double AverageRoundTripMs { get; init; }
    public double Percentile95RoundTripMs { get; init; }
    public double MaximumRoundTripMs { get; init; }
    public int Timeouts { get; init; }
    public int Resyncs { get; init; }
    public int Retries { get; init; }
    public int LateReplies { get; init; }
}

public sealed record LinkFigures
{
    public LaneFigures? Express { get; init; }
    public LaneFigures? Normal { get; init; }
    public double? PollTargetMs { get; init; }
    public double? PollAchievedMs { get; init; }
}

public sealed record Spread
{
    public double P50 { get; init; }
    public double P95 { get; init; }
    public double P99 { get; init; }
    public double Max { get; init; }
}

public sealed record AccuracySpread
{
    public double P95 { get; init; }
    public double Max { get; init; }
}

/// <summary>One axis's pulses: how many, and the spans the test judges (null where the mount has no such stage, as an alt-az mount has no worker).</summary>
public sealed record PulseAxisFigures
{
    public int Count { get; init; }
    public int Refused { get; init; }
    public Spread? LockWait { get; init; }
    public Spread? Wake { get; init; }
    public Spread? Dispatch { get; init; }
    public AccuracySpread? Accuracy { get; init; }
}

public sealed record PulseFigures
{
    public PulseAxisFigures? Ra { get; init; }
    public PulseAxisFigures? Dec { get; init; }
}

public sealed record HealthFigure
{
    public string Name { get; init; } = "";
    public string Status { get; init; } = "";
    public double? Value { get; init; }
    public string? Unit { get; init; }
    public double? Amber { get; init; }
    public double? Red { get; init; }
    public DateTimeOffset? SinceUtc { get; init; }
    public double AmberSeconds { get; init; }
    public double RedSeconds { get; init; }
}

public sealed record ProcessFigures
{
    public double CpuPercent { get; init; }
    public double WorkingSetMb { get; init; }
    public double PrivateMb { get; init; }
    public double GcPauseMsMax { get; init; }
    public double GcPauseMsTotal { get; init; }
    public int Gen2Collections { get; init; }
    public int ThreadPoolQueueLength { get; init; }
    public int Threads { get; init; }
    public int Handles { get; init; }
    public double UptimeSeconds { get; init; }
}

/// <summary>Everything read from the server at one moment of the run.</summary>
public sealed record ServerSample
{
    /// <summary>Seconds into the run.</summary>
    public double Seconds { get; init; }
    public LinkFigures? Link { get; init; }
    public PulseFigures? Pulses { get; init; }
    public List<HealthFigure>? Health { get; init; }
    public ProcessFigures? Process { get; init; }
}

/// <summary>The few figures kept for every sample, for the "over time" part of a report.</summary>
public sealed record ServerPoint(double Seconds, double? CpuPercent, double? WorkingSetMb, double? ExpressP95Ms, double? NormalP95Ms, double? PollAchievedMs);

/// <summary>What was read from the server over a run: the first and last samples in full, and a point for each.</summary>
public sealed record ServerFigures
{
    /// <summary>"gs.* actions", "MountApi" (link figures only), or "none" (client side only).</summary>
    public string Source { get; init; } = "none";
    public List<string> Notes { get; init; } = [];
    public ServerSample? First { get; init; }
    public ServerSample? Last { get; init; }
    public List<ServerPoint> Points { get; init; } = [];

    /// <summary>A server figure a limit asks for, by name, and what it was; null Value means it wasn't measured (and <see cref="FigureResult.Why"/> says why).</summary>
    public FigureResult Resolve(string figure, double runSeconds, double limit)
    {
        FigureResult Axes(Func<PulseAxisFigures, double?> pick, string what)
        {
            var values = new[] { Last?.Pulses?.Ra, Last?.Pulses?.Dec }.Where(a => a is not null).Select(a => pick(a!)).Where(v => v is not null).Select(v => v!.Value).ToList();
            return values.Count == 0 ? FigureResult.None($"the server reported no {what}") : FigureResult.Of(values.Max());
        }
        static FigureResult One(PulseAxisFigures? axis, Func<PulseAxisFigures, double?> pick, string what)
            => axis is not null && pick(axis) is { } v ? FigureResult.Of(v) : FigureResult.None($"the server reported no {what}");
        switch (figure)
        {
            case "pulseDispatchP50Ra": return One(Last?.Pulses?.Ra, a => a.Dispatch?.P50, "RA pulse dispatch figure");
            case "pulseDispatchP50Dec": return One(Last?.Pulses?.Dec, a => a.Dispatch?.P50, "Dec pulse dispatch figure");
            case "pulseDispatchSpreadRa": return One(Last?.Pulses?.Ra, a => a.Dispatch is { } d ? d.P99 - d.P50 : null, "RA pulse dispatch figure");
            case "pulseDispatchSpreadDec": return One(Last?.Pulses?.Dec, a => a.Dispatch is { } d ? d.P99 - d.P50 : null, "Dec pulse dispatch figure");
            case "pulseDispatchP50": return Axes(a => a.Dispatch?.P50, "pulse dispatch figure");
            case "pulseDispatchSpread": return Axes(a => a.Dispatch is { } d ? d.P99 - d.P50 : null, "pulse dispatch figure");
            case "pulseDispatchP99": return Axes(a => a.Dispatch?.P99, "pulse dispatch figure");
            case "pulseDispatchMax": return Axes(a => a.Dispatch?.Max, "pulse dispatch figure");
            case "pulseAccuracyP95": return Axes(a => a.Accuracy?.P95, "pulse accuracy figure");
            case "pulseAccuracyMax": return Axes(a => a.Accuracy?.Max, "pulse accuracy figure");
            case "processCpu":
                return Last?.Process is { } p ? FigureResult.Of(p.CpuPercent) : FigureResult.None("the server reported no process figures");
            case "workingSetGrowth":
            {
                var after = Points.Where(x => x.WorkingSetMb is > 0 && x.Seconds >= 3600).OrderBy(x => x.Seconds).ToList();
                if (after.Count < 2) return FigureResult.None("the run is shorter than an hour, or the server reported no working set");
                var (from, to) = (after[0].WorkingSetMb!.Value, after[^1].WorkingSetMb!.Value);
                return FigureResult.Of((to - from) / from * 100);
            }
            case "health":
            {
                if (Last?.Health is not { Count: > 0 } checks) return FigureResult.None("the server reported no health checks");
                var seconds = Math.Max(1, runSeconds);
                var red = checks.Where(c => c.RedSeconds > 0).OrderByDescending(c => c.RedSeconds).FirstOrDefault();
                var worst = checks.OrderByDescending(c => c.AmberSeconds).First();
                var share = worst.AmberSeconds / seconds * 100;
                return red is not null
                    ? new FigureResult(share, $"{red.Name} red for {red.RedSeconds:0.#} s", Fails: true)
                    : new FigureResult(share, share > 0 ? $"{worst.Name} amber {share:0.##}% of the run" : "none amber or red", Fails: false);
            }
            default:
                return FigureResult.None("the harness doesn't read this figure yet");
        }
    }
}

/// <summary>A server figure for a limit: its value (or why there is none), and for a figure that isn't a plain number the words for it.</summary>
public sealed record FigureResult(double? Value, string? Text, bool Fails, string? Why = null)
{
    public static FigureResult Of(double value) => new(value, null, false);
    public static FigureResult None(string why) => new(null, null, false, why);
}

/// <summary>What the engine asks of whatever reads the server: begin (reset, first sample), sample every so often, and the result.</summary>
public interface IServerFigureSource
{
    Task BeginAsync(ITimedTelescopeSession control, TimeSpan timeout);
    Task SampleAsync(ITimedTelescopeSession control, TimeSpan timeout, double seconds);
    ServerFigures Result();
}

/// <summary>
/// Reads the <c>gs.*</c> actions through the telescope client the harness already holds: the same for COM and Alpaca, as the Action goes
/// the same way. A server that doesn't list <c>gs.linkstatistics</c> in SupportedActions falls back to <paramref name="apiLink"/> (GS.Mounts'
/// mount API, read only) if given, else is measured from the client side only, and the report says so. A failed read is a note, never a failed run.
/// </summary>
public sealed class ServerFigureReader(Func<Task<LinkFigures?>>? apiLink = null) : IServerFigureSource
{
    public static readonly string[] Actions = ["gs.linkstatistics", "gs.pulsetimings", "gs.health", "gs.process"];
    public const string Reset = "gs.metrics.reset";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true, NumberHandling = JsonNumberHandling.AllowReadingFromString, ReadCommentHandling = JsonCommentHandling.Skip
    };

    private readonly List<string> _notes = [];
    private readonly List<ServerSample> _samples = [];
    private HashSet<string> _supported = new(StringComparer.OrdinalIgnoreCase);
    private string _source = "none";
    private readonly HashSet<string> _failed = new(StringComparer.OrdinalIgnoreCase);

    public async Task BeginAsync(ITimedTelescopeSession control, TimeSpan timeout)
    {
        try
        {
            var listed = await control.RunAsync(t => t.SupportedActions.ToList(), timeout);
            _supported = new HashSet<string>(listed.Where(a => a is not null), StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _notes.Add($"SupportedActions couldn't be read ({AscomError.Describe(ex)}).");
        }
        if (_supported.Contains("gs.linkstatistics"))
        {
            _source = "gs.* actions";
            if (_supported.Contains(Reset))
            {
                try { await control.RunAsync(t => t.Action(Reset, ""), timeout); }
                catch (Exception ex) when (ex is not OperationCanceledException) { _notes.Add($"{Reset} failed ({AscomError.Describe(ex)}): the figures include what happened before the run."); }
            }
            else _notes.Add($"The server doesn't list {Reset}: the figures include what happened before the run.");
            foreach (var missing in Actions.Where(a => !_supported.Contains(a)))
                _notes.Add($"The server doesn't list {missing}: its figures are not measured.");
        }
        else if (apiLink is not null && await ReadApiAsync() is not null)
        {
            _source = "MountApi";
            _notes.Add("The server has no gs.* actions yet: the link figures come from its mount API, and pulse timings, health and process figures are not measured.");
        }
        else _notes.Add("The server offers no figures of its own (no gs.* actions): this run is measured from the client side only.");
        await SampleAsync(control, timeout, 0);
    }

    public async Task SampleAsync(ITimedTelescopeSession control, TimeSpan timeout, double seconds)
    {
        if (_source == "none") return;
        LinkFigures? link = null;
        PulseFigures? pulses = null;
        List<HealthFigure>? health = null;
        ProcessFigures? process = null;
        if (_source == "MountApi") link = await ReadApiAsync();
        else
        {
            link = await ReadAsync<LinkFigures>(control, timeout, "gs.linkstatistics");
            pulses = await ReadAsync<PulseFigures>(control, timeout, "gs.pulsetimings");
            health = await ReadAsync<List<HealthFigure>>(control, timeout, "gs.health");
            process = await ReadAsync<ProcessFigures>(control, timeout, "gs.process");
        }
        _samples.Add(new ServerSample { Seconds = seconds, Link = link, Pulses = pulses, Health = health, Process = process });
    }

    private async Task<LinkFigures?> ReadApiAsync()
    {
        try { return await apiLink!(); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_failed.Add("api")) _notes.Add($"The mount API couldn't be read ({AscomError.Describe(ex)}).");
            return null;
        }
    }

    private async Task<T?> ReadAsync<T>(ITimedTelescopeSession control, TimeSpan timeout, string action) where T : class
    {
        if (!_supported.Contains(action)) return null;
        try
        {
            var text = await control.RunAsync(t => t.Action(action, ""), timeout);
            return JsonSerializer.Deserialize<T>(text, Json);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_failed.Add(action)) _notes.Add($"{action} couldn't be read ({(ex is JsonException ? "its reply isn't the expected JSON: " + ex.Message : AscomError.Describe(ex))}).");
            return null;
        }
    }

    public ServerFigures Result() => new()
    {
        Source = _source, Notes = _notes,
        First = _samples.FirstOrDefault(), Last = _samples.Count > 1 ? _samples[^1] : _samples.FirstOrDefault(),
        Points = [.. _samples.Select(s => new ServerPoint(s.Seconds, s.Process?.CpuPercent, s.Process?.WorkingSetMb,
            s.Link?.Express?.Percentile95RoundTripMs, s.Link?.Normal?.Percentile95RoundTripMs, s.Link?.PollAchievedMs))]
    };
}
