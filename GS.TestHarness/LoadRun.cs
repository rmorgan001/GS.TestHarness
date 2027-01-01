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

/// <summary>What a Load run is to do: the server, the options, the scenario and where the report goes.</summary>
internal sealed record LoadRunPlan(TestTarget Target, Codebase Server, RunOptions Options, LoadArgs Args, LoadScenario Scenario, ReportStore Store)
{
    /// <summary>For a tier 2 or 3 run, the report it follows up (its tiers run focused or repeated runs: see <see cref="LoadFollowUp"/>).</summary>
    public RunReport? FollowsUp { get; init; }

    /// <summary>Whether the run's report is saved; a tier's own runs are not, only the report the tier makes of them.</summary>
    public bool Save { get; init; } = true;

    /// <summary>Asks the user for a guided scenario's steps (the console at the command line, a banner on the web); null for none.</summary>
    public ILoadPrompter? Prompter { get; init; }

    /// <summary>The server's source, for a tier 2 code review.</summary>
    public SourceLocator? Source { get; init; }
}

/// <summary>How a Load run ended: its report (saved unless <see cref="SaveError"/>), or why it never began.</summary>
internal sealed record LoadOutcome
{
    public RunReport? Report { get; init; }
    public LoadRunResult? Result { get; init; }

    /// <summary>Why the run couldn't be made (the connection, the engine); null when it ran.</summary>
    public string? Failure { get; init; }

    /// <summary><see cref="Failure"/> is the options' fault, not the server's.</summary>
    public bool BadOptions { get; init; }

    /// <summary>The pre-motion gate was answered Stop or Skip: nothing was run.</summary>
    public bool StoppedAtGate { get; init; }

    public string? SaveError { get; init; }
}

