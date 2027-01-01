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
using GS.TestHarness.Services;

namespace GS.TestHarness;

/// <summary>
/// Runs the checks from the command line instead of starting the web app, for scripts and build pipelines:
/// <code>
/// GS.TestHarness --run Alpaca --host localhost --port 31416 --device 0 [--motion] [--setpark]
///                [--no-writes] [--no-protocol] [--no-disconnect] [--extended] [--groups Connection,Clients] [--drift-seconds 20]
///                [--mount simulator|real]
///                [--source C:\src\GSServer | https://github.com/owner/repo] [--conformu ConformU-debug-log.txt] [--follow 1-RAC0012 | 1-RCU0012] [--md report.md]
/// GS.TestHarness --run COM [--progid ASCOM.GS.Sky.Telescope] [--motion] ...
/// GS.TestHarness --run Load (--progid ASCOM.GS.Mount1.Telescope | --host localhost --port 31416 --device 0) --scenario S5 [--minutes n] [--slots 1,2] [--baseline 1-RLT0200 ...] [--dry-run] ...
/// </code>
/// The report is saved like a run from the web page. Exit code: 0 no failures, 1 failures or errors (or the run couldn't be
/// made, or the report or --md file couldn't be written), 2 bad arguments, 3 the run was stopped before it finished.
/// </summary>
public static class Cli
{
    public static bool IsCli(string[] args) => args.Contains("--run", StringComparer.OrdinalIgnoreCase);

    public static async Task<int> RunAsync(string[] args, SourceLocator locator, ReportStore store)
    {
        string? Value(string name)
        {
            var i = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
        bool Flag(string name) => args.Contains(name, StringComparer.OrdinalIgnoreCase);

        // The kind of server decides the transport: COM (also GSServer) or Alpaca (also GreenSwampAlpaca).
        // --run Load is not a transport: the server is the --progid (a COM driver) or the --host (an Alpaca server).
        var isLoad = string.Equals(Value("--run"), "load", StringComparison.OrdinalIgnoreCase);
        Codebase? kind;
        if (isLoad)
        {
            var (loadServer, serverProblem) = LoadCli.ServerOf(Value);
            if (serverProblem is not null)
            {
                Console.Error.WriteLine($"--run Load: {serverProblem}");
                return 2;
            }
            kind = loadServer;
        }
        else
            kind = Value("--run")?.ToLowerInvariant() switch
            {
                "com" => Codebase.GSServer,
                "alpaca" => Codebase.GreenSwampAlpaca,
                var v when Enum.TryParse<Codebase>(v, true, out var named) => named,
                _ => null
            };
        if (kind is not { } server)
        {
            Console.Error.WriteLine("--run must be followed by COM (a COM driver), Alpaca (an Alpaca Server) or Load (the Load test).");
            return 2;
        }

        // --source <folder or GitHub URL>: the server's source for this run only (else the one set in the app; none, no code
        // review). A GitHub repository is downloaded first.
        if (Value("--source") is { Length: > 0 } source)
        {
            var problem = GitHubSource.Parse(source) is { } repo
                ? await repo.DownloadAsync(reportAccess: access => Console.WriteLine($"--source {source}: {GitHubSource.AccessDescription(access)}"))
                : null;
            problem ??= locator.SetFolder(server, source);
            if (problem is not null) Console.Error.WriteLine($"--source {source}: {problem} Findings won't name a file.");
        }
        else if (GitHubSource.Parse(locator.FolderSetFor(server)) is { } savedRepo)
        {
            var access = savedRepo.DownloadAccess is { } mode ? GitHubSource.AccessDescription(mode)
                : savedRepo.Downloaded is not null ? "Cached copy: access mode was not recorded."
                : $"Next download: {GitHubSource.AccessDescription(GitHubSource.InitialAccess)}";
            Console.WriteLine($"Source {savedRepo.Display}: {access}");
        }

        // A number that can't be read is a mistake, not a reason to test the default port or device instead.
        foreach (var numeric in new[] { "--port", "--device", "--drift-seconds", "--slew-timeout", "--call-timeout", "--flip-angle" })
            if (Flag(numeric) && !int.TryParse(Value(numeric), out _))
            {
                Console.Error.WriteLine($"{numeric} must be followed by a whole number{(Value(numeric) is { } given ? $", not \"{given}\"" : "")}.");
                return 2;
            }

        var target = new TestTarget
        {
            Host = Value("--host") ?? "localhost",
            Port = int.TryParse(Value("--port"), out var port) ? port : 31416,
            DeviceNumber = int.TryParse(Value("--device"), out var device) ? device : 0,
            ProgId = Value("--progid") ?? "ASCOM.GS.Sky.Telescope",
            Codebase = server
        };
        var options = new RunOptions
        {
            AllowMotion = Flag("--motion"),
            AllowSetPark = Flag("--motion") && Flag("--setpark"),
            AllowSettingsWrites = !Flag("--no-writes"),
            IncludeProtocol = !Flag("--no-protocol"),
            IncludeDisconnected = !Flag("--no-disconnect"),
            SafetyWarnings = !Flag("--no-safety-gate"), // --no-safety-gate: don't ask before the mount moves when something looks unsafe
            Extended = Flag("--extended"),
            // --groups Connection,Clients: only these check groups (default: all).
            Groups = Value("--groups") is { Length: > 0 } groups
                ? [.. groups.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)] : null,
            DriftSeconds = int.TryParse(Value("--drift-seconds"), out var ds) ? Math.Max(5, ds) : 20,
            SlewTimeoutSeconds = int.TryParse(Value("--slew-timeout"), out var st) ? st : 120,
            CallTimeoutSeconds = int.TryParse(Value("--call-timeout"), out var ct) ? ct : 15,
            FlipAngle = int.TryParse(Value("--flip-angle"), out var fa) ? Math.Clamp(fa, 0, 90) : 0,
            // --mount simulator|real: which GSServer code path the mount uses (for the diagnostics' recommendations).
            Mount = Value("--mount")?.ToLowerInvariant() switch
            {
                "simulator" or "sim" => MountKind.Simulator,
                "real" or "mount" => MountKind.RealMount,
                _ => MountKind.Unknown
            },
            // --hemisphere north|south: the hemisphere the mount is in; SiteLatitude's sign is checked against it.
            SiteHemisphere = Value("--hemisphere")?.ToLowerInvariant() switch
            {
                "north" or "northern" or "n" => Hemisphere.North,
                "south" or "southern" or "s" => Hemisphere.South,
                _ => Hemisphere.Unknown
            }
        };

