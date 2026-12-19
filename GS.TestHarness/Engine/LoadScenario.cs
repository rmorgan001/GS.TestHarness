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
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ASCOM.Common.DeviceInterfaces;

namespace GS.TestHarness.Engine;

/// <summary>
/// A length of time written in a scenario file as text: "100ms", "1s", "60s", "5m", "2h". Plain numbers aren't taken: a bare
/// 15 could be seconds or minutes.
/// </summary>
[JsonConverter(typeof(LoadDurationConverter))]
public readonly record struct LoadDuration(TimeSpan Value)
{
    private static readonly Regex Form = new(@"^\s*(\d+(?:\.\d+)?)\s*(ms|s|m|h)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool TryParse(string? text, out LoadDuration duration)
    {
        duration = default;
        if (text is null || Form.Match(text) is not { Success: true } m) return false;
        var n = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        duration = new LoadDuration(m.Groups[2].Value.ToLowerInvariant() switch
        {
            "ms" => TimeSpan.FromMilliseconds(n),
            "s" => TimeSpan.FromSeconds(n),
            "m" => TimeSpan.FromMinutes(n),
            _ => TimeSpan.FromHours(n)
        });
        return duration.Value > TimeSpan.Zero;
    }

    public override string ToString() => Value.TotalMilliseconds < 1000 ? $"{Value.TotalMilliseconds:0.###} ms" : $"{Value.TotalSeconds:0.###} s";
}

public sealed class LoadDurationConverter : JsonConverter<LoadDuration>
{
    public override LoadDuration Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => reader.TokenType == JsonTokenType.String && LoadDuration.TryParse(reader.GetString(), out var d) ? d
            : throw new JsonException("a time such as \"100ms\", \"1s\", \"5m\" or \"2h\" (a unit is needed)");

    public override void Write(Utf8JsonWriter writer, LoadDuration value, JsonSerializerOptions options)
        => writer.WriteStringValue($"{value.Value.TotalMilliseconds.ToString(CultureInfo.InvariantCulture)}ms");
}

/// <summary>How a scenario's server polling is set ("poll": { "server": "100ms" }): how often the server's own figures are read, where it offers them.</summary>
public sealed record LoadPoll
{
    public LoadDuration? Server { get; init; }
}

/// <summary>A client that pulse-guides: random lengths in <see cref="Ms"/>, alternating directions per axis.</summary>
public sealed record LoadPulse
{
    public LoadDuration Every { get; init; }

    /// <summary>"ra", "dec" or "both".</summary>
    public string Axes { get; init; } = "both";

    /// <summary>The shortest and longest pulse, in milliseconds.</summary>
    public int[] Ms { get; init; } = [];
}

/// <summary>A client that slews now and then.</summary>
public sealed record LoadSlew
{
    public LoadDuration Every { get; init; }

    /// <summary>Where it slews to: "limits" (anywhere the mount's limits allow).</summary>
    public string Within { get; init; } = "limits";
}

/// <summary>One kind of client: <see cref="Count"/> of them, each its own driver connection, doing what is set.</summary>
public sealed record LoadClient
{
    public string Name { get; init; } = "";
    public int Count { get; init; } = 1;

    /// <summary>ITelescopeV4 properties read, <see cref="Hz"/> times a second each round.</summary>
    public string[] Read { get; init; } = [];
    public double? Hz { get; init; }
    public LoadPulse? Pulse { get; init; }
    public LoadSlew? Slew { get; init; }

    /// <summary>A camera the harness drives: this client takes exposures instead of calling the telescope (see <see cref="LoadCamera"/>).</summary>
    public LoadCamera? Camera { get; init; }

    /// <summary>Whether this client moves the mount (pulses or slews).</summary>
    [JsonIgnore]
    public bool DrivesMotion => Pulse is not null || Slew is not null;
}

/// <summary>Something that happens to a client at a set time: drop, stall, reconnect, sync, ratechange, or a prompt for the user.</summary>
public sealed record LoadEvent
{
    public LoadDuration At { get; init; }
    public string Client { get; init; } = "";

    /// <summary>drop, stall, reconnect, sync, ratechange or prompt.</summary>
    public string Do { get; init; } = "";

    /// <summary>For a prompt: what the user is asked to do.</summary>
    public string? Text { get; init; }

    /// <summary>For a prompt: what it is for. "outage" (the user breaks the link: calls must start failing within 2 s) or "recovery" (the user restores it: calls must answer again).</summary>
    public string? Expect { get; init; }

    /// <summary>For slowreply and silence: how long, in milliseconds.</summary>
    public int? Ms { get; init; }
}

/// <summary>The load generators a scenario turns on.</summary>
public sealed record LoadGenerators
{
    /// <summary>The CPU hog's share, 0 to 100 (0: off).</summary>
    public int Cpu { get; init; }
    public bool Disk { get; init; }

    /// <summary>A Defender quick scan (skipped, with a note, if MpCmdRun.exe isn't there).</summary>
    public bool Defender { get; init; }
}

/// <summary>What a scenario needs of the run.</summary>
public sealed record LoadNeeds
{
    /// <summary>The scenario slews or pulses the mount: the Motion switch must be on.</summary>
    public bool Motion { get; init; }

    /// <summary>"simulator" or "real" (what the mount behind the driver must be).</summary>
    public string Mount { get; init; } = "simulator";

    /// <summary>Camera roles the user must name before the run (imaging1, imaging2, guide), for the guided real-mount scenarios.</summary>
    public List<string> Cameras { get; init; } = [];
}

/// <summary>A Load scenario, as its JSON file says: who the clients are, what they do and for how long (see <see cref="LoadScenarios"/>).</summary>
public sealed record LoadScenario
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public double Minutes { get; init; }
    public int[] Slots { get; init; } = [1];
    public LoadPoll Poll { get; init; } = new();
    public List<LoadClient> Clients { get; init; } = [];
    public List<LoadEvent> Events { get; init; } = [];
    public LoadGenerators Load { get; init; } = new();
    public LoadNeeds Needs { get; init; } = new();

    [JsonIgnore]
    public TimeSpan Length => TimeSpan.FromMinutes(Minutes);
}

