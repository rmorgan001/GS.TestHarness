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

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using ASCOM.Common.DeviceInterfaces;

namespace GS.TestHarness.Engine;

/// <summary>How a Load run is set up, apart from the scenario.</summary>
public sealed record LoadRunOptions
{
    /// <summary>Overrides the scenario's length.</summary>
    public TimeSpan? Length { get; init; }

    /// <summary>Scales every client's count (--clients).</summary>
    public int ClientScale { get; init; } = 1;

    /// <summary>The Motion switch: a scenario that slews or pulses is refused without it.</summary>
    public bool AllowMotion { get; init; }

    /// <summary>A call that doesn't answer in this time is hung.</summary>
    public TimeSpan CallTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Every call is streamed here as a CSV row as the run goes; null for none.</summary>
    public string? CsvPath { get; init; }

    /// <summary>Seeds the pulse lengths and slew targets, so a run repeats.</summary>
    public int Seed { get; init; } = 1;

    /// <summary>Reads the server's own figures (the gs.* actions) at the start, every <see cref="ServerSampleInterval"/> and at the end; null for the client side only.</summary>
    public IServerFigureSource? ServerFigures { get; init; }

    public TimeSpan ServerSampleInterval { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>The slot <see cref="ServerFigures"/> reads (the control client's), when the run uses more than one slot.</summary>
    public int? FirstSlot { get; init; }

    /// <summary>The other slots' figures, each read through its own control client (<see cref="SlotFigureSource.ControlNumber"/> opens a connection to that slot).</summary>
    public IReadOnlyList<SlotFigureSource> SlotFigures { get; init; } = [];

    /// <summary>The mount emulator's faults, set off at the times the scenario's slowreply, silence, badreply and unplug events give; null where there is no emulator.</summary>
    public IEmulatorFaults? Faults { get; init; }

    /// <summary>Asks the user for the steps only a person can do (the scenario's prompt events); null where no one can be asked.</summary>
    public ILoadPrompter? Prompter { get; init; }

    /// <summary>Opens the camera for a role a scenario drives (see <see cref="LoadCamera"/>); null where there is none.</summary>
    public Func<string, ILoadCamera>? OpenCamera { get; init; }

    /// <summary>How long the user has to say a prompt is done.</summary>
    public TimeSpan PromptWait { get; init; } = LoadGuided.PromptWait;

    /// <summary>Told about twice a second while the run is going (on a pool thread).</summary>
    public Action<LoadProgress>? OnProgress { get; init; }
}

/// <summary>How far a Load run has got: for a progress bar and a live count.</summary>
public sealed record LoadProgress(TimeSpan Elapsed, TimeSpan Length, long Actions, long Errors, long LateActions)
{
    public double Fraction => Length <= TimeSpan.Zero ? 0 : Math.Clamp(Elapsed / Length, 0, 1);
}

/// <summary>Drops or stalls a client's connection mid-request. A session that can implements this (the Alpaca one will); others can't.</summary>
public interface ILoadFaultInjector
{
    Task DropAsync();
    Task StallAsync(TimeSpan duration);
}

/// <summary>
/// Runs a Load scenario against a telescope driver: every client is its own driver connection with its own thread, started
/// before the run begins so the harness never times its own thread start-up. Each client's calls are scheduled on absolute times
/// and timed from inside (<see cref="ITimedTelescopeSession"/>), against when each was due. If the harness itself falls behind its
/// schedule, the run says so (<see cref="LoadRunResult.HarnessOverloaded"/>) rather than blaming the server.
/// </summary>
/// <summary>One more slot's server figures: the slot, the number of the connection that reads them, and the reader.</summary>
public sealed record SlotFigureSource(int Slot, int ControlNumber, IServerFigureSource Source);

public sealed class LoadEngine(LoadScenario scenario, LoadRunOptions options,
    Func<LoadClient, int, Task<ITimedTelescopeSession>> openSession /* the client's kind, and its connection number */)
{
    /// <summary>A call that begins later than this after it was due, with nothing of the client's own in the way, is the harness's lateness.</summary>
    public const double HarnessLateMs = 50;

    /// <summary>The run is overloaded when this share of its calls (or more) began harness-late.</summary>
    public const double OverloadShare = 0.01;

    /// <summary>A client this many periods behind its schedule skips ticks to catch up, and counts them.</summary>
    public const int MaxBacklogPeriods = 5;

    private static readonly TimeSpan SlewTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan PulsePoll = TimeSpan.FromMilliseconds(10);

    /// <summary>For the harness's own tests: runs on a client's thread after it wakes for an action, before it is timed (a stalled harness).</summary>
    internal Action? AfterWake { get; init; }

    /// <summary>Why the scenario can't run with these options, or null.</summary>
    public string? Problem()
    {
        if (scenario.Needs.Motion && !options.AllowMotion) return $"{scenario.Id} slews or pulses the mount: the Motion switch must be on.";
        if (options.ClientScale < 1) return "the client scale must be at least 1.";
        if (scenario.Clients.Any(c => c.DrivesMotion) && scenario.Needs.Mount == "real" && !scenario.Needs.Motion)
            return $"{scenario.Id} drives the mount but doesn't say so (needs.motion).";
        return null;
    }

    public async Task<LoadRunResult> RunAsync(CancellationToken token)
    {
        if (Problem() is { } problem) throw new InvalidOperationException(problem);
        var length = options.Length ?? scenario.Length;
        var result = new LoadRunResult { ScenarioId = scenario.Id, StartedAt = DateTimeOffset.Now };
        var clients = new List<ClientRun>();
        var cameras = new List<CameraRun>();
        ITimedTelescopeSession? control = null;
        var extraControls = new List<(SlotFigureSource Slot, ITimedTelescopeSession Session)>();
        (bool Tracking, bool Known) startTracking = default;
        CsvSink? csv = options.CsvPath is { } path ? new CsvSink(path) : null;
        using var timer = new HighResolutionTimer();
        try
        {
            // The control client puts the mount back at the end, whatever happens to the others.
            control = await OpenAndConnectAsync(new LoadClient { Name = "control" }, 0);
            try { startTracking = (await control.RunAsync(t => t.Tracking, options.CallTimeout), true); }
            catch (Exception ex) when (ex is not OperationCanceledException) { result.Notes.Add($"Tracking couldn't be read at the start ({ex.GetType().Name}), so it won't be put back."); }

            if (options.ServerFigures is { } figures)
            {
                try { await figures.BeginAsync(control, options.CallTimeout); }
                catch (Exception ex) when (ex is not OperationCanceledException) { result.Notes.Add($"The server's figures couldn't be started: {AscomError.Describe(ex)}."); }
            }

            // A control client for each other slot, to read its figures: the server's figures differ from slot to slot.
            foreach (var slot in options.SlotFigures)
            {
                try
                {
                    var extra = await OpenAndConnectAsync(new LoadClient { Name = "control" }, slot.ControlNumber);
                    extraControls.Add((slot, extra));
                    await slot.Source.BeginAsync(extra, options.CallTimeout);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    result.Notes.Add($"Slot {slot.Slot}'s figures couldn't be started: {AscomError.Describe(ex)}.");
                }
            }

            var number = 1; // each connection's own number (0 is the control client's)
            foreach (var spec in scenario.Clients.Where(c => c.Camera is null))
                for (var i = 0; i < spec.Count * options.ClientScale; i++)
                    clients.Add(new ClientRun(spec, i, spec.Count * options.ClientScale, await OpenAndConnectAsync(spec, number++)));
            result.Clients = clients.Count + 1;

            await TurnTrackingOnAsync(result, clients);

            // One thread per client, started and waiting before the run begins.
            var go = new ManualResetEventSlim(false);
            long start = 0, end = 0;
            var threads = new List<Thread>();
            foreach (var spec in scenario.Clients.Where(c => c.Camera is not null))
            {
                var camera = new CameraRun(spec);
                cameras.Add(camera);
                var opened = new ManualResetEventSlim(false);
                var thread = new Thread(() =>
                {
                    try { RunCamera(camera, opened, go, () => (start, end), token); }
                    catch (Exception ex) { camera.Failure = ex; opened.Set(); }
                })
                { IsBackground = true, Name = $"Load camera {spec.Camera!.Role}" };
                if (OperatingSystem.IsWindows()) thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                threads.Add(thread);
                await Task.Run(() => opened.Wait(options.CallTimeout + TimeSpan.FromSeconds(30)), CancellationToken.None);
            }
            foreach (var client in clients)
            {
                var thread = new Thread(() =>
                {
                    go.Wait();
                    try { RunClient(client, start, end, length, token, csv); }
                    catch (Exception ex) { client.Failure = ex; }
                })
                { IsBackground = true, Name = $"Load client {client.Spec.Name} {client.Instance + 1}" };
                thread.Start();
                threads.Add(thread);
            }
            start = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 20; // 50 ms to get every thread to its wait
            end = start + (long)(length.TotalSeconds * Stopwatch.Frequency);
            var clock = Stopwatch.StartNew();
            go.Set();
            using var finished = new CancellationTokenSource();
            var faults = RunFaultsAsync(result, finished.Token, token);
            var prompts = RunPromptsAsync(result, clock, finished.Token);
            var ticker = options.OnProgress is null ? Task.CompletedTask : Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        await Task.Delay(500, finished.Token);
                        // Whoever is watching may have gone away: that must not cost the run its result.
                        try
                        {
                            options.OnProgress(new LoadProgress(clock.Elapsed, length, clients.Sum(c => Volatile.Read(ref c.Actions)),
                                clients.Sum(c => Volatile.Read(ref c.Errors)), clients.Sum(c => Volatile.Read(ref c.LateActions))));
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException) { }
                    }
                }
                catch (OperationCanceledException) { }
            });
            // The server's figures are read through the control client, every interval, while the others run.
            var sampler = options.ServerFigures is null ? Task.CompletedTask : Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        await Task.Delay(options.ServerSampleInterval, finished.Token);
                        await options.ServerFigures.SampleAsync(control, options.CallTimeout, clock.Elapsed.TotalSeconds);
                        foreach (var (slot, session) in extraControls)
                            await slot.Source.SampleAsync(session, options.CallTimeout, clock.Elapsed.TotalSeconds);
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { lock (result.Notes) result.Notes.Add($"Reading the server's figures stopped: {AscomError.Describe(ex)}."); }
            });
            await Task.Run(() => { foreach (var t in threads) t.Join(); }, CancellationToken.None);
            // The run's length is the clients' own: what is read and tidied up afterwards isn't part of it.
            var ranSeconds = clock.Elapsed.TotalSeconds - 0.05;
            finished.Cancel();
            await faults;
            await prompts;
            await ticker;
            await sampler;
            if (options.ServerFigures is { } last)
            {
                try
                {
                    await last.SampleAsync(control, options.CallTimeout, clock.Elapsed.TotalSeconds);
                    result.Server = last.Result();
                    if (options.FirstSlot is { } first && extraControls.Count > 0) result.SlotServers[first] = result.Server;
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { result.Notes.Add($"The server's figures couldn't be read at the end: {AscomError.Describe(ex)}."); }
            }
            foreach (var (slot, session) in extraControls)
            {
                try
                {
                    await slot.Source.SampleAsync(session, options.CallTimeout, clock.Elapsed.TotalSeconds);
                    result.SlotServers[slot.Slot] = slot.Source.Result();
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { result.Notes.Add($"Slot {slot.Slot}'s figures couldn't be read at the end: {AscomError.Describe(ex)}."); }
            }
            result.Seconds = ranSeconds;
            result.Cancelled = token.IsCancellationRequested;
            Collect(result, clients);
            CollectCameras(result, cameras);
        }
        finally
        {
            await CleanUpAsync(result, clients, control, startTracking, [.. extraControls.Select(e => e.Session)]);
            if (csv is not null)
            {
                result.CsvRows = await csv.CloseAsync();
                result.CsvPath = options.CsvPath;
                if (csv.Error is { } csvError) result.Notes.Add($"The CSV of every call is incomplete: it couldn't be written ({csvError.GetType().Name}: {csvError.Message}).");
            }
        }
        return result;
    }

    // The emulator's faults, each at its time. Without an emulator they are said to have been skipped.
    private async Task RunFaultsAsync(LoadRunResult result, CancellationToken stop, CancellationToken run)
    {
        var events = scenario.Events.Where(e => LoadScenarios.EmulatorEventKinds.Contains(e.Do)).OrderBy(e => e.At.Value).ToList();
        if (events.Count == 0) return;
        if (options.Faults is null)
        {
            lock (result.Notes) result.Notes.Add($"{events.Count} emulator event(s) were skipped: the run has no mount emulator (--emulator).");
            return;
        }
        var clock = Stopwatch.StartNew();
        try
        {
            foreach (var e in events)
            {
                var wait = e.At.Value - clock.Elapsed;
                if (wait > TimeSpan.Zero) await Task.Delay(wait, stop);
                var kind = e.Do switch { "slowreply" => "slow", "badreply" => "corrupt", var other => other };
                await options.Faults.FaultAsync(kind, e.Ms ?? 0);
                lock (result.Notes) result.Notes.Add($"Emulator: {e.Do}{(e.Ms is { } ms ? " " + ms + " ms" : "")} at {e.At}.");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { lock (result.Notes) result.Notes.Add($"An emulator event failed: {AscomError.Describe(ex)}."); }
        _ = run;
    }

    // The scenario's prompts, each at its time: shown to the user, who has PromptWait to say it's done. The clients carry on meanwhile.
    private async Task RunPromptsAsync(LoadRunResult result, Stopwatch clock, CancellationToken stop)
    {
        foreach (var e in scenario.Events.Where(e => e.Do == "prompt").OrderBy(e => e.At.Value))
        {
            try
            {
                var wait = e.At.Value - clock.Elapsed;
                if (wait > TimeSpan.Zero) await Task.Delay(wait, stop);
            }
            catch (OperationCanceledException) { return; }
            var shown = clock.Elapsed.TotalSeconds;
            var done = false;
            if (options.Prompter is null) lock (result.Notes) result.Notes.Add($"A prompt at {e.At} (\"{e.Text}\") wasn't shown: there was no one to ask.");
            else
            {
                try { done = await options.Prompter.AskAsync(e.Text!, options.PromptWait, stop); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { lock (result.Notes) result.Notes.Add($"A prompt at {e.At} failed: {AscomError.Describe(ex)}."); }
            }
            var doneAt = done ? clock.Elapsed.TotalSeconds : (double?)null;
            lock (result.Prompts) result.Prompts.Add(new LoadPromptRecord(e.Text!, e.Expect, shown, doneAt));
        }
    }

    // ---------- Cameras the harness drives ----------

    private sealed class CameraRun(LoadClient spec)
    {
        public LoadClient Spec { get; } = spec;
        public Dictionary<string, LoadMemberStats> Stats { get; } = new(StringComparer.Ordinal);
        public Dictionary<(string, string), (long Count, string First)> ErrorKinds { get; } = [];
        public long Exposures, Failed;
        public Exception? Failure;
    }

    private static LoadMemberStats StatsOf(CameraRun c, string member)
    {
        if (!c.Stats.TryGetValue(member, out var stats)) c.Stats[member] = stats = new LoadMemberStats { Member = member };
        return stats;
    }

    private static void CameraError(CameraRun c, string member, Exception ex)
    {
        var stats = StatsOf(c, member);
        stats.Calls++;
        stats.Errors++;
        c.Failed++;
        var error = AscomError.Unwrap(ex) ?? ex;
        var key = (member, error.GetType().Name);
        c.ErrorKinds[key] = c.ErrorKinds.TryGetValue(key, out var seen) ? (seen.Count + 1, seen.First) : (1, error.Message);
    }

    /// <summary>
    /// A camera client: opened and connected on its own thread before the run begins, then exposures one after another until the run
    /// ends. Times the call that starts an exposure, how long past its length the image took to be ready, and the read of the image.
    /// </summary>
    private void RunCamera(CameraRun c, ManualResetEventSlim opened, ManualResetEventSlim go, Func<(long Start, long End)> window, CancellationToken token)
    {
        var camSpec = c.Spec.Camera!;
        ILoadCamera? camera = null;
        try
        {
            try
            {
                camera = (options.OpenCamera ?? throw new InvalidOperationException("no camera is set up for this run"))(camSpec.Role);
                camera.Connect();
            }
            catch (Exception ex)
            {
                c.Failure = ex;
                return;
            }
            finally { opened.Set(); }
            go.Wait();
            var (_, end) = window();
            var seconds = camSpec.Exposure.Value.TotalSeconds;
            while (!token.IsCancellationRequested && Stopwatch.GetTimestamp() < end)
            {
                var began = Stopwatch.GetTimestamp();
                try { camera.StartExposure(seconds); }
                catch (Exception ex) { CameraError(c, "Camera.StartExposure", ex); if (!Pause(TimeSpan.FromSeconds(1), end, token)) break; continue; }
                var started = StatsOf(c, "Camera.StartExposure");
                started.Calls++;
                started.Service.Add(Ms(Stopwatch.GetTimestamp() - began));

                // Ready some time after its length: how much longer is the camera's (and the link's) doing.
                var giveUp = began + Ticks(TimeSpan.FromSeconds(seconds) + options.CallTimeout + TimeSpan.FromSeconds(30));
                var ready = false;
                var readError = false;
                try
                {
                    while (!token.IsCancellationRequested && Stopwatch.GetTimestamp() < giveUp)
                    {
                        if (camera.ImageReady) { ready = true; break; }
                        Thread.Sleep(20);
                        if (Stopwatch.GetTimestamp() >= end) break;      // the run is over: an exposure still going is aborted
                    }
                }
                catch (Exception ex) { CameraError(c, "Camera.ImageReady", ex); readError = true; }
                if (!ready)
                {
                    // The run ended in mid exposure, or the image never came.
                    camera.Abort();
                    if (!readError && !token.IsCancellationRequested && Stopwatch.GetTimestamp() < end) CameraError(c, "Camera.ImageReady", new TimeoutException($"no image {seconds:0.#} s exposure + {options.CallTimeout.TotalSeconds:0}s after it started"));
                    break;
                }
                var overrun = StatsOf(c, "Camera.ExposureOverrun");
                overrun.Calls++;
                overrun.Service.Add(Math.Max(0, Ms(Stopwatch.GetTimestamp() - began) - seconds * 1000));

                if (camSpec.Download)
                {
                    var read = Stopwatch.GetTimestamp();
                    try
                    {
                        camera.ReadImage();
                        var stats = StatsOf(c, "Camera.ImageArray");
                        stats.Calls++;
                        stats.Service.Add(Ms(Stopwatch.GetTimestamp() - read));
                    }
                    catch (Exception ex) { CameraError(c, "Camera.ImageArray", ex); continue; }
                }
                c.Exposures++;
                if (camSpec.Gap.Value > TimeSpan.Zero && !Pause(camSpec.Gap.Value, end, token)) break;
            }
        }
        finally
        {
            try { camera?.Dispose(); }
            catch (Exception ex) when (ex is not OperationCanceledException) { c.Failure ??= ex; }
        }
    }

    private static bool Pause(TimeSpan wait, long end, CancellationToken token)
    {
        var until = Math.Min(Stopwatch.GetTimestamp() + Ticks(wait), end);
        return WaitUntil(until, token) && Stopwatch.GetTimestamp() < end;
    }

    private void CollectCameras(LoadRunResult result, List<CameraRun> cameras)
    {
        foreach (var c in cameras)
        {
            foreach (var (member, stats) in c.Stats)
            {
                if (!result.Members.TryGetValue(member, out var all)) result.Members[member] = all = new LoadMemberStats { Member = member };
                all.Add(stats);
            }
            foreach (var (key, value) in c.ErrorKinds)
            {
                var existing = result.ErrorKinds.FindIndex(e => e.Member == key.Item1 && e.Kind == key.Item2);
                if (existing >= 0) result.ErrorKinds[existing] = result.ErrorKinds[existing] with { Count = result.ErrorKinds[existing].Count + value.Count };
                else result.ErrorKinds.Add(new LoadErrorKind(key.Item1, key.Item2, value.Count, value.First));
            }
            var camSpec = c.Spec.Camera!;
            result.Notes.Add($"Camera {camSpec.Role}: {c.Exposures:N0} exposures of {camSpec.Exposure.Value.TotalSeconds:0.#} s taken{(camSpec.Download ? " and read" : "")}{(c.Failed > 0 ? $", {c.Failed:N0} calls failed" : "")}.");
            if (c.Failure is { } failure) result.Notes.Add($"Camera {camSpec.Role} stopped: {AscomError.Describe(failure)}.");
        }
    }

    // ---------- Opening and closing ----------

    private async Task<ITimedTelescopeSession> OpenAndConnectAsync(LoadClient spec, int index)
    {
        var session = await openSession(spec, index);
        try
        {
            await session.ConnectClientAsync(options.CallTimeout);
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    /// <summary>Stops any slew, puts tracking back, and releases every client, on finish, cancel and failure alike.</summary>
    /// <summary>A mount that isn't tracking refuses every PulseGuide, so a client that pulses finds it off, turns it on and notes that, for the end of the run to put back.</summary>
    private async Task TurnTrackingOnAsync(LoadRunResult result, List<ClientRun> clients)
    {
        foreach (var client in clients.Where(c => c.Spec.Pulse is not null))
        {
            try
            {
                if (await client.Session.RunAsync(t => t.Tracking, options.CallTimeout)) continue;
                if (!await client.Session.RunAsync(t => t.CanSetTracking, options.CallTimeout))
                {
                    result.Notes.Add($"{client.Spec.Name} {client.Instance + 1}: the mount isn't tracking and can't be told to, so its pulses will be refused.");
                    continue;
                }
                await client.Session.RunAsync(t => t.Tracking = true, options.CallTimeout);
                client.TurnedTrackingOn = true;
                result.Notes.Add($"{client.Spec.Name} {client.Instance + 1}: the mount wasn't tracking, so tracking was turned on for the run.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result.Notes.Add($"{client.Spec.Name} {client.Instance + 1}: tracking couldn't be checked or turned on ({AscomError.Describe(ex)}).");
            }
        }
    }

    private async Task CleanUpAsync(LoadRunResult result, List<ClientRun> clients, ITimedTelescopeSession? control, (bool Tracking, bool Known) startTracking, IReadOnlyList<ITimedTelescopeSession> extraControls)
    {
        if (control is not null)
        {
            try
            {
                if (clients.Any(c => c.Spec.DrivesMotion))
                {
                    if (await control.RunAsync(t => t.Slewing, options.CallTimeout))
                    {
                        await control.RunAsync(t => t.AbortSlew(), options.CallTimeout);
                        result.Notes.Add("A slew was still under way at the end: it was aborted.");
                    }
                    if (startTracking.Known && await control.RunAsync(t => t.Tracking, options.CallTimeout) != startTracking.Tracking)
                    {
                        await control.RunAsync(t => t.Tracking = startTracking.Tracking, options.CallTimeout);
                        result.Notes.Add($"Tracking was put back {(startTracking.Tracking ? "on" : "off")}.");
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result.Notes.Add($"The mount couldn't be put back as it was: {AscomError.Describe(ex)}. Check it.");
            }
        }
        foreach (var client in clients.Where(c => c.TurnedTrackingOn))
        {
            try { await client.Session.RunAsync(t => t.Tracking = false, options.CallTimeout); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result.Notes.Add($"Tracking couldn't be turned back off after {client.Spec.Name} {client.Instance + 1}: {AscomError.Describe(ex)}. Check the mount.");
            }
        }
        foreach (var session in clients.Select(c => c.Session).Concat(control is null ? [] : [control]).Concat(extraControls))
        {
            try { await session.ReleaseAsync(TimeSpan.FromSeconds(30)); }
            catch (Exception ex) { result.Notes.Add($"A client couldn't be released: {AscomError.Describe(ex)}."); }
        }
    }

    private void Collect(LoadRunResult result, List<ClientRun> clients)
    {
        var errors = new Dictionary<(string, string), (long Count, string First)>();
        foreach (var c in clients)
        {
            foreach (var (member, stats) in c.Stats)
            {
                if (!result.Members.TryGetValue(member, out var all)) result.Members[member] = all = new LoadMemberStats { Member = member };
                all.Add(stats);
            }
            foreach (var (key, value) in c.ErrorKinds)
                errors[key] = errors.TryGetValue(key, out var seen) ? (seen.Count + value.Count, seen.First) : value;
            foreach (var (member, example) in c.RefusalExamples) result.RefusalExamples.TryAdd(member, example);
            foreach (var (axis, pulses) in c.Pulses)
            {
                if (!result.Pulses.TryGetValue(axis, out var all)) result.Pulses[axis] = all = new LoadPulseStats { Axis = axis };
                all.Pulses += pulses.Pulses;
                all.Error.Add(pulses.Error);
            }
            result.PulseCalls.AddRange(c.PulseCalls);
            c.CloseOutage();
            result.Outages.AddRange(c.Outages);
            result.MissedTicks[c.Spec.Name] = result.MissedTicks.GetValueOrDefault(c.Spec.Name) + c.Missed;
            result.HungByClient[c.Spec.Name] = result.HungByClient.GetValueOrDefault(c.Spec.Name) + c.Hung;
            result.HarnessLate.Add(c.HarnessLate);
            result.Actions += c.Actions;
            result.LateActions += c.LateActions;
            result.Notes.AddRange(c.Notes);
            if (c.Failure is { } failure) result.Notes.Add($"Client {c.Spec.Name} {c.Instance + 1} stopped: {AscomError.Describe(failure)}.");
        }
        result.ErrorKinds.AddRange(errors.OrderBy(e => e.Key.Item1).ThenBy(e => e.Key.Item2)
            .Select(e => new LoadErrorKind(e.Key.Item1, e.Key.Item2, e.Value.Count, e.Value.First)));
        result.Notes.Sort(StringComparer.Ordinal);
        if (result.Actions > 0 && result.LateActions >= Math.Max(1, (long)Math.Ceiling(result.Actions * OverloadShare)))
        {
            result.HarnessOverloaded = true;
            result.OverloadReason = $"{result.LateActions} of {result.Actions} calls began more than {HarnessLateMs:0} ms after they were due " +
                                    $"while the client was free (the worst {result.HarnessLate.MaxMs:0.#} ms): the harness's own timing fell behind, so these figures can't be blamed on the server.";
        }
    }

    // ---------- One client ----------

    private sealed class ClientRun(LoadClient spec, int instance, int of, ITimedTelescopeSession session)
    {
        public LoadClient Spec { get; } = spec;
        public int Instance { get; } = instance;
        public int Of { get; } = of;
        public ITimedTelescopeSession Session { get; } = session;
        public Dictionary<string, LoadMemberStats> Stats { get; } = new(StringComparer.Ordinal);
        public Dictionary<(string, string), (long Count, string First)> ErrorKinds { get; } = [];
        public Dictionary<string, string> RefusalExamples { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, LoadPulseStats> Pulses { get; } = new(StringComparer.Ordinal);
        public List<PulseCall> PulseCalls { get; } = [];
        public LoadHistogram HarnessLate { get; } = new();
        public List<string> Notes { get; } = [];
        public long Missed, Hung, Actions, LateActions, Errors;
        public Exception? Failure;
        public long PreviousEnd; // when this client's last action finished (Stopwatch ticks)
        public long StartTicks; // when the run began
        public bool PulseOnRa = true;
        public bool TurnedTrackingOn; // the run turned tracking on for this client's mount, so it puts it back off
        public List<LoadOutage> Outages { get; } = [];
        private double? _failingSince;

        /// <summary>Notes a call's outcome: a failure after good calls begins an outage, the next good call ends it.</summary>
        public void Track(bool succeeded, double seconds)
        {
            if (!succeeded) _failingSince ??= seconds;
            else if (_failingSince is { } since)
            {
                Outages.Add(new LoadOutage($"{Spec.Name} {Instance + 1}", since, seconds));
                _failingSince = null;
            }
        }

        public void CloseOutage()
        {
            if (_failingSince is { } since) Outages.Add(new LoadOutage($"{Spec.Name} {Instance + 1}", since, null));
            _failingSince = null;
        }
        public bool RaPositive = true, DecPositive = true;
    }

    /// <summary>One thing a client does on a period: its next time is absolute, so the schedule doesn't drift.</summary>
    private sealed class Timeline(string name, long period, long first, Action<long> act)
    {
        public string Name { get; } = name;
        public long Period { get; } = period;
        public long Due { get; set; } = first;
        public Action<long> Act { get; } = act;
    }

    private static long Ticks(TimeSpan span) => (long)(span.TotalSeconds * Stopwatch.Frequency);
    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    private void RunClient(ClientRun c, long start, long end, TimeSpan length, CancellationToken token, CsvSink? csv)
    {
        c.StartTicks = start;
        var random = new Random(options.Seed * 7919 + c.Instance * 104729 + scenario.Clients.IndexOf(c.Spec));
        var lines = new List<Timeline>();
        var offset = c.Of > 1 ? 1.0 * c.Instance / c.Of : 0; // clients of one kind don't all fire on the same tick

        if (c.Spec.Read.Length > 0 && c.Spec.Hz is > 0)
        {
            var period = Ticks(TimeSpan.FromSeconds(1 / c.Spec.Hz.Value));
            lines.Add(new Timeline("read", period, start + (long)(period * offset), due =>
            {
                foreach (var member in c.Spec.Read)
                    Call(c, member, GetterOf(member), due, csv, token);
            }));
        }
        if (c.Spec.Pulse is { } pulse)
        {
            var period = Ticks(pulse.Every.Value);
            lines.Add(new Timeline("pulse", period, start + period + (long)(period * offset), due => Pulse(c, pulse, random, due, csv, token)));
        }
        if (c.Spec.Slew is { } slew)
        {
            var period = Ticks(slew.Every.Value);
            lines.Add(new Timeline("slew", period, start + period + (long)(period * offset), due => Slew(c, random, due, csv, token)));
        }
        // Events for this kind of client, in time order.
        var events = scenario.Events.Where(e => string.Equals(e.Client, c.Spec.Name, StringComparison.OrdinalIgnoreCase) && e.Do != "prompt")
            .OrderBy(e => e.At.Value).ToList();
        var nextEvent = 0;

        while (!token.IsCancellationRequested)
        {
            var line = lines.OrderBy(l => l.Due).FirstOrDefault();
            var eventDue = nextEvent < events.Count ? start + Ticks(events[nextEvent].At.Value) : long.MaxValue;
            var due = Math.Min(line?.Due ?? long.MaxValue, eventDue);
            if (due >= end) break;
            if (!WaitUntil(due, token)) break;
            AfterWake?.Invoke();
            if (eventDue <= (line?.Due ?? long.MaxValue))
            {
                RunEvent(c, events[nextEvent++], eventDue, csv, token);
                continue;
            }
            line!.Act(line.Due);
            // The next time is absolute, so the schedule doesn't drift. A call that overran makes the next ones late, and that lateness
            // is measured (from when each was due, not from when it began). Only a backlog of more than MaxBacklogPeriods is given up on:
            // those ticks are skipped and counted, not bunched up after the call.
            line.Due += line.Period;
            var now = Stopwatch.GetTimestamp();
            while (now - line.Due > MaxBacklogPeriods * line.Period) { line.Due += line.Period; c.Missed++; }
        }
    }

    /// <summary>Waits until a Stopwatch time. False if cancelled first.</summary>
    private static bool WaitUntil(long due, CancellationToken token)
    {
        while (true)
        {
            if (token.IsCancellationRequested) return false;
            var remaining = Ms(due - Stopwatch.GetTimestamp());
            if (remaining <= 0) return true;
            // Sleep to within the timer's tick (1 ms while the run holds it), then spin the rest.
            if (remaining > 2.5) token.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(remaining - 1.5));
            else Thread.SpinWait(20);
        }
    }

    // ---------- Timed calls ----------

    private static readonly ConcurrentDictionary<string, Func<ITelescopeV4, object?>> Getters = new(StringComparer.OrdinalIgnoreCase);

    private static Func<ITelescopeV4, object?> GetterOf(string member) => Getters.GetOrAdd(member, name =>
    {
        var property = typeof(ITelescopeV4).GetProperties().Concat(typeof(ITelescopeV4).GetInterfaces().SelectMany(i => i.GetProperties()))
            .First(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) && p.CanRead);
        var arg = Expression.Parameter(typeof(ITelescopeV4));
        var read = Expression.Property(Expression.Convert(arg, property.DeclaringType!), property);
        return Expression.Lambda<Func<ITelescopeV4, object?>>(Expression.Convert(read, typeof(object)), arg).Compile();
    });

    /// <summary>
    /// Times one call from inside, and records it: the service time, and the delay from when it was due (the client beginning late,
    /// plus any wait behind a call of its own still going). If the client was free and on time to begin before this was due, any
    /// lateness is the harness's.
    /// </summary>
    private TimedCall<T> Call<T>(ClientRun c, string member, Func<ITelescopeV4, T> call, long due, CsvSink? csv, CancellationToken token, bool record = true)
    {
        var begin = Stopwatch.GetTimestamp();
        var previousEnd = c.PreviousEnd;
        var timed = c.Session.TimeAsync(call, options.CallTimeout).GetAwaiter().GetResult();
        c.PreviousEnd = Stopwatch.GetTimestamp();
        c.Track(timed.Succeeded || IsRefusal(member, timed), Ms(begin - c.StartTicks) / 1000); // a refused pulse is an answer, not an outage
        if (!record)
        {
            if (!timed.Succeeded) NoteError(c, member, timed);
            return timed;
        }
        var late = Ms(begin - due);
        var delay = Math.Max(0, late) + timed.QueueWait.TotalMilliseconds;
        // Free and on time: the client's last call had finished before this was due, so lateness is the harness's.
        var harnessLate = previousEnd <= due ? Math.Max(0, late) : 0;
        if (!c.Stats.TryGetValue(member, out var stats)) c.Stats[member] = stats = new LoadMemberStats { Member = member };
        stats.Calls++;
        // A refused pulse comes back at once and isn't a pulse start: it is counted, not timed with the pulses that were made.
        if (!IsRefusal(member, timed))
        {
            stats.Service.Add(timed.Service.TotalMilliseconds);
            stats.Delay.Add(delay);
        }
        c.Actions++;
        c.HarnessLate.Add(harnessLate);
        if (harnessLate > HarnessLateMs) c.LateActions++;
        if (!timed.Succeeded) NoteError(c, member, timed);
        csv?.Row(Ms(due - c.StartTicks), c.Spec.Name, c.Instance + 1, member, Ms(begin - c.StartTicks), delay, harnessLate,
            timed.Service.TotalMilliseconds, timed.QueueWait.TotalMilliseconds, timed.Succeeded ? "" : timed.Error!.GetType().Name);
        return timed;
    }

    /// <summary>ASCOM lets PulseGuide refuse with InvalidOperationException when the pulse can't be effected: the mount is slewing or not tracking, or a pulse is already running.</summary>
    private static bool IsRefusal<T>(string member, TimedCall<T> timed)
        => member == "PulseGuide" && !timed.Succeeded && !timed.TimedOut && AscomError.Classify(timed.Error).Kind == AscomErrorKind.InvalidOperation;

    private void NoteError<T>(ClientRun c, string member, TimedCall<T> timed)
    {
        if (!c.Stats.TryGetValue(member, out var stats)) c.Stats[member] = stats = new LoadMemberStats { Member = member };
        var error = AscomError.Unwrap(timed.Error!) ?? timed.Error!;
        // ASCOM lets PulseGuide refuse with InvalidOperationException when the pulse can't be effected: the mount is slewing or not tracking, or a pulse is already running. That is an answer, not a failure.
        if (IsRefusal(member, timed))
        {
            stats.Refused++;
            c.RefusalExamples.TryAdd(member, error.Message);
            return;
        }
        stats.Errors++;
        c.Errors++;
        var kind = timed.TimedOut ? "Hung" : error.GetType().Name;
        if (timed.TimedOut) { stats.Hung++; c.Hung++; }
        var key = (member, kind);
        c.ErrorKinds[key] = c.ErrorKinds.TryGetValue(key, out var seen) ? (seen.Count + 1, seen.First) : (1, error.Message);
    }

    // ---------- What clients do ----------

    private void Pulse(ClientRun c, LoadPulse pulse, Random random, long due, CsvSink? csv, CancellationToken token)
    {
        var onRa = pulse.Axes switch { "ra" => true, "dec" => false, _ => c.PulseOnRa };
        if (pulse.Axes == "both") c.PulseOnRa = !c.PulseOnRa;
        GuideDirection direction;
        if (onRa) { direction = c.RaPositive ? GuideDirection.East : GuideDirection.West; c.RaPositive = !c.RaPositive; }
        else { direction = c.DecPositive ? GuideDirection.North : GuideDirection.South; c.DecPositive = !c.DecPositive; }
        var ms = random.Next(pulse.Ms[0], pulse.Ms[1] + 1);

        var sent = Stopwatch.GetTimestamp();
        c.PulseCalls.Add(new PulseCall(onRa, sent, ms));
        var timed = Call(c, "PulseGuide", t => { t.PulseGuide(direction, ms); return 0; }, due, csv, token);
        if (!timed.Succeeded) return;
        // Watch IsPulseGuiding every 10 ms to time the pulse as this client sees it (the call may return at once, or only at the end).
        var deadline = sent + Ticks(TimeSpan.FromMilliseconds(ms) + TimeSpan.FromSeconds(3));
        var next = Stopwatch.GetTimestamp();
        while (!token.IsCancellationRequested)
        {
            var poll = Call(c, "IsPulseGuiding", t => t.IsPulseGuiding, next, csv, token, record: false);
            var now = Stopwatch.GetTimestamp();
            if (poll.Succeeded && !poll.Value) { Observed(c, onRa ? "RA" : "Dec", ms, Ms(now - sent)); return; }
            if (!poll.Succeeded || now > deadline) return;
            next += Ticks(PulsePoll);
            if (!WaitUntil(next, token)) return;
        }
    }

    private static void Observed(ClientRun c, string axis, int requestedMs, double observedMs)
    {
        if (!c.Pulses.TryGetValue(axis, out var stats)) c.Pulses[axis] = stats = new LoadPulseStats { Axis = axis };
        stats.Pulses++;
        stats.Error.Add(Math.Abs(observedMs - requestedMs));
    }

    private void Slew(ClientRun c, Random random, long due, CsvSink? csv, CancellationToken token)
    {
        // Anywhere the mount's limits allow: within three hours of the meridian, and a declination well inside the sky.
        var sidereal = c.Session.TimeAsync(t => t.SiderealTime, options.CallTimeout).GetAwaiter().GetResult();
        var latitude = c.Session.TimeAsync(t => t.SiteLatitude, options.CallTimeout).GetAwaiter().GetResult();
        // The client was busy with these reads: time the server took over them isn't the harness beginning late.
        c.PreviousEnd = Stopwatch.GetTimestamp();
        if (!sidereal.Succeeded) { NoteError(c, "SiderealTime", sidereal); return; }
        if (!latitude.Succeeded) { NoteError(c, "SiteLatitude", latitude); return; }
        var ra = ((sidereal.Value + (random.NextDouble() * 6 - 3)) % 24 + 24) % 24;
        var dec = Math.Clamp(latitude.Value + (random.NextDouble() * 60 - 30), -80, 80);
        var sent = Stopwatch.GetTimestamp();
        var timed = Call(c, "SlewToCoordinatesAsync", t => { t.SlewToCoordinatesAsync(ra, dec); return 0; }, due, csv, token);
        if (!timed.Succeeded) return;
        var next = Stopwatch.GetTimestamp();
        var deadline = sent + Ticks(SlewTimeout);
        while (!token.IsCancellationRequested)
        {
            var poll = Call(c, "Slewing", t => t.Slewing, next, csv, token, record: false);
            if (poll.Succeeded && !poll.Value) return;
            if (!poll.Succeeded || Stopwatch.GetTimestamp() > deadline) return;
            next += Ticks(TimeSpan.FromMilliseconds(100));
            if (!WaitUntil(next, token)) return;
        }
    }

    private void RunEvent(ClientRun c, LoadEvent e, long due, CsvSink? csv, CancellationToken token)
    {
        switch (e.Do)
        {
            case "reconnect":
                {
                    var begin = Stopwatch.GetTimestamp();
                    try
                    {
                        c.Session.DisconnectClientAsync(options.CallTimeout).GetAwaiter().GetResult();
                        c.Session.ConnectClientAsync(options.CallTimeout).GetAwaiter().GetResult();
                        c.Notes.Add($"{c.Spec.Name} {c.Instance + 1} reconnected at {e.At} ({Ms(Stopwatch.GetTimestamp() - begin):0.#} ms).");
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        c.Notes.Add($"{c.Spec.Name} {c.Instance + 1} couldn't reconnect at {e.At}: {AscomError.Describe(ex)}.");
                    }
                    break;
                }
            case "sync":
                {
                    var position = c.Session.TimeAsync(t => (t.RightAscension, t.Declination), options.CallTimeout).GetAwaiter().GetResult();
                    c.PreviousEnd = Stopwatch.GetTimestamp(); // the read was the server's time, not the harness beginning late
                    if (!position.Succeeded) { NoteError(c, "RightAscension", position); break; }
                    Call(c, "SyncToCoordinates", t => { t.SyncToCoordinates(position.Value.RightAscension, position.Value.Declination); return 0; }, due, csv, token);
                    break;
                }
            case "ratechange":
                {
                    // A small offset on and off again: what a client changing the rate looks like to the server.
                    var rate = Call(c, "RightAscensionRate", t => t.RightAscensionRate, due, csv, token, record: false);
                    if (!rate.Succeeded) { NoteError(c, "RightAscensionRate", rate); break; }
                    Call(c, "RightAscensionRate", t => { t.RightAscensionRate = rate.Value + 0.01; return 0; }, due, csv, token);
                    Call(c, "RightAscensionRate", t => { t.RightAscensionRate = rate.Value; return 0; }, Stopwatch.GetTimestamp(), csv, token);
                    break;
                }
            case "drop" or "stall":
                {
                    if (c.Session is not ILoadFaultInjector injector)
                    {
                        c.Notes.Add($"{c.Spec.Name} {c.Instance + 1}: {e.Do} at {e.At} isn't possible over {c.Session.Transport}, so it was skipped.");
                        break;
                    }
                    try
                    {
                        if (e.Do == "drop") injector.DropAsync().GetAwaiter().GetResult();
                        else injector.StallAsync(TimeSpan.FromSeconds(60)).GetAwaiter().GetResult();
                        c.Notes.Add($"{c.Spec.Name} {c.Instance + 1}: {e.Do} at {e.At}.");
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        c.Notes.Add($"{c.Spec.Name} {c.Instance + 1}: {e.Do} at {e.At} failed: {AscomError.Describe(ex)}.");
                    }
                    break;
                }
        }
    }

    // ---------- CSV ----------

    /// <summary>Every call as a CSV row, written by one task so no client waits for the disk.</summary>
    private sealed class CsvSink
    {
        private readonly Channel<string> _rows = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
        private readonly Task _writer;
        private long _count;

        /// <summary>What stopped the file being written, if anything did. The run's measurements don't depend on it.</summary>
        public Exception? Error { get; private set; }

        public CsvSink(string path)
        {
            if (Path.GetDirectoryName(Path.GetFullPath(path)) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
            // Opened here, so a folder that can't be written is found before the run and not after it.
            var file = new StreamWriter(path, false, new UTF8Encoding(true), 1 << 16);
            _writer = Task.Run(async () =>
            {
                try
                {
                    await using (file)
                    {
                        await file.WriteLineAsync("due_ms,client,instance,member,start_ms,delay_ms,harness_late_ms,service_ms,queue_wait_ms,error");
                        await foreach (var row in _rows.Reader.ReadAllAsync()) await file.WriteLineAsync(row);
                    }
                }
                catch (Exception ex)
                {
                    Error = ex;
                    // Keep taking rows so they don't pile up for the rest of the run.
                    await foreach (var _ in _rows.Reader.ReadAllAsync()) { }
                }
            });
        }

        public void Row(double dueMs, string client, int instance, string member, double startMs, double delayMs, double harnessLateMs,
            double serviceMs, double queueMs, string error)
        {
            string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
            Interlocked.Increment(ref _count);
            _rows.Writer.TryWrite($"{F(dueMs)},{client},{instance},{member},{F(startMs)},{F(delayMs)},{F(harnessLateMs)},{F(serviceMs)},{F(queueMs)},{error}");
        }

        public async Task<long> CloseAsync()
        {
            _rows.Writer.TryComplete();
            try { await _writer; }
            catch (Exception ex) { Error ??= ex; }
            return Interlocked.Read(ref _count);
        }
    }

    // ---------- The Windows timer ----------

    /// <summary>Holds the system timer at 1 ms for the run, so a wait ends when it should, not at the next 15 ms tick.</summary>
    internal sealed class HighResolutionTimer : IDisposable
    {
        private readonly bool _held;

        public HighResolutionTimer()
        {
            if (!OperatingSystem.IsWindows()) return;
            try { _held = timeBeginPeriod(1) == 0; }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        public void Dispose()
        {
            if (_held) timeEndPeriod(1);
        }

        [DllImport("winmm.dll")]
        private static extern uint timeBeginPeriod(uint period);

        [DllImport("winmm.dll")]
        private static extern uint timeEndPeriod(uint period);
    }
}