        // --gate stop|skip|proceed: what to do when something looks unsafe before the mount moves (nobody can be asked here).
        // Stop is the default.
        var gatePolicy = Value("--gate")?.ToLowerInvariant() switch
        {
            "proceed" => GateDecision.Proceed,
            "skip" => GateDecision.Skip,
            _ => GateDecision.Stop
        };

        // --run Load: the Load test's own options, checked against the server and the mount.
        if (isLoad)
        {
            var (loadArgs, loadProblem) = LoadCli.Parse(Value, Flag, args);
            loadProblem ??= loadArgs is null ? null : LoadCli.Check(loadArgs, server, options.Mount);
            if (loadArgs is null || loadProblem is not null)
            {
                Console.Error.WriteLine($"--run Load: {loadProblem}");
                return 2;
            }
            // A follow-up chooses its own scenarios from the run it follows up.
            var (scenario, scenarioProblems) = loadArgs.Follow is not null
                ? (new LoadScenario { Id = "follow-up", Name = "Follow-up" }, (IReadOnlyList<string>)[])
                : await ResolveScenarioAsync(loadArgs, LoadFiles.For(store));
            if (scenario is null)
            {
                foreach (var p in scenarioProblems) Console.Error.WriteLine($"--run Load: {p}");
                return 2;
            }
            if (loadArgs.Follow is null && LoadCli.CheckScenario(scenario, options.AllowMotion, options.Mount) is { } mismatch)
            {
                Console.Error.WriteLine($"--run Load: {mismatch}");
                return 2;
            }
            if (Flag("--dry-run") && loadArgs.Follow is not null)
            {
                // A follow-up picks its scenarios from the saved run: there is no plan to print, and it must not run for real.
                Console.Error.WriteLine("--run Load: --dry-run can't be used with --follow. Nothing was connected or moved.");
                return 2;
            }
            if (Flag("--dry-run")) return LoadDryRun(target, server, options, loadArgs, scenario);
            return await LoadRun.RunAsync(target, server, options, loadArgs, scenario, store, Value("--md"), gatePolicy, locator);
        }