/// <summary>
/// A Load run, from the first connection to the saved report. The command line (<see cref="RunAsync"/>) and the web page
/// (through <c>RunService</c>) both make it, each asking the pre-motion gate its own way.
/// </summary>
internal static class LoadRun
{
    /// <summary>
    /// Connects one client (who the device is, and the pre-motion gate), runs the scenario, builds the report and saves it
    /// with a CSV of every call beside it.
    /// </summary>
    public static async Task<LoadOutcome> ExecuteAsync(LoadRunPlan plan, Func<IReadOnlyList<string>, Task<GateDecision>> askGate,
        Action<string>? status, Action<LoadProgress>? progress, CancellationToken token)
    {
        if (plan.FollowsUp is not null) return await LoadFollowUp.ExecuteAsync(plan, askGate, status, progress, token);
        var (target, server, options, args, scenario, store) = plan;
        var callTimeout = TimeSpan.FromSeconds(options.CallTimeoutSeconds);
        var length = LengthOverride ?? (args.Minutes is { } m ? TimeSpan.FromMinutes(m) : scenario.Length);
        var emulatorSpecs = new List<EmulatorSpec>();
        foreach (var text in args.Emulators)
        {
            var (spec, why) = EmulatorSpec.Parse(text);
            if (spec is null) return new LoadOutcome { Failure = why, BadOptions = true };
            emulatorSpecs.Add(spec);
        }
        var slots = server == Codebase.GSMounts ? args.Slots ?? [.. scenario.Slots] : [];

        // A real mount's setup comes first: the run won't start until the topology and cameras are filled in.
        if (LoadGuided.SetupProblem(scenario, args.UsbTopology, args.Cameras) is { } setup) return new LoadOutcome { Failure = setup, BadOptions = true };

        // The limits and the run to compare with, before anything connects: a bad file or reference is refused, not found out after a long run.
        var (limits, baseline, setupProblem, slotLimits) = await PrepareAsync(args, scenario, target, store, slots);
        if (setupProblem is not null) return new LoadOutcome { Failure = setupProblem, BadOptions = true };

        // One short connection first: who the device says it is, and the pre-motion gate, before any load client exists.
        DeviceIdentity identity;
        ITimedTelescopeSession? probe = null;
        status?.Invoke($"Connecting to {target.Display}…");
        try
        {
            probe = await OpenAsync(target, callTimeout);
            await probe.ConnectClientAsync(callTimeout);
            identity = await ReadIdentityAsync(probe, callTimeout);
            if (scenario.Needs.Motion && options.AllowMotion && options.SafetyWarnings)
            {
                var ctx = new CheckContext(probe, target, options, SourceLocator.None, _ => { }, token);
                var warnings = await MotionGate.EvaluateAsync(ctx, unattended: true, requireReads: true);
                if (warnings.Count > 0 && await askGate(warnings) != GateDecision.Proceed)
                    return new LoadOutcome { StoppedAtGate = true };
            }
        }
        catch (OperationCanceledException)
        {
            return new LoadOutcome { StoppedAtGate = true };
        }
        catch (Exception ex)
        {
            return new LoadOutcome { Failure = $"Couldn't connect to {target.Display}: {AscomError.Describe(ex)}" };
        }
        finally
        {
            if (probe is not null)
                try { await probe.ReleaseAsync(callTimeout); }
                catch (Exception) { /* the run's own clients are released and reported below; this one only read the identity */ }
        }

        // The mount emulators, listening before any client connects.
        EmulatorSet? emulators = null;
        if (emulatorSpecs.Count > 0)
        {
            status?.Invoke("Starting the mount emulator…");
            try { emulators = await EmulatorSet.StartAsync(emulatorSpecs, token); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return new LoadOutcome { Failure = ex.Message, BadOptions = true }; }
            catch (OperationCanceledException) { return new LoadOutcome { StoppedAtGate = true }; }
        }
        await using var emulatorOwner = emulators;

        var id = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];
        var csvPath = Path.Combine(store.Folder, id + ".csv");
        using var api = ApiLinkFor(target);
        // With several slots each slot's own server figures are read, through a control client on that slot.
        var slotFigures = new List<SlotFigureSource>();
        using var slotApis = new DisposeAll();
        for (var i = 1; i < slots.Count; i++)
        {
            var link = ApiLinkFor(target with { ProgId = GsMountsNames.DriverFor(slots[i]) });
            if (link is not null) slotApis.Add(link);
            slotFigures.Add(new SlotFigureSource(slots[i], i + 1, new ServerFigureReader(link is null ? null : link.ReadAsync)));
        }
        var engine = new LoadEngine(scenario,
            new LoadRunOptions
            {
                Length = length, ClientScale = args.Clients ?? 1, AllowMotion = options.AllowMotion, CallTimeout = callTimeout, CsvPath = csvPath,
                OnProgress = progress,
                ServerFigures = new ServerFigureReader(api is null ? null : api.ReadAsync), ServerSampleInterval = SampleInterval,
                FirstSlot = slots.Count > 1 ? slots[0] : null, SlotFigures = slotFigures,
                Faults = emulators, Prompter = plan.Prompter,
                OpenCamera = role => CameraDevices.Open(args.Cameras[role], callTimeout)
            },
            (_, number) => OpenAsync(slots.Count > 1 ? target with { ProgId = GsMountsNames.DriverFor(SlotFor(slots, number)) } : target, callTimeout));
        if (engine.Problem() is { } problem) return new LoadOutcome { Failure = problem, BadOptions = true };

        // The load generators start first, and the host's CPU is sampled from the moment the clients begin.
        var generatorPlan = new LoadGeneratorPlan(Math.Max(args.CpuPercent, scenario.Load.Cpu), args.Disk || scenario.Load.Disk, args.Defender || scenario.Load.Defender);
        LoadGeneratorSet? generators = null;
        var pc = PcInfo.Collect(args.UsbTopology);
        var started = DateTimeOffset.Now;
        LoadRunResult result;
        HostFigures host;
        using var sampler = new HostSampler(() => ServerProcessFinder.Find(target));
        try
        {
            if (generatorPlan.Any)
            {
                status?.Invoke("Starting the load generators…");
                generators = await LoadGeneratorSet.StartAsync(generatorPlan, token);
            }
            status?.Invoke($"Running {scenario.Id} {scenario.Name}…");
            sampler.Start();
            result = await engine.RunAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new LoadOutcome { StoppedAtGate = true };
        }
        catch (Exception ex)
        {
            return new LoadOutcome { Failure = $"The Load test couldn't run: {AscomError.Describe(ex)}" };
        }
        finally
        {
            host = await sampler.StopAsync();
            if (generators is not null) await generators.DisposeAsync();
        }
        if (emulators is not null)
        {
            try { result.Emulator = await emulators.FiguresAsync(result.PulseCalls); }
            catch (Exception ex) when (ex is not OperationCanceledException) { result.Notes.Add($"The mount emulator's figures couldn't be read: {AscomError.Describe(ex)}."); }
        }
        result.Notes.AddRange(generators?.Notes ?? []);
        if (host.PcCpuAvg > 90 && generatorPlan.CpuPercent == 0)
            result.Notes.Add($"The PC averaged {host.PcCpuAvg:0}% CPU with no CPU load generator on: something else was using it, which will have slowed the calls.");

