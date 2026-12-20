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
using GS.TestHarness.Engine;

namespace GS.TestHarness;

/// <summary>The options of <c>--run Load</c>, read from the command line (see <see cref="LoadCli"/>).</summary>
public sealed record LoadArgs
{
    /// <summary>A built-in scenario id (S1-S15, P1-P5) or the path of a scenario file.</summary>
    public required string Scenario { get; init; }

    public int? Minutes { get; init; }
    public IReadOnlyList<int>? Slots { get; init; }
    public int? Clients { get; init; }
    public int CpuPercent { get; init; }
    public bool Disk { get; init; }
    public bool Defender { get; init; }

    /// <summary>The USB topology, written by hand, for the PC information (the real-mount scenarios).</summary>
    public string? UsbTopology { get; init; }

    /// <summary>The mount emulator's port pairs, one per slot.</summary>
    public IReadOnlyList<string> Emulators { get; init; } = [];

    public string? Compare { get; init; }

    /// <summary>Saved Load reports of clean runs on this same server (--baseline, once per report): their pulse dispatch figures set this run's dispatch limits. With several slots, each report sets the slot it was made on (or every slot a multi-slot report holds).</summary>
    public IReadOnlyList<string> BaselineReports { get; init; } = [];

    public string? LimitsFile { get; init; }
    public string? Follow { get; init; }

    /// <summary>The cameras' roles and names for a real-mount scenario, such as imaging1 = ZWO ASI2600.</summary>
    public IReadOnlyDictionary<string, string> Cameras { get; init; } = new Dictionary<string, string>();

    /// <summary>Whether <see cref="Scenario"/> names a built-in scenario (S1-S15 or P1-P5) rather than a file.</summary>
    public bool IsBuiltIn => LoadCli.BuiltIn.IsMatch(Scenario);

    /// <summary>The built-in scenario's id in capitals ("S5"), or the text given for a file.</summary>
    public string ScenarioId => IsBuiltIn ? Scenario.ToUpperInvariant() : Scenario;

    /// <summary>The built-in S scenario's number, such as 10 for S10; 0 for a file or a P scenario.</summary>
    public int SNumber => ScenarioId is ['S', ..] && IsBuiltIn ? int.Parse(ScenarioId[1..]) : 0;
}

