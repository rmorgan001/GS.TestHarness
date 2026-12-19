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

/// <summary>How the harness reaches the mount.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TargetKind>))]
public enum TargetKind
{
    /// <summary>An Alpaca server, over HTTP.</summary>
    Alpaca,

    /// <summary>An ASCOM driver on this computer, through COM (Windows only).</summary>
    Com
}

/// <summary>
/// The server under test, which is also the source code findings point at. Each is reached one way only:
/// GSServer through its COM driver, GreenSwampAlpaca over Alpaca.
/// </summary>
[JsonConverter(typeof(CodebaseJsonConverter))]
public enum Codebase
{
    /// <summary>GSServer: the ASCOM.GS.Sky.Telescope COM driver.</summary>
    GSServer,

    /// <summary>GreenSwampAlpaca: the Alpaca server.</summary>
    GreenSwampAlpaca,

    /// <summary>GS.Mounts: the ASCOM.GS.Mounts.TelescopeN COM drivers (one per slot).</summary>
    GSMounts
}

/// <summary>
/// How a server is named to the user: by how it is reached, COM or Alpaca. The <see cref="Codebase"/> names (GSServer, GreenSwampAlpaca) are
/// only the harness's own labels for which source code a server's findings point into; they are not server types, and are never shown.
/// </summary>
public static class CodebaseExtensions
{
    /// <summary>"COM" or "Alpaca".</summary>
    public static string ServerType(this Codebase codebase) => codebase == Codebase.GreenSwampAlpaca ? "Alpaca" : "COM";

    /// <summary>"COM driver" or "Alpaca server", for a sentence.</summary>
    public static string ServerDescription(this Codebase codebase) => codebase == Codebase.GreenSwampAlpaca ? "Alpaca server" : "COM driver";
}

/// <summary>
/// Saves a codebase as how its server is reached ("COM" or "Alpaca"), so saved reports and the server list never carry the harness's own
/// names for them. Reads those, and the names written before (GSServer, GreenSwampAlpaca), so older files still open. GS.Mounts is also
/// a COM server but a different codebase, so it is saved as "GS.Mounts": "COM" alone would read back as GSServer.
/// </summary>
public sealed class CodebaseJsonConverter : JsonConverter<Codebase>
{
    private static string Name(Codebase value) => value == Codebase.GSMounts ? "GS.Mounts" : value.ServerType();

    private static Codebase Parse(string? text)
        => text?.Trim().ToUpperInvariant() switch
        {
            "COM" or "GSSERVER" => Codebase.GSServer,
            "ALPACA" or "GREENSWAMPALPACA" => Codebase.GreenSwampAlpaca,
            "GS.MOUNTS" or "GSMOUNTS" => Codebase.GSMounts,
            var other => throw new JsonException($"Not a server type: {other}")
        };

    public override Codebase Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => Parse(reader.GetString());

    public override void Write(Utf8JsonWriter writer, Codebase value, JsonSerializerOptions options) => writer.WriteStringValue(Name(value));

    // As a dictionary key too (the saved source folders are a dictionary by codebase).
    public override Codebase ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => Parse(reader.GetString());

    public override void WriteAsPropertyName(Utf8JsonWriter writer, Codebase value, JsonSerializerOptions options) => writer.WritePropertyName(Name(value));
}

/// <summary>The mount to test: one of the servers, reached the one way that server is reached.</summary>
public sealed record TestTarget
{
    /// <summary>Which server: it decides the transport (<see cref="Kind"/>) and where findings point in the source.</summary>
    public Codebase Codebase { get; init; } = Codebase.GreenSwampAlpaca;

    /// <summary>COM for GSServer and GS.Mounts, Alpaca for GreenSwampAlpaca.</summary>
    [JsonIgnore]
    public TargetKind Kind => KindOf(Codebase);

    public static TargetKind KindOf(Codebase server) => server == Codebase.GreenSwampAlpaca ? TargetKind.Alpaca : TargetKind.Com;

    /// <summary>Whether two targets are the same device: same server, and same address and device number (or ProgID).</summary>
    public static bool SameDevice(TestTarget a, TestTarget b) => a.DeviceKey == b.DeviceKey;