        var report = LoadReportBuilder.Build(id, target, options, identity, started, scenario, result, limits, baseline, pc, host, generators?.Running, args.Cameras, slotLimits);
        if (!plan.Save) return new LoadOutcome { Report = report, Result = result };
        try
        {
            await store.SaveAsync(report);
            return new LoadOutcome { Report = report, Result = result };
        }
        catch (Exception ex)
        {
            return new LoadOutcome { Report = report, Result = result, SaveError = $"The report couldn't be saved to {store.Folder}: {ex.Message}" };
        }
    }

    /// <summary>
    /// The limits file (<c>--limits</c>, else <c>limits.json</c> from the Load files) and the run to compare with (<c>--compare</c>, else the
    /// latest finished run of the same scenario on this PC and device). A problem is the options' fault.
    /// </summary>
    /// <summary>What a run needs before it starts: the limits, the report to compare with, what's wrong (if anything), and the limits each slot is judged by when its own baseline set them.</summary>
    internal sealed record LoadSetup(LoadLimitSet? Limits, RunReport? Baseline, string? Problem, IReadOnlyDictionary<int, LoadLimitSet>? SlotLimits = null)
    {
        public void Deconstruct(out LoadLimitSet? limits, out RunReport? baseline, out string? problem) => (limits, baseline, problem) = (Limits, Baseline, Problem);
    }

    internal static async Task<LoadSetup> PrepareAsync(LoadArgs args, LoadScenario scenario, TestTarget target, ReportStore store, IReadOnlyList<int>? slots = null)
    {
        slots ??= [];
        LoadLimitSet? limits = null;
        string? path = null, origin = "built-in";
        if (args.LimitsFile is { } given) (path, origin) = (given, "your file");
        else if (LoadFiles.For(store).Find("limits.json") is { } found) (path, origin) = (found.Path, found.OriginText);
        if (path is not null)
        {
            string text;
            try { text = await File.ReadAllTextAsync(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new LoadSetup(null, null, $"the limits file {path} couldn't be read: {ex.Message}");
            }
            var (set, problems) = LoadLimitSet.Parse(text, Path.GetFileName(path), origin);
            if (set is null) return new LoadSetup(null, null, string.Join(" ", problems));
            limits = set;
        }

        // --baseline: this server's own normal sets its dispatch limits (a clean run of the same server; a one-guider run for the typical limits, a run of this scenario for the spread and worst).
        // With several slots each baseline sets the slot it was made on, or every slot a multi-slot report holds, and each slot is judged by its own limits.
        Dictionary<int, LoadLimitSet>? slotLimits = null;
        var several = slots.Count > 1;
        foreach (var baselineRef in args.BaselineReports)
        {
            RunReport? clean;
            try { clean = await store.LoadAsync(baselineRef); }
            catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException) { return new LoadSetup(null, null, $"--baseline {baselineRef}: that report couldn't be read: {ex.Message}"); }
            if (clean?.Load is null) return new LoadSetup(null, null, $"--baseline {baselineRef}: there's no saved Load report with that ID or reference.");
            if (several ? clean.Target.Codebase != target.Codebase || !GsMountsNames.IsDriver(clean.Target.ProgId) : !TestTarget.SameDevice(clean.Target, target))
                return new LoadSetup(null, null, $"--baseline {baselineRef}: that report is of a different server or device.");
            if (limits is null) continue;
            var sameScenario = clean.Load.ScenarioId == scenario.Id;
            if (!several)
            {
                var (based, changed) = clean.Load.Server is { } figures ? limits.WithBaseline(figures, clean.Reference, sameScenario) : (limits, 0);
                if (changed == 0)
                    return new LoadSetup(null, null, $"--baseline {baselineRef}: that run has no pulse dispatch figures from the server (the server must offer the gs.* actions, and the run must pulse).");
                limits = based;
                continue;
            }
            var bySlot = clean.Load.SlotServers.Count > 1 ? clean.Load.SlotServers.ToDictionary(s => s.Key, s => s.Value)
                : GsMountsNames.SlotOf(clean.Target.ProgId) is { } own && clean.Load.Server is { } one ? new Dictionary<int, ServerFigures> { [own] = one } : [];
            var set = 0;
            foreach (var (slot, figures) in bySlot.Where(s => slots.Contains(s.Key)).OrderBy(s => s.Key))
            {
                slotLimits ??= [];
                var (based, changed) = (slotLimits.GetValueOrDefault(slot) ?? limits).WithBaseline(figures, clean.Reference, sameScenario);
                if (changed == 0) continue;
                slotLimits[slot] = based;
                set++;
            }
            if (set == 0)
                return new LoadSetup(null, null, $"--baseline {baselineRef}: that report has no pulse dispatch figures for slot {string.Join(" or ", slots)} (the server must offer the gs.* actions, and the run must pulse on that slot).");
        }

        RunReport? baseline = null;
        if (args.Compare is { } reference)
        {
            try { baseline = await store.LoadAsync(reference); }
            catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException) { return new LoadSetup(null, null, $"--compare {reference}: that report couldn't be read: {ex.Message}"); }
            if (baseline?.Load is null) return new LoadSetup(null, null, $"--compare {reference}: there's no saved Load report with that ID or reference.");
        }
        else
        {
            baseline = (await store.ListAsync()).Where(r => r.Load is { } l && l.ScenarioId == scenario.Id && !r.Cancelled
                    && string.Equals(l.Machine, Environment.MachineName, StringComparison.OrdinalIgnoreCase) && TestTarget.SameDevice(r.Target, target))
                .OrderByDescending(r => r.Started).FirstOrDefault();
        }
        return new LoadSetup(limits, baseline, null, slotLimits);
    }

    /// <summary>
    /// <c>--run Load</c>: runs the scenario and says how it went. Exit code: 0 nothing wrong, 1 the harness was overloaded or calls
    /// failed or hung, 2 the options can't be used, 3 stopped.
    /// </summary>
    public static async Task<int> RunAsync(TestTarget target, Codebase server, RunOptions options, LoadArgs args, LoadScenario scenario,
        ReportStore store, string? markdownPath, GateDecision gatePolicy, SourceLocator? source = null)
    {
        RunReport? followsUp = null;
        if (args.Follow is { } followId)
        {
            try { followsUp = await store.LoadAsync(followId); }
            catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException) { followsUp = null; }
            if (followsUp is null)
            {
                Console.Error.WriteLine($"--run Load: --follow {followId}: no saved report with that reference or id in {store.Folder}.");
                return 2;
            }
            if (LoadTiers.Problem(followsUp.Options.Tier + 1, followsUp) is { } followProblem)
            {
                Console.Error.WriteLine($"--run Load: --follow {followId}: {followProblem}");
                return 2;
            }
            Console.WriteLine($"Tier {followsUp.Options.Tier + 1}, following up {followsUp.Reference}: {string.Join(", ", LoadTiers.Next(followsUp)!.Limits)}.");
        }

        var length = args.Minutes is { } m ? TimeSpan.FromMinutes(m) : scenario.Length;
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
        var lastMinute = 0;
        try
        {
            var outcome = await ExecuteAsync(new LoadRunPlan(target, server, options, args, scenario, store) { FollowsUp = followsUp, Source = source, Prompter = PrompterOverride ?? new ConsolePrompter() },
                warnings => Task.FromResult(Cli.GateAnswer(warnings, gatePolicy)), null,
                p =>
                {
                    // A line a minute, so a long run shows it is alive.
                    var minute = (int)p.Elapsed.TotalMinutes;
                    if (minute > lastMinute) { lastMinute = minute; Console.WriteLine($"  {minute} of {p.Length.TotalMinutes:0.##} minutes…"); }
                }, cts.Token);

            if (outcome.StoppedAtGate)
            {
                Console.Error.WriteLine("Stopped before the mount moved: nothing was run.");
                return 3;
            }
            if (outcome.Failure is { } failure)
            {
                Console.Error.WriteLine(outcome.BadOptions ? $"--run Load: {failure}" : failure);
                return outcome.BadOptions ? 2 : 1;
            }
            var report = outcome.Report!;
            var result = outcome.Result!;
            if (markdownPath is { } md) await File.WriteAllTextAsync(md, ReportStore.ToMarkdown(report));

            Console.WriteLine();
            foreach (var member in result.Members.Values.OrderBy(x => x.Member, StringComparer.Ordinal))
                Console.WriteLine($"  {member.Member,-26} {member.Calls,8:N0} calls, service p99 {member.Service.Percentile(99):0.0#} ms (max {member.Service.MaxMs:0.0#}), errors {member.Errors:N0}{(member.Refused > 0 ? $", refused {member.Refused:N0}" : "")}");
            foreach (var n in result.Notes) Console.WriteLine($"  note: {n}");
            if (result.HarnessOverloaded) Console.Error.WriteLine($"Harness overloaded: {result.OverloadReason}");
            foreach (var limit in result.Members.Count > 0 ? report.Load!.Limits : [])
                Console.WriteLine($"  limit {limit.Title}: {limit.Measured ?? "not measured"} ({limit.Limit}) {limit.Status}");
            if (report.Load!.Comparison is { } cmp)
                Console.WriteLine($"  compared with {cmp.BaselineReference}: " + (cmp.Rows.Count(r => r.Verdict is "slower" or "worse") is var slower and > 0 ? $"{slower} figure(s) slower" : "nothing slower") + ".");
            Console.WriteLine($"{report.Label}: {report.Count(Outcome.Fail)} failed, {report.Count(Outcome.Error)} errors, {report.Count(Outcome.Pass)} passed.");
            if (outcome.SaveError is { } saveError)
            {
                Console.Error.WriteLine(saveError);
                return 1;
            }
            Console.WriteLine($"Report {report.Reference}: {Path.Combine(store.Folder, report.Id + ".json")}");
            if (result.CsvRows > 0) Console.WriteLine($"Every call: {result.CsvPath}");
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

    /// <summary>For the harness's own tests: answers a guided run's prompts instead of the console.</summary>
    internal static ILoadPrompter? PrompterOverride { get; set; }

    /// <summary>For the harness's own tests: every run is this long, so a tier's several runs are seconds, not minutes.</summary>
    internal static TimeSpan? LengthOverride { get; set; }

    /// <summary>The slot a connection goes to: the clients take the slots in turn, and the control client (number 0) takes the first.</summary>
    internal static int SlotFor(IReadOnlyList<int> slots, int number) => slots[Math.Max(0, number - 1) % slots.Count];

    /// <summary>How often the server's figures are read (a minute; the harness's own tests shorten it).</summary>
    internal static TimeSpan SampleInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>For the harness's own tests: reads link figures from this instead of GS.Mounts' mount API.</summary>
    internal static Func<Task<LinkFigures?>>? ApiLinkOverride { get; set; }

    private sealed class DisposeAll : IDisposable
    {
        private readonly List<IDisposable> _items = [];
        public void Add(IDisposable item) => _items.Add(item);
        public void Dispose() { foreach (var item in _items) item.Dispose(); }
    }

    private sealed class ApiLink(Func<Task<LinkFigures?>> read, IDisposable? owner) : IDisposable
    {
        public Task<LinkFigures?> ReadAsync() => read();
        public void Dispose() => owner?.Dispose();
    }

    /// <summary>GS.Mounts' mount API for a GS.Mounts driver on this PC, for the link figures until its gs.* actions exist; null for any other server.</summary>
    private static ApiLink? ApiLinkFor(TestTarget target)
    {
        if (ApiLinkOverride is { } over) return new ApiLink(over, null);
        if (target.Kind != TargetKind.Com || !OperatingSystem.IsWindows() || GsMountsNames.ApiProgIds(target.ProgId) is not { Count: > 0 } ids) return null;
        return Create(ids);

        [SupportedOSPlatform("windows")]
        static ApiLink? Create(IReadOnlyList<string> ids)
        {
            var link = new MountApiLink(ids);
            return link.IsRegistered ? new ApiLink(link.ReadAsync, link) : null;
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