/// <summary>Reads and checks scenario files. A file that can't be run is refused with every reason, not run with part of it.</summary>
public static class LoadScenarios
{
    /// <summary>Events for the mount emulator, not a client: slowreply (the next query is answered after "ms"), silence (no replies for "ms"), badreply (the next reply is garbled), unplug (the link goes away for good).</summary>
    public static readonly string[] EmulatorEventKinds = ["slowreply", "silence", "badreply", "unplug"];

    public static readonly string[] EventKinds = ["drop", "stall", "reconnect", "sync", "ratechange", "prompt", .. EmulatorEventKinds];
    public static readonly string[] PulseAxes = ["ra", "dec", "both"];
    public const int MaxPulseMs = 5000;
    public const double MaxHz = 100;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    /// <summary>The ITelescopeV4 properties a client may read, by name (case as the interface has it).</summary>
    private static readonly Dictionary<string, PropertyInfo> Readable = typeof(ITelescopeV4)
        .GetProperties().Where(p => p.CanRead && p.GetIndexParameters().Length == 0)
        .Concat(typeof(ITelescopeV4).GetInterfaces().SelectMany(i => i.GetProperties()).Where(p => p.CanRead && p.GetIndexParameters().Length == 0))
        .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

    /// <summary>The scenario in <paramref name="json"/>, or every reason it can't be used.</summary>
    public static (LoadScenario? Scenario, IReadOnlyList<string> Problems) Parse(string json)
    {
        LoadScenario? scenario;
        try
        {
            scenario = JsonSerializer.Deserialize<LoadScenario>(json, Json);
        }
        catch (JsonException ex)
        {
            return (null, [$"not a scenario file: {ex.Message}"]);
        }
        if (scenario is null) return (null, ["the file is empty."]);
        var problems = Validate(scenario);
        return problems.Count == 0 ? (scenario, []) : (null, problems);
    }