    /// <summary>The same for two targets exactly when they're the same device (see <see cref="SameDevice"/>).</summary>
    [JsonIgnore]
    public string DeviceKey => Kind == TargetKind.Com
        ? $"{Codebase}|{ProgId.Trim().ToUpperInvariant()}"
        : $"{Codebase}|{Host.Trim().ToUpperInvariant()}|{Port}|{DeviceNumber}";

    /// <summary>Alpaca: the server's host name or IP address.</summary>
    public string Host { get; init; } = "localhost";

    /// <summary>Alpaca: the server's port.</summary>
    public int Port { get; init; } = 31416;

    /// <summary>Alpaca: the telescope's device number.</summary>
    public int DeviceNumber { get; init; }

    /// <summary>COM: the driver's ProgID.</summary>
    public string ProgId { get; init; } = "ASCOM.GS.Sky.Telescope";

    /// <summary>Alpaca: the user name for a server that asks for one (HTTP basic authentication). Never saved in reports.</summary>
    [JsonIgnore]
    public string? UserName { get; init; }

    /// <summary>Alpaca: the password that goes with <see cref="UserName"/>. Never saved in reports.</summary>
    [JsonIgnore]
    public string? Password { get; init; }

    /// <summary>The Alpaca server's base address (no trailing slash).</summary>
    [JsonIgnore]
    public string BaseUrl => $"http://{(Host.Contains(':') && !Host.StartsWith('[') ? $"[{Host}]" : Host)}:{Port}";

    /// <summary>How the target is shown: what kind of server and its ProgID or address (it needn't be GSServer or GreenSwampAlpaca).</summary>
    [JsonIgnore]
    public string Display => Kind == TargetKind.Com
        ? $"COM driver {ProgId}"
        : $"Alpaca server {BaseUrl} telescope {DeviceNumber}";
}

/// <summary>What a run may do to the mount, and how long it waits.</summary>
public sealed record RunOptions
{
    /// <summary>
    /// Slew, sync, move the axes, pulse guide, park, unpark and find home. Off by default: only use it with a
    /// simulator, or with a real mount that is clear to move.
    /// </summary>
    public bool AllowMotion { get; init; }

    /// <summary>
    /// Write settings back (site, guide rates, tracking rate, settle time, refraction), each with the value it
    /// already has, and try invalid values (which must be refused). Originals are put back afterwards.
    /// </summary>
    public bool AllowSettingsWrites { get; init; } = true;

    /// <summary>Call SetPark, which moves the saved park position to where the mount points now. Off by default.</summary>
    public bool AllowSetPark { get; init; }

    /// <summary>Alpaca only: check the HTTP protocol itself (management API, transaction IDs, error replies, discovery).</summary>
    public bool IncludeProtocol { get; init; } = true;

    /// <summary>Disconnect at the end and check that the mount then refuses to answer.</summary>
    public bool IncludeDisconnected { get; init; } = true;

    /// <summary>Keep one harness connection after testing and final safety operations. Off by default.</summary>
    public bool KeepConnection { get; init; }

    /// <summary>
    /// Ask (Proceed, Skip or Stop) before the mount moves when something looks unsafe (<see cref="MotionGate"/>). On by
    /// default; off, the run goes straight on to the groups that move the mount. Only matters with <see cref="AllowMotion"/>.
    /// </summary>
    public bool SafetyWarnings { get; init; } = true;

    /// <summary>
    /// The longer checks: tracking drift (tracking on, off, rate offsets), several clients at once, parallel reads
    /// and connect cycles. They take a few minutes; off by default.
    /// </summary>
    public bool Extended { get; init; }

    /// <summary>How long each tracking-drift measurement lasts, in seconds.</summary>
    public int DriftSeconds { get; init; } = 20;

    /// <summary>The longest a slew, park or find-home may take.</summary>
    public int SlewTimeoutSeconds { get; init; } = 120;

    /// <summary>The longest a single call may take.</summary>
    public int CallTimeoutSeconds { get; init; } = 15;

