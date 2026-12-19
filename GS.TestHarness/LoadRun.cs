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

using System.Runtime.Versioning;
using GS.TestHarness.Engine;

namespace GS.TestHarness;

/// <summary>
/// <c>--run Load</c>: opens the clients, asks the pre-motion gate, runs the scenario, saves the report (with a CSV of every call
/// beside it) and says how it went. Exit code: 0 nothing wrong, 1 the harness was overloaded or calls failed or hung, 3 stopped.
/// </summary>
internal static class LoadRun
{
    public static async Task<int> RunAsync(TestTarget target, Codebase server, RunOptions options, LoadArgs args, LoadScenario scenario,
        ReportStore store, string? markdownPath, GateDecision gatePolicy)
    {
        foreach (var (name, value) in new[] { ("--compare", args.Compare), ("--limits", args.LimitsFile), ("--follow", args.Follow) })
            if (value is not null)
            {
                Console.Error.WriteLine($"--run Load: {name} isn't available yet (the Load test's limits, comparison and follow-up tiers come in later steps).");
                return 2;
            }
        if (args.CpuPercent > 0 || args.Disk || args.Emulators.Count > 0)
        {
            Console.Error.WriteLine("--run Load: --cpu, --disk and --emulator aren't available yet (the load generators and the mount emulator come in later steps).");
            return 2;
        }

        var callTimeout = TimeSpan.FromSeconds(options.CallTimeoutSeconds);
        var length = args.Minutes is { } m ? TimeSpan.FromMinutes(m) : scenario.Length;
        var slots = server == Codebase.GSMounts ? args.Slots ?? [.. scenario.Slots] : [];
        Console.WriteLine($"Load test {scenario.Id} {scenario.Name} on {target.Display}: {length.TotalMinutes:0.##} minutes, motion {(options.AllowMotion ? "on" : "off")}.");

        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            if (cts.IsCancellationRequested) return;
            e.Cancel = true;
            Console.Error.WriteLine("Stopping: aborting any slew and putting tracking back. Press Ctrl+C again to quit at once.");
            cts.Cancel();
        };
        Console.CancelKeyPress += onCancel;
        try
        {
            // One short connection first: who the device says it is, and the pre-motion gate, before any load client exists.
            DeviceIdentity identity;
            ITimedTelescopeSession? probe = null;
            try
            {
                probe = await OpenAsync(target, callTimeout);
                await probe.ConnectClientAsync(callTimeout);
                identity = await ReadIdentityAsync(probe, callTimeout);
                if (scenario.Needs.Motion && options.AllowMotion && options.SafetyWarnings)
                {
                    var ctx = new CheckContext(probe, target, options, SourceLocator.None, _ => { }, cts.Token);
                    var warnings = await MotionGate.EvaluateAsync(ctx, unattended: true, requireReads: true);
                    if (warnings.Count > 0 && Cli.GateAnswer(warnings, gatePolicy) != GateDecision.Proceed)
                    {
                        Console.Error.WriteLine("Stopped before the mount moved: nothing was run.");
                        return 3;
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.Error.WriteLine($"Couldn't connect to {target.Display}: {AscomError.Describe(ex)}");
                return 1;
            }
            finally
            {
                if (probe is not null)
                    try { await probe.ReleaseAsync(callTimeout); }
                    catch (Exception ex) { Console.Error.WriteLine($"The first connection couldn't be released: {AscomError.Describe(ex)}."); }
            }

            var id = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];
            var csvPath = Path.Combine(store.Folder, id + ".csv");
            var engine = new LoadEngine(scenario,
                new LoadRunOptions
                {
                    Length = length, ClientScale = args.Clients ?? 1, AllowMotion = options.AllowMotion, CallTimeout = callTimeout, CsvPath = csvPath
                },
                (_, number) => OpenAsync(slots.Count > 1 ? target with { ProgId = $"ASCOM.GS.Mounts.Telescope{slots[(number - 1) % slots.Count]}" } : target, callTimeout));
            if (engine.Problem() is { } problem)
            {
                Console.Error.WriteLine($"--run Load: {problem}");
                return 2;
            }

            var started = DateTimeOffset.Now;
            using var heartbeat = new CancellationTokenSource();
            _ = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        await Task.Delay(TimeSpan.FromMinutes(1), heartbeat.Token);
                        Console.WriteLine($"  {(DateTimeOffset.Now - started).TotalMinutes:0} of {length.TotalMinutes:0.##} minutes…");
                    }
                }
                catch (OperationCanceledException) { }
            });
            LoadRunResult result;
            try
            {
                result = await engine.RunAsync(cts.Token);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"The Load test couldn't run: {AscomError.Describe(ex)}");
                return 1;
            }
            finally
            {
                heartbeat.Cancel();
            }

            var report = LoadReportBuilder.Build(id, target, options, identity, started, scenario, result);
            var saved = true;
            try { await store.SaveAsync(report); }
            catch (Exception ex)
            {
                saved = false;
                Console.Error.WriteLine($"The report couldn't be saved to {store.Folder}: {ex.Message}");
            }
            if (markdownPath is { } md) await File.WriteAllTextAsync(md, ReportStore.ToMarkdown(report));

            Console.WriteLine();
            foreach (var m2 in result.Members.Values.OrderBy(x => x.Member, StringComparer.Ordinal))
                Console.WriteLine($"  {m2.Member,-26} {m2.Calls,8:N0} calls, service p99 {m2.Service.Percentile(99):0.0#} ms (max {m2.Service.MaxMs:0.0#}), errors {m2.Errors:N0}");
            foreach (var n in result.Notes) Console.WriteLine($"  note: {n}");
            if (result.HarnessOverloaded) Console.Error.WriteLine($"Harness overloaded: {result.OverloadReason}");
            Console.WriteLine($"{report.Label}: {report.Count(Outcome.Fail)} failed, {report.Count(Outcome.Error)} errors, {report.Count(Outcome.Pass)} passed.");
            if (!saved) return 1;
            Console.WriteLine($"Report {report.Reference}: {Path.Combine(store.Folder, report.Id + ".json")}");
            if (result.CsvRows > 0) Console.WriteLine($"Every call: {csvPath}");
            if (result.Cancelled)
            {
                Console.Error.WriteLine("The run was stopped before it finished.");
                return 3;
            }
            return report.Count(Outcome.Fail) + report.Count(Outcome.Error) > 0 ? 1 : 0;
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }

    /// <summary>For the harness's own tests: where clients come from instead of a COM driver or an Alpaca server.</summary>
    internal static Func<TestTarget, TimeSpan, Task<ITimedTelescopeSession>>? OpenOverride { get; set; }

    private static async Task<DeviceIdentity> ReadIdentityAsync(ITimedTelescopeSession session, TimeSpan timeout)
    {
        async Task<T?> Try<T>(Func<ASCOM.Common.DeviceInterfaces.ITelescopeV4, T> read)
        {
            try { return await session.RunAsync(read, timeout); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return default; }
        }
        return new DeviceIdentity
        {
            Name = await Try(t => t.Name),
            Description = await Try(t => t.Description),
            DriverInfo = await Try(t => t.DriverInfo),
            DriverVersion = await Try(t => t.DriverVersion),
            InterfaceVersion = await Try(t => t.InterfaceVersion)
        };
    }

    /// <summary>A new client of the target: a COM driver object of its own, or an Alpaca client with its own connection and ClientID.</summary>
    private static async Task<ITimedTelescopeSession> OpenAsync(TestTarget target, TimeSpan timeout)
    {
        if (OpenOverride is { } open) return await open(target, timeout);
        if (target.Kind == TargetKind.Alpaca) return new AlpacaSession(target, timeout);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("COM drivers need Windows.");
        return await OpenComAsync(target, timeout);
    }

    [SupportedOSPlatform("windows")]
    private static async Task<ITimedTelescopeSession> OpenComAsync(TestTarget target, TimeSpan timeout)
        => await ComSession.CreateAsync(target.ProgId, timeout);
}