    public static IReadOnlyList<string> Validate(LoadScenario s)
    {
        var problems = new List<string>();
        void Bad(string text) => problems.Add(text);

        if (s.Id.Length == 0) Bad("\"id\" is needed (such as \"S5\").");
        else if (!Regex.IsMatch(s.Id, @"^[A-Za-z0-9_-]{1,40}$")) Bad($"\"id\" {s.Id} can only have letters, numbers, - and _.");
        if (s.Name.Length == 0) Bad("\"name\" is needed.");
        if (!(s.Minutes > 0)) Bad("\"minutes\" must be above 0.");
        if (s.Slots.Length == 0 || s.Slots.Any(n => n is < 1 or > LoadCli.MaxSlot) || s.Slots.Distinct().Count() != s.Slots.Length)
            Bad($"\"slots\" are different numbers from 1 to {LoadCli.MaxSlot}.");
        if (s.Load.Cpu is < 0 or > 100) Bad("\"load.cpu\" is a percentage from 0 to 100.");
        if (s.Needs.Mount is not ("simulator" or "real")) Bad("\"needs.mount\" is \"simulator\" or \"real\".");
        if (s.Poll.Server is { } poll && poll.Value < TimeSpan.FromMilliseconds(10)) Bad("\"poll.server\" can't be shorter than 10ms.");
        if (s.Clients.Count == 0) Bad("at least one client is needed.");

        foreach (var name in s.Clients.GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key))
            Bad($"two clients are called \"{name}\".");
        foreach (var c in s.Clients)
        {
            var who = c.Name.Length == 0 ? "a client with no name" : $"client \"{c.Name}\"";
            if (c.Name.Length == 0) Bad("every client needs a \"name\".");
            if (c.Count is < 1 or > 100) Bad($"{who}: \"count\" is from 1 to 100.");
            foreach (var member in c.Read)
                if (!Readable.ContainsKey(member)) Bad($"{who}: \"{member}\" isn't a Telescope property that can be read.");
            if (c.Read.Length > 0 && c.Hz is not > 0 or > MaxHz) Bad($"{who}: \"hz\" (reads a second) is above 0 and at most {MaxHz:0}.");
            if (c.Read.Length == 0 && c.Hz is not null) Bad($"{who}: \"hz\" is for a client that reads something.");
            if (c.Read.Length == 0 && !c.DrivesMotion && c.Camera is null) Bad($"{who} does nothing: give it \"read\", \"pulse\", \"slew\" or \"camera\".");
            if (c.Camera is { } cam)
            {
                if (c.Count != 1) Bad($"{who}: a camera client is one camera (\"count\": 1).");
                if (c.Read.Length > 0 || c.DrivesMotion) Bad($"{who}: a camera client only takes exposures.");
                if (string.IsNullOrWhiteSpace(cam.Role)) Bad($"{who}: \"camera.role\" is needed (imaging1, imaging2 or guide).");
                if (cam.Exposure.Value <= TimeSpan.Zero || cam.Exposure.Value > TimeSpan.FromMinutes(10)) Bad($"{who}: \"camera.exposure\" is above 0 and at most 10 minutes.");
            }
            if (c.Pulse is { } p)
            {
                if (p.Every.Value <= TimeSpan.Zero) Bad($"{who}: \"pulse.every\" is needed.");
                if (!PulseAxes.Contains(p.Axes)) Bad($"{who}: \"pulse.axes\" is \"ra\", \"dec\" or \"both\".");
                if (p.Ms.Length != 2 || p.Ms[0] < 1 || p.Ms[1] < p.Ms[0] || p.Ms[1] > MaxPulseMs)
                    Bad($"{who}: \"pulse.ms\" is [shortest, longest], from 1 to {MaxPulseMs}.");
            }
            if (c.Slew is { } sl)
            {
                if (sl.Every.Value <= TimeSpan.Zero) Bad($"{who}: \"slew.every\" is needed.");
                if (sl.Within != "limits") Bad($"{who}: \"slew.within\" is \"limits\".");
            }
            if (c.DrivesMotion && !s.Needs.Motion) Bad($"{who} moves the mount, so \"needs.motion\" must be true.");
        }

        foreach (var e in s.Events)
        {
            var what = $"event \"{e.Do}\" at {e.At}";
            if (!EventKinds.Contains(e.Do)) { Bad($"event at {e.At}: \"do\" is one of {string.Join(", ", EventKinds)}."); continue; }
            if (e.At.Value <= TimeSpan.Zero || e.At.Value >= s.Length) Bad($"{what}: \"at\" must be inside the run.");
            if (e.Do == "prompt")
            {
                if (string.IsNullOrWhiteSpace(e.Text)) Bad($"{what}: a prompt needs its \"text\".");
                if (e.Expect is not (null or "outage" or "recovery")) Bad($"{what}: \"expect\" is outage or recovery.");
                continue;
            }
            if (EmulatorEventKinds.Contains(e.Do))
            {
                if (e.Do is "slowreply" or "silence" && e.Ms is not > 0) Bad($"{what}: \"ms\" must be given, more than 0.");
                continue;
            }
            var target = s.Clients.FirstOrDefault(c => string.Equals(c.Name, e.Client, StringComparison.OrdinalIgnoreCase));
            if (target is null) { Bad($"{what}: there is no client \"{e.Client}\"."); continue; }
            // A client that is driving the mount can't be dropped or stalled: it could leave the mount moving.
            if (e.Do is "drop" or "stall" && target.DrivesMotion)
                Bad($"{what}: client \"{target.Name}\" moves the mount, and a dropped or stalled client could leave it moving.");
        }
        return problems;
    }

    /// <summary>Reads a scenario file; the problems name the file.</summary>
    public static async Task<(LoadScenario? Scenario, IReadOnlyList<string> Problems)> LoadAsync(string path)
    {
        string text;
        try { text = await File.ReadAllTextAsync(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, [$"{path}: {ex.Message}"]);
        }
        var (scenario, problems) = Parse(text);
        return (scenario, [.. problems.Select(p => $"{Path.GetFileName(path)}: {p}")]);
    }
}