    /// <summary>
    /// Degrees either side of the meridian (0 to 90) where a German mount can point from either side of the pier.
    /// The flip checks flip the mount with SideOfPier inside it, and expect a goto past it to flip the mount. 0 when
    /// it isn't known: there's no zone, so the SideOfPier flip isn't checked.
    /// </summary>
    public int FlipAngle { get; init; }

    /// <summary>
    /// Only these check groups (by name); null runs them all. Set by a run started from a ConformU log, to the groups
    /// that check what the log found wrong.
    /// </summary>
    public IReadOnlyList<string>? Groups { get; init; }

    /// <summary>
    /// Only these members (ConformUMap.Protocol for the Alpaca protocol); null for all. Set by a run started from a
    /// ConformU log, to the members it found problems with: the groups skip the sections that don't touch them, and
    /// only findings about them are kept (with the ConformU verdicts, and anything that explains a skipped check).
    /// </summary>
    public IReadOnlyList<string>? Members { get; init; }

    /// <summary>
    /// What the server drives: GSServer's simulator or a real mount. GSServer takes different code paths for each
    /// (GS.Simulator or GS.SkyWatcher), so the diagnostics and their recommendations depend on it.
    /// </summary>
    public MountKind Mount { get; init; } = MountKind.Unknown;

    /// <summary>
    /// Which hemisphere the mount is in, as the user says (the Site hemisphere setting). Unknown: not checked. Otherwise
    /// the sign of SiteLatitude is checked against it, since the slews' targets (declination, azimuth) follow the latitude.
    /// </summary>
    public Hemisphere SiteHemisphere { get; init; } = Hemisphere.Unknown;

    /// <summary>
    /// How deep the run goes (<see cref="Tiers"/>): 1 finds problems (the full check, or a ConformU log's follow-up);
    /// 2 measures a problem found at tier 1 to tell its causes apart; 3 measures further to pin the cause down. A tier 2
    /// or 3 run only diagnoses <see cref="Members"/>, each one that has a diagnosis at that tier.
    /// </summary>
    public int Tier { get; init; } = 1;

    /// <summary>The report this run follows up: the tier below's run that found the problems. Null at tier 1.</summary>
    public string? FollowsUp { get; init; }

    /// <summary>
    /// The report this run re-ran (the Re-run button), so the two are one run group on the Reports tab. A re-run of tier 1 is a new tier 1
    /// run; it joins the group of the report it re-ran. Null for any other run.
    /// </summary>
    public string? RerunOf { get; init; }
}

/// <summary>What the server under test drives (the Mount option).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<MountKind>))]
public enum MountKind
{
    /// <summary>Not said: recommendations cover both code paths.</summary>
    Unknown,

    /// <summary>GSServer's built-in simulator (GS.Simulator).</summary>
    Simulator,

    /// <summary>A real mount (GSServer's SkyWatcher code, GS.SkyWatcher).</summary>
    RealMount
}

/// <summary>The hemisphere the mount is in (the Site hemisphere option).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<Hemisphere>))]
public enum Hemisphere
{
    /// <summary>Not said: SiteLatitude's sign isn't checked against anything.</summary>
    Unknown,

    /// <summary>Northern: SiteLatitude should be positive.</summary>
    North,

    /// <summary>Southern: SiteLatitude should be negative.</summary>
    South
}

/// <summary>A check's result.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<Outcome>))]
public enum Outcome
{
    /// <summary>As ASCOM requires.</summary>
    Pass,

    /// <summary>Allowed, but worth knowing (for example, an optional member that isn't implemented).</summary>
    Info,

    /// <summary>Not a breach of the standard, but likely to trouble clients, or a recommendation not followed.</summary>
    Warning,

    /// <summary>Breaks the ASCOM standard.</summary>
    Fail,

    /// <summary>The check itself couldn't finish (the mount didn't answer, or an earlier step failed).</summary>
    Error,

    /// <summary>Not run (not applicable, or not allowed by the run's options).</summary>
    Skipped
}