/// <summary>
/// The command line of the Load test: which server it is for (taken from <c>--progid</c> or <c>--host</c>, not from a name after
/// <c>--run</c>) and its options, checked against each other. Pure, so it is tested without a mount.
/// </summary>
public static class LoadCli
{
    internal static readonly Regex BuiltIn = new(@"^(S([1-9]|1[0-5])|P[1-5])$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>The GS.Mounts slots, each its own driver (<c>ASCOM.GS.MountN.Telescope</c>).</summary>
    public const int MaxSlot = 6;

    /// <summary>The server the command line names: a --progid is a COM driver, a --host an Alpaca server; giving both or neither is a mistake.</summary>
    public static (Codebase? Server, string? Problem) ServerOf(Func<string, string?> value)
    {
        var progId = value("--progid");
        var host = value("--host");
        if (progId is not null && host is not null)
            return (null, "give --progid (a COM driver) or --host (an Alpaca server), not both.");
        if (progId is not null)
            return (GsMountsNames.IsDriver(progId) ? Codebase.GSMounts : Codebase.GSServer, null);
        if (host is not null) return (Codebase.GreenSwampAlpaca, null);
        return (null, "say which server: --progid <COM driver> or --host <Alpaca host>.");
    }

    /// <summary>The Load options of a command line, or why they can't be used.</summary>
    public static (LoadArgs? Args, string? Problem) Parse(Func<string, string?> value, Func<string, bool> flag, IReadOnlyList<string> allArgs)
    {
        // A follow-up takes its scenarios from the run it follows up.
        var following = value("--follow") is { Length: > 0 };
        var scenario = value("--scenario") ?? "";
        if (scenario.Length == 0 && !following)
            return (null, "--scenario is needed: a built-in scenario (S1-S15, P1-P5) or the path of a scenario file.");
        if (!following && !BuiltIn.IsMatch(scenario) && !File.Exists(scenario))
            return (null, $"--scenario {scenario}: not a built-in scenario (S1-S15, P1-P5) and no such file.");

        int? Positive(string name, out string? problem)
        {
            problem = null;
            if (value(name) is not { } text) return null;
            if (int.TryParse(text, out var n) && n > 0) return n;
            problem = $"{name} {text}: needs a whole number above 0.";
            return null;
        }
        var minutes = Positive("--minutes", out var problem);
        if (problem is not null) return (null, problem);
        var clients = Positive("--clients", out problem);
        if (problem is not null) return (null, problem);

        var cpu = 0;
        if (value("--cpu") is { } cpuText && !(int.TryParse(cpuText, out cpu) && cpu is >= 0 and <= 100))
            return (null, $"--cpu {cpuText}: needs a percentage from 0 to 100.");

        List<int>? slots = null;
        if (value("--slots") is { } slotText)
        {
            slots = [];
            foreach (var part in slotText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!int.TryParse(part, out var slot) || slot is < 1 or > MaxSlot)
                    return (null, $"--slots {slotText}: slots are numbers from 1 to {MaxSlot}, such as 1,2,3.");
                if (!slots.Contains(slot)) slots.Add(slot);
            }
            if (slots.Count == 0) return (null, $"--slots {slotText}: name at least one slot, such as 1,2,3.");
        }

        // --emulator <port pair> may be repeated, one per slot.
        var emulators = new List<string>();
        for (var i = 0; i < allArgs.Count - 1; i++)
            if (string.Equals(allArgs[i], "--emulator", StringComparison.OrdinalIgnoreCase)) emulators.Add(allArgs[i + 1]);

        // --baseline <report> may be repeated: one per slot of a multi-slot run.
        var baselines = new List<string>();
        for (var i = 0; i < allArgs.Count - 1; i++)
            if (string.Equals(allArgs[i], "--baseline", StringComparison.OrdinalIgnoreCase)) baselines.Add(allArgs[i + 1]);

        // --camera role=name may be repeated: the cameras of a real-mount scenario (imaging1, imaging2, guide).
        var cameraText = new List<string>();
        for (var i = 0; i < allArgs.Count - 1; i++)
            if (string.Equals(allArgs[i], "--camera", StringComparison.OrdinalIgnoreCase)) cameraText.Add(allArgs[i + 1]);
        var (cameras, cameraProblem) = LoadGuided.ParseCameras(string.Join(';', cameraText));
        if (cameraProblem is not null) return (null, "--camera " + cameraProblem);

        return (new LoadArgs
        {
            Cameras = cameras,
            Scenario = scenario, Minutes = minutes, Clients = clients, Slots = slots, CpuPercent = cpu, Disk = flag("--disk"), Defender = flag("--defender"), UsbTopology = value("--usb-topology"),
            Emulators = emulators, Compare = value("--compare"), BaselineReports = baselines, LimitsFile = value("--limits"), Follow = value("--follow")
        }, null);
    }

    /// <summary>Whether a scenario's needs are met: it moves the mount only with Motion on, and runs against the mount it was written for.</summary>
    public static string? CheckScenario(LoadScenario scenario, bool motion, MountKind mount)
    {
        if (scenario.Needs.Motion && !motion) return $"{scenario.Id} slews or pulses the mount: add --motion.";
        var wantsReal = scenario.Needs.Mount == "real";
        if (wantsReal && mount != MountKind.RealMount) return $"{scenario.Id} runs against a real mount: add --mount real.";
        if (!wantsReal && mount == MountKind.RealMount) return $"{scenario.Id} runs against a simulator, not a real mount.";
        return null;
    }

    /// <summary>Whether the options fit the server and the mount: a scenario that can't run here is refused, not run with less.</summary>
    public static string? Check(LoadArgs args, Codebase server, MountKind mount)
    {
        if (args.Slots is not null && server != Codebase.GSMounts)
            return "--slots is for GS.Mounts only (its slots are the ASCOM.GS.MountN.Telescope drivers).";
        if (args.ScenarioId == "S3" && server != Codebase.GSMounts)
            return "S3 loads six GS.Mounts slots at once, so it only runs against a GS.Mounts driver (ASCOM.GS.MountN.Telescope).";
        var realOnly = args.SNumber is >= 10 and <= 15;
        if (realOnly && mount != MountKind.RealMount)
            return $"{args.ScenarioId} runs against a real mount: add --mount real.";
        if (args.IsBuiltIn && !realOnly && mount == MountKind.RealMount)
            return $"{args.ScenarioId} runs against a simulator, not a real mount: only S10-S15 run against one.";
        return null;
    }
}