        // --conformu <log>: follow up a ConformU debug log (as the ConformU Debug Log Test): only its problem members,
        // with the ConformU verdicts and diagnoses.
        ConformULog? conformU = null;
        if (Value("--conformu") is { Length: > 0 } logFile)
        {
            try
            {
                using var reader = File.OpenText(logFile);
                conformU = await ConformULog.ParseAsync(Path.GetFileName(logFile), reader);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"--conformu {logFile}: {ex.Message}");
                return 2;
            }
            if (!conformU.Recognised || !conformU.IsDebug)
            {
                Console.Error.WriteLine($"--conformu {logFile}: " + (!conformU.Recognised ? "this doesn't look like a ConformU log."
                    : "a normal ConformU log, not a debug log. Turn on debug logging in ConformU's settings and run it again."));
                return 2;
            }
            var plan = conformU.Plan();
            options = options with { Groups = plan.Groups, Members = plan.Members, Extended = options.Extended || plan.NeedsExtended };
            Console.WriteLine($"ConformU log {conformU.FileName}: {conformU.Problems.Count} problems in {conformU.Areas.Count} areas " +
                              $"(checking {string.Join(", ", plan.Members)}).");
        }

        // --follow <report id>: the next tier for what that saved run found (tier 1 always first: there is no other way
        // to start tier 2 or 3). Same device; a ConformU run's needs the same --conformu log.
        RunReport? followsUp = null;
        if (Value("--follow") is { Length: > 0 } followId)
        {
            try { followsUp = await store.LoadAsync(followId); }
            // Not a report reference or id, or a report file that can't be read (cut short, not JSON).
            catch (Exception ex) when (ex is ArgumentException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
            {
                followsUp = null;
            }
            if (followsUp is null)
            {
                Console.Error.WriteLine($"--follow {followId}: no saved report with that reference or id in {store.Folder}.");
                return 2;
            }
            if (Tiers.Next(followsUp) is not { } next)
            {
                Console.Error.WriteLine($"--follow {followId}: " + (followsUp.Options.Tier >= Tiers.Max
                    ? $"it's a tier {followsUp.Options.Tier} run, the deepest there is."
                    : $"it found nothing tier {followsUp.Options.Tier + 1} can diagnose."));
                return 2;
            }
            options = Tiers.Options(options, next);
            if (Tiers.Problem(options, followsUp, conformU is not null) is { } tierProblem)
            {
                Console.Error.WriteLine($"--follow {followId}: {tierProblem}");
                return 2;
            }
            Console.WriteLine($"{Tiers.Name(next.Tier)}, following up {followsUp.Reference}: {string.Join(", ", next.Members)}.");
        }

        // --gate stop|skip|proceed: what to do when something looks unsafe before the mount moves (nobody can be asked here).
        // Stop is the default.

        // --dry-run: say what the run would do and stop, without connecting to the mount or moving anything.
        if (Flag("--dry-run")) return DryRun(target, options, conformU is not null, gatePolicy);

        return await RunOneAsync(target, options, locator, store, Value("--md"), gatePolicy, conformU, followsUp);
    }

    /// <summary>--run Load --dry-run: what was understood from the command line. Nothing is connected or moved.</summary>
    private static int LoadDryRun(TestTarget target, Codebase server, RunOptions options, LoadArgs load, LoadScenario scenario)
    {
        Console.WriteLine($"Dry run of the Load test for {target.Display}: nothing is connected and the mount is not moved.");
        Console.WriteLine($"Server: {server.ServerDescription()}{(server == Codebase.GSMounts ? " (GS.Mounts)" : "")}.");
        Console.WriteLine($"Scenario: {scenario.Id}, {scenario.Name}{(load.IsBuiltIn ? "" : " (file)")}" +
                          $"{(load.Minutes is { } m ? $", {m} minutes" : $", {scenario.Minutes:0.##} minutes")}" +
                          $"{(load.Clients is { } c ? $", client counts x{c}" : "")}.");
        foreach (var client in scenario.Clients)
        {
            var count = Math.Max(1, client.Count * (load.Clients ?? 1));
            var does = new List<string>();
            if (client.Read.Length > 0) does.Add($"reads {string.Join(", ", client.Read)} at {client.Hz:0.##} Hz");
            if (client.Pulse is { } pulse) does.Add($"pulses {pulse.Axes} every {pulse.Every}, {pulse.Ms[0]}-{pulse.Ms[1]} ms");
            if (client.Slew is { } slew) does.Add($"slews every {slew.Every}");
            Console.WriteLine($"  {count} x {client.Name}: {string.Join("; ", does)}.");
        }
        foreach (var e in scenario.Events)
            Console.WriteLine($"  at {e.At}: {e.Do}{(e.Do == "prompt" ? $" \"{e.Text}\"" : $" {e.Client}")}.");
        if (load.Slots is { } slots)
            Console.WriteLine("Slots: " + string.Join(", ", slots.Select(n => $"ASCOM.GS.Mount{n}.Telescope")) + ".");
        Console.WriteLine($"Load generators: CPU {Math.Max(load.CpuPercent, scenario.Load.Cpu)}%, disk {(load.Disk || scenario.Load.Disk ? "on" : "off")}, Defender scan {(load.Defender || scenario.Load.Defender ? "on" : "off")}; " +
                          (load.Emulators.Count > 0 ? $"mount emulator on {string.Join(", ", load.Emulators)}." : "no mount emulator."));
        Console.WriteLine($"Motion {(options.AllowMotion ? "on" : "off")}, mount {options.Mount.ToString().ToLowerInvariant()}.");
        return 0;
    }

    /// <summary>The scenario the command line names: a built-in one (the file shipped, or the user's own copy of it) or a file path.</summary>
    private static async Task<(LoadScenario? Scenario, IReadOnlyList<string> Problems)> ResolveScenarioAsync(LoadArgs load, LoadFiles files)
    {
        if (!load.IsBuiltIn) return await LoadScenarios.LoadAsync(load.Scenario);
        if (files.Find(load.ScenarioId + ".json") is not { } file)
            return (null, [$"the built-in scenario file {load.ScenarioId}.json isn't available (looked in {files.BuiltInFolder} and {files.UserFolder})."]);
        return await LoadScenarios.LoadAsync(file.Path);
    }

    private static async Task<int> RunOneAsync(TestTarget target, RunOptions options, SourceLocator locator,
        ReportStore store, string? markdownPath, GateDecision gatePolicy, ConformULog? conformU = null, RunReport? followsUp = null)
    {
        Console.WriteLine($"Checking {target.Display}, tier {options.Tier} (motion {(options.AllowMotion ? "on" : "off")})…");
        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            // A second Ctrl+C quits at once: putting the mount back after Stop ignores the stop, and may take a while.
            if (cts.IsCancellationRequested) return;
            e.Cancel = true;
            Console.Error.WriteLine("Stopping: putting the mount back as it was found. Press Ctrl+C again to quit at once.");
            cts.Cancel();
        };
        // Taken off when the run ends: a handler left behind would cancel a disposed source.
        Console.CancelKeyPress += onCancel;

        RunReport? report = null;
        ITelescopeSession? session = null;
        try
        {
            var previous = await store.LatestForAsync(target);
            session = await TestRunner.OpenAsync(target, options);
            report = await new TestRunner(locator).RunAsync(session, target, options,
                r =>
                {
                    // Problems, and every ConformU verdict and diagnosis.
                    if (r.IsProblem || r.Group is "ConformU" or "Diagnose") Console.WriteLine($"  {r.Outcome,-7} {TestNumbers.Label(r.Id)}: {r.Message}");
                },
                p =>
                {
                    if (p.Group != "Done") Console.WriteLine($"[{p.GroupIndex + 1}/{p.GroupCount}] {p.Group}");
                },
                cts.Token, previous: previous, conformU: conformU, followsUp: followsUp, onGate: warnings => Task.FromResult(GateAnswer(warnings, gatePolicy)), unattended: true);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Couldn't run {target.Display}: {AscomError.Describe(ex)}");
            return 1;
        }
        finally
        {
            try
            {
                if (session is not null)
                {
                    try
                    {
                        var hardwareConnected = await session.ReleaseAsync(TimeSpan.FromSeconds(30));
                        var message = hardwareConnected ? "Harness connection released; the driver still reports the hardware connected."
                            : "Harness connection released.";
                        Console.WriteLine(message);
                        report?.Results.Add(new CheckResult { Id = "Run.Connections", Group = "Run", Member = "Disconnect", Outcome = Outcome.Info, Message = message });
                    }
                    catch (Exception ex)
                    {
                        var message = $"Connection cleanup failed: {AscomError.Describe(ex)}. Check the driver for active connections.";
                        Console.Error.WriteLine(message);
                        report?.Results.Add(new CheckResult { Id = "Run.Connections", Group = "Run", Member = "Disconnect", Outcome = Outcome.Error, Message = message, Actual = ex.ToString() });
                    }
                }
            }
            finally
            {
                Console.CancelKeyPress -= onCancel;
            }
        }

        if (report is null) return 1; // not reached: the run either returned a report or the catch above returned
        var saved = true;
        try
        {
            await store.SaveAsync(report);
        }
        catch (Exception ex)
        {
            saved = false;
            Console.Error.WriteLine($"The report couldn't be saved to {store.Folder}: {ex.Message}");
        }
        var markdown = ReportStore.ToMarkdown(report);
        var markdownWritten = true;
        if (markdownPath is { } md)
        {
            try
            {
                await File.WriteAllTextAsync(md, markdown);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                markdownWritten = false;
                Console.Error.WriteLine($"--md {md}: the report couldn't be written there: {ex.Message}");
            }
        }

        Console.WriteLine();
        Console.WriteLine($"{report.Label}: {report.Count(Outcome.Fail)} failed, {report.Count(Outcome.Error)} errors, " +
                          $"{report.Count(Outcome.Warning)} warnings, {report.Count(Outcome.Pass)} passed.");
        if (!saved) return 1;
        Console.WriteLine($"Report {report.Reference}: {Path.Combine(store.Folder, report.Id + ".json")}");
        if (Tiers.Next(report) is { } next)
            Console.WriteLine($"{Tiers.Name(next.Tier)} can diagnose {string.Join(", ", next.Members)}: run again with --follow {report.Reference}" +
                              (report.ConformULog is null ? "." : " and the same --conformu log."));
        // A run that was stopped (Ctrl+C, or Stop at the warnings before the mount moves) didn't finish: not a pass.
        if (report.Cancelled)
        {
            Console.Error.WriteLine("The run was stopped before it finished.");
            return 3;
        }
        return report.Count(Outcome.Fail) + report.Count(Outcome.Error) > 0 || !markdownWritten ? 1 : 0;
    }

    /// <summary>
    /// The answer to the warnings before the mount moves, with no one to ask: the --gate policy (Stop by default). They are
    /// printed first so the log says why.
    /// </summary>
    internal static GateDecision GateAnswer(IReadOnlyList<string> warnings, GateDecision policy)
    {
        Console.WriteLine("Warnings before the mount moves:");
        foreach (var w in warnings) Console.WriteLine($"  • {w}");
        Console.WriteLine(policy switch
        {
            GateDecision.Proceed => "Proceeding (--gate proceed).",
            GateDecision.Skip => "Skipping the tests that move the mount (--gate skip).",
            _ => "Stopping (use --gate skip or --gate proceed to go on)."
        });
        return policy;
    }

    /// <summary>
    /// --dry-run: the groups the run would go through, which would be skipped and why, and what the pre-motion warnings
    /// would do. Nothing is connected or moved.
    /// </summary>
    private static int DryRun(TestTarget target, RunOptions options, bool hasConformULog, GateDecision gatePolicy)
    {
        Console.WriteLine($"Dry run for {target.Display}, tier {options.Tier}: nothing is connected and the mount is not moved.");
        Console.WriteLine($"Options: motion {(options.AllowMotion ? "on" : "off")}, settings writes {(options.AllowSettingsWrites ? "on" : "off")}, " +
                          $"extended {(options.Extended ? "on" : "off")}, protocol {(options.IncludeProtocol ? "on" : "off")}, " +
                          $"disconnect at the end {(options.IncludeDisconnected ? "on" : "off")}, safety warnings {(options.SafetyWarnings ? "on" : "off")}.");
        Console.WriteLine();
        var plan = RunPlan.For(target, options, hasConformULog);
        foreach (var (group, reason) in plan)
        {
            var moves = MotionGate.MovingGroups.Contains(group) ? "  (moves the mount)" : "";
            Console.WriteLine(reason is null ? $"  run      {group}{moves}" : $"  skipped  {group}: {reason}");
        }
        Console.WriteLine();
        var moving = plan.Any(p => p.SkipReason is null && MotionGate.MovingGroups.Contains(p.Group));
        if (moving && options.AllowMotion && options.SafetyWarnings)
            Console.WriteLine("Before the first of the groups that move the mount, the run checks the position, time and site findings made so far " +
                              $"and whether the mount is slewing; if anything looks wrong it would {gatePolicy.ToString().ToLowerInvariant()} (--gate).");
        else if (moving && options.AllowMotion)
            Console.WriteLine("The safety warnings are off (--no-safety-gate): the run goes straight on to the groups that move the mount.");
        else
            Console.WriteLine("No group that moves the mount would run.");
        return 0;
    }
}