public static class OutcomeExtensions
{
    /// <summary>
    /// How bad an outcome is: 2 for Fail or Error, 1 for Warning, 0 for the rest. Fail and Error rank the same, so
    /// a check going from one to the other is neither fixed nor broken.
    /// </summary>
    public static int Severity(this Outcome o) => o switch
    {
        Outcome.Fail or Outcome.Error => 2,
        Outcome.Warning => 1,
        _ => 0
    };
}

/// <summary>One finding: what was checked, what happened and, for a problem, how to correct it.</summary>
public sealed record CheckResult
{
    /// <summary>Stable across versions, so runs can be compared: "Group.Member.Rule".</summary>
    public required string Id { get; init; }

    public required string Group { get; init; }

    /// <summary>The interface member, Alpaca endpoint or topic.</summary>
    public required string Member { get; init; }

    public required Outcome Outcome { get; init; }

    /// <summary>What happened, in a sentence.</summary>
    public required string Message { get; init; }

    public string? Expected { get; init; }

    public string? Actual { get; init; }

    /// <summary>For a problem: why it matters and what to change.</summary>
    public string? Fix { get; init; }

    /// <summary>For a problem: where the code to change probably is ("file:line").</summary>
    public string? Source { get; init; }

    /// <summary>The ASCOM reference for the rule.</summary>
    public string? Reference { get; init; }

    public double DurationMs { get; init; }

    /// <summary>
    /// How much it mattered that the test passed, 1 to 10, as set when the run made the finding (<see cref="TestWeights"/>): kept in
    /// the report so it shows what the run used even if the weights are changed later. 0 in a report saved before weights were recorded.
    /// </summary>
    public int Weight { get; init; }

    /// <summary>The weight the run used, or for a finding made before weights were recorded (or still arriving) the weight now.</summary>
    [JsonIgnore]
    public int WeightUsed => Weight > 0 ? Weight : TestWeights.Of(this);

    [JsonIgnore]
    public bool IsProblem => Outcome is Outcome.Fail or Outcome.Error or Outcome.Warning;

    /// <summary>The number of the test that made this finding (<see cref="TestNumbers"/>): its first digit is the tier.</summary>
    [JsonIgnore]
    public int Number => TestNumbers.Of(Id);
}

/// <summary>What the device says it is, read at the start of a run.</summary>
public sealed record DeviceIdentity
{
    public string? Name { get; init; }
    public string? Description { get; init; }
    public string? DriverInfo { get; init; }
    public string? DriverVersion { get; init; }
    public short? InterfaceVersion { get; init; }

    /// <summary>Alpaca: the server's management description (ServerName, Manufacturer, ManufacturerVersion).</summary>
    public string? ServerDescription { get; init; }

    /// <summary>Alpaca: the device's UniqueID from the management API (it must never change).</summary>
    public string? UniqueId { get; init; }
}

/// <summary>The tests the harness runs; each has its own tab, reports and reference prefix.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TestKind>))]
public enum TestKind
{
    /// <summary>The ASCOM Conformance Check (RAC).</summary>
    Conformance,

    /// <summary>The ConformU Debug Log Test (RCU).</summary>
    ConformU,

    /// <summary>The Load test (RLT).</summary>
    Load
}

/// <summary>A whole run: the target, what the device said it was, the options and every finding.</summary>
public sealed record RunReport
{
    public string Id { get; init; } = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];

    /// <summary>
    /// The report's number, given by <see cref="ReportStore"/> when it is saved: 1, 2, 3... in the order runs were saved,
    /// never reused (0 until saved). Shown as <see cref="Reference"/>.
    /// </summary>
    public int Number { get; set; }

    /// <summary>
    /// The report's reference, what to quote for it (the <see cref="Id"/> until it has a number): the tier first, then the test
    /// and the number: "1-RAC0012" for an ASCOM Conformance Check run, "1-RCU0012" for a ConformU Debug Log Test run, and
    /// "2-RAC0013" or "3-RAC0014" for a deeper tier's. The number is shared by every tier: no two reports have it.
    /// </summary>
    [JsonIgnore]
    public string Reference => Number > 0 ? ReferenceOf(Number, Kind, Options.Tier) : Id;

    /// <summary>
    /// Which test made the run. Saved only for a test that can't be told from the report's contents (a Load test); null in
    /// every other report, so the kind of a report saved before there were three tests is worked out from <see cref="ConformULog"/>.
    /// </summary>
    public TestKind? Test { get; init; }

    /// <summary>Which test made the run: the saved <see cref="Test"/>, else a ConformU run if it followed up a log, else a conformance check.</summary>
    [JsonIgnore]
    public TestKind Kind => Test ?? (ConformULog is not null ? TestKind.ConformU : TestKind.Conformance);

    /// <summary>The prefix of an ASCOM Conformance Check run's reference.</summary>
    public const string ConformancePrefix = "RAC";

    /// <summary>The prefix of a ConformU Debug Log Test run's reference (one that followed up a ConformU log).</summary>
    public const string ConformUPrefix = "RCU";

    /// <summary>The prefix of a Load test run's reference.</summary>
    public const string LoadPrefix = "RLT";

    /// <summary>The prefix of a test's references.</summary>
    public static string PrefixOf(TestKind kind) => kind switch
    {
        TestKind.ConformU => ConformUPrefix,
        TestKind.Load => LoadPrefix,
        _ => ConformancePrefix
    };

    /// <summary>A reference: <paramref name="tier"/>, a dash, the test's prefix and the number ("2-RAC0013").</summary>
    public static string ReferenceOf(int number, TestKind kind, int tier) => $"{tier}-{PrefixOf(kind)}{number:0000}";

    /// <summary>For a tier 2 or 3 run, the number of the run it follows up (<see cref="RunOptions.FollowsUp"/>), for its reference.</summary>
    public int? FollowsUpNumber { get; set; }

    /// <summary>
    /// The reference of the run this one follows up ("1-RAC0011"), or null for a tier 1 run. It is the same test's: a
    /// ConformU run's deeper tiers follow up its log too.
    /// </summary>
    [JsonIgnore]
    public string? FollowsUpReference => Options.FollowsUp is { } up ? FollowsUpNumber is > 0 and var n ? ReferenceOf(n, Kind, Options.Tier - 1) : up : null;
    public required TestTarget Target { get; init; }
    public required RunOptions Options { get; init; }
    public DeviceIdentity Identity { get; set; } = new();
    public DateTimeOffset Started { get; init; } = DateTimeOffset.Now;
    public DateTimeOffset? Finished { get; set; }
    public bool Cancelled { get; set; }

    /// <summary>The device stopped answering part way through, so the run stopped there.</summary>
    public bool CommunicationLost { get; set; }
    public string HarnessVersion { get; init; } = typeof(RunReport).Assembly.GetName().Version?.ToString(3) ?? "";

    /// <summary>The ConformU log the run followed up (its file name); null for an ordinary run.</summary>
    public string? ConformULog { get; init; }

    public List<CheckResult> Results { get; init; } = [];

    /// <summary>What a Load test run measured (percentiles per member, errors, notes); null for every other test.</summary>
    public LoadSummary? Load { get; init; }

    /// <summary>The most the failed tests' weights could add up to before a chained run stopped a tier (<see cref="TestWeights.Limit"/> at the time); null in an older report.</summary>
    public int? WeightLimit { get; init; }

    /// <summary>The weights the user had changed from the built-in ones when the run was made (by test key); null when none were.</summary>
    public Dictionary<string, int>? AdjustedWeights { get; init; }

    /// <summary>The failed tests' (Fail or Error) weights added up, as the run used them.</summary>
    [JsonIgnore]
    public int FailedWeight => Results.Where(r => r.Outcome is Outcome.Fail or Outcome.Error).Sum(r => r.WeightUsed);

    /// <summary>A short label for the run: device name and version.</summary>
    [JsonIgnore]
    public string Label => $"{Identity.Name ?? Target.Display} {Identity.DriverVersion}".Trim()
                           + (Options.Tier > 1 ? $" (tier {Options.Tier})" : "");

    public int Count(Outcome outcome) => Results.Count(r => r.Outcome == outcome);
}
