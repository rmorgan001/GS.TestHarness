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

using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GS.TestHarness.Engine;

/// <summary>Something the Load engine can ask to fail on cue: the mount emulator's faults (a slow reply, silence, a garbled reply, an unplugged lead).</summary>
public interface IEmulatorFaults
{
    Task FaultAsync(string kind, int ms);
}

/// <summary>A pulse the harness asked for: which axis, when the call was made (clock ticks, the same clock as the emulator's) and how long.</summary>
public readonly record struct PulseCall(bool Ra, long Ticks, int Ms);

/// <summary>One emulator to run: where the server connects, and where the emulator listens.</summary>
public sealed partial record EmulatorSpec(string? ServerPort, string? EmulatorPort, int? UdpPort)
{
    public const int DefaultUdpPort = 11880;

    /// <summary>
    /// <c>COM21:COM22</c> (a virtual serial pair: the server connects to COM21 and the emulator answers on COM22) or <c>udp</c> / <c>udp:11880</c>
    /// (Wi-Fi mounts' UDP port). Or why it can't be used.
    /// </summary>
    public static (EmulatorSpec? Spec, string? Problem) Parse(string text)
    {
        text = text.Trim();
        if (text.Equals("udp", StringComparison.OrdinalIgnoreCase)) return (new(null, null, DefaultUdpPort), null);
        if (Regex.Match(text, @"^udp:([0-9]{1,5})$", RegexOptions.IgnoreCase) is { Success: true } u
            && int.TryParse(u.Groups[1].Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var port) && port is > 0 and <= 65535)
            return (new(null, null, port), null);
        if (Pair().Match(text) is { Success: true } m && !m.Groups[1].Value.Equals(m.Groups[2].Value, StringComparison.OrdinalIgnoreCase))
            return (new(m.Groups[1].Value.ToUpperInvariant(), m.Groups[2].Value.ToUpperInvariant(), null), null);
        return (null, $"\"{text}\" isn't an emulator link: give a virtual serial pair such as COM21:COM22 (the server uses the first, the emulator the second) or udp[:port].");
    }

    [GeneratedRegex(@"^(COM[0-9]{1,3}):(COM[0-9]{1,3})$", RegexOptions.IgnoreCase)]
    private static partial Regex Pair();

    public string Describe => UdpPort is { } p ? $"UDP {p}" : $"{ServerPort} (server) to {EmulatorPort} (emulator)";
}

/// <summary>The emulator's process, and its control pipe.</summary>
public sealed class EmulatorInstance : IAsyncDisposable
{
    private readonly Process _process;
    private readonly NamedPipeClientStream _pipe;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    private readonly SemaphoreSlim _one = new(1, 1);
    private bool _outOfStep; // read and written only while holding _one

    private EmulatorInstance(EmulatorSpec spec, Process process, NamedPipeClientStream pipe)
    {
        Spec = spec;
        _process = process;
        _pipe = pipe;
        _reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        _writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
    }

    public EmulatorSpec Spec { get; }

    /// <summary>Starts the emulator and waits until it is listening. Throws with its own reason if it can't (no virtual serial port, a port in use).</summary>
    public static async Task<EmulatorInstance> StartAsync(EmulatorSpec spec, CancellationToken token)
    {
        var pipeName = "gs-emulator-" + Guid.NewGuid().ToString("N");
        var args = new List<string>(spec.UdpPort is { } udp ? ["--udp", udp.ToString()] : ["--serial", spec.EmulatorPort!]);
        args.AddRange(["--pipe", pipeName, "--parent", Environment.ProcessId.ToString()]);
        var info = EmulatorSet.Launcher(args);
        info.RedirectStandardInput = info.RedirectStandardOutput = info.RedirectStandardError = true;
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        var process = Process.Start(info) ?? throw new InvalidOperationException("The mount emulator couldn't be started.");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            string? line;
            try { line = await process.StandardOutput.ReadLineAsync(timeout.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new InvalidOperationException("The mount emulator didn't start in time."); }
            if (line is null || !line.StartsWith("ready", StringComparison.Ordinal))
            {
                string why;
                if (line?.StartsWith("failed:", StringComparison.Ordinal) == true) why = line[7..].Trim();
                else
                {
                    // The error text ends only when the emulator does, so the start's own time limit covers this read too.
                    try { why = (await process.StandardError.ReadToEndAsync(timeout.Token)).Trim(); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { why = line is null ? "it didn't say why" : $"it said \"{line}\" and didn't go on"; }
                }
                throw new InvalidOperationException($"The mount emulator on {spec.Describe} couldn't start: {(why.Length == 0 ? "it ended at once" : why)}");
            }
            var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(5000, token);
            return new EmulatorInstance(spec, process, pipe);
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            process.Dispose();
            throw;
        }
    }

    public async Task<string> SendAsync(string line)
    {
        await _one.WaitAsync();
        try
        {
            // A reply that came too late is still in the pipe: the next command would read it as its own, and every one after would be one behind.
            if (_outOfStep) throw new OperationCanceledException("The emulator's control pipe is out of step: an earlier reply didn't come in time.");
            await _writer.WriteLineAsync(line);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { return await _reader.ReadLineAsync(timeout.Token) ?? ""; }
            catch (OperationCanceledException)
            {
                _outOfStep = true;
                throw;
            }
        }
        finally { _one.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        try { await SendAsync("quit"); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) { }
        try
        {
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _process.WaitForExitAsync(wait.Token);
        }
        catch (OperationCanceledException)
        {
            try { _process.Kill(true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        _pipe.Dispose();
        _process.Dispose();
    }
}

/// <summary>The emulators of a run (one per GS.Mounts slot): started before the clients, faulted on cue, asked for the ground truth at the end.</summary>
public sealed class EmulatorSet : IEmulatorFaults, IAsyncDisposable
{
    /// <summary>How the emulator is started: its own program beside the harness (in <c>Emulator</c>, or in the harness's folder), else <c>dotnet</c> and its assembly. The harness's tests replace it.</summary>
    internal static Func<IReadOnlyList<string>, ProcessStartInfo> Launcher { get; set; } = DefaultLauncher;

    private static ProcessStartInfo DefaultLauncher(IReadOnlyList<string> args)
    {
        var here = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? AppContext.BaseDirectory;
        var exeName = OperatingSystem.IsWindows() ? "GS.MountEmulator.exe" : "GS.MountEmulator";
        var sub = Path.Combine(here, "Emulator", exeName);
        var beside = Path.Combine(here, exeName);
        var dll = Path.Combine(here, "GS.MountEmulator.dll");
        var info = File.Exists(sub) ? new ProcessStartInfo(sub)
            : File.Exists(beside) ? new ProcessStartInfo(beside)
            : File.Exists(dll) ? new ProcessStartInfo("dotnet") { ArgumentList = { dll } }
            : throw new FileNotFoundException("GS.MountEmulator isn't beside the harness (it ships in the release zip's Emulator folder).");
        foreach (var a in args) info.ArgumentList.Add(a);
        return info;
    }

    private readonly List<EmulatorInstance> _instances = [];

    public IReadOnlyList<EmulatorInstance> Instances => _instances;

    /// <summary>Checks the links, then starts one emulator for each. A virtual serial port that isn't there is said so, with how to get it.</summary>
    public static async Task<EmulatorSet> StartAsync(IReadOnlyList<EmulatorSpec> specs, CancellationToken token)
    {
        var set = new EmulatorSet();
        try
        {
            foreach (var spec in specs)
            {
                if (spec.EmulatorPort is not null && OperatingSystem.IsWindows())
                {
                    var present = SerialPortNames();
                    var missing = new[] { spec.ServerPort!, spec.EmulatorPort }.Where(p => !present.Contains(p, StringComparer.OrdinalIgnoreCase)).ToList();
                    if (missing.Count > 0)
                        throw new InvalidOperationException($"{string.Join(" and ", missing)} {(missing.Count == 1 ? "isn't a serial port" : "aren't serial ports")} on this PC. " +
                            "The emulator needs a virtual serial pair: install com0com (a signed driver, not shipped with the harness) and make a pair, such as COM21 and COM22. The UDP link (--emulator udp) needs nothing extra.");
                }
                set._instances.Add(await EmulatorInstance.StartAsync(spec, token));
            }
        }
        catch
        {
            // The reason the start failed is the one to report, not a failure to end what had started.
            try { await set.DisposeAsync(); } catch (Exception) { }
            throw;
        }
        return set;
    }

    /// <summary>The serial ports Windows lists (a virtual pair from com0com is among them).</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static string[] SerialPortNames()
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM");
        return key is null ? [] : key.GetValueNames().Select(n => key.GetValue(n) as string).OfType<string>().ToArray();
    }

    public async Task FaultAsync(string kind, int ms)
    {
        foreach (var instance in _instances)
            await instance.SendAsync(ms > 0 ? $"fault {kind} {ms}" : $"fault {kind}");
    }

    /// <summary>What every emulator saw, set against the pulses the harness asked for.</summary>
    public async Task<EmulatorFigures> FiguresAsync(IReadOnlyList<PulseCall> calls)
    {
        var notes = new List<string>();
        var seen = new List<(bool Ra, long Start, double Length)>();
        long commands = 0;
        var faults = new List<string>();
        var links = new List<string>();
        long frequency = Stopwatch.Frequency;
        foreach (var instance in _instances)
        {
            try
            {
                using var doc = JsonDocument.Parse(await instance.SendAsync("report"));
                var root = doc.RootElement;
                links.Add(instance.Spec.Describe);
                commands += root.GetProperty("commands").GetInt64();
                frequency = root.GetProperty("ticksPerSecond").GetInt64();
                foreach (var f in root.GetProperty("faults").EnumerateArray()) faults.Add($"{instance.Spec.Describe}: {f.GetString()}");
                foreach (var p in root.GetProperty("pulses").EnumerateArray())
                    seen.Add((p.GetProperty("axis").GetString() == "ra", p.GetProperty("startTicks").GetInt64(), p.GetProperty("lengthMs").GetDouble()));
            }
            catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException or OperationCanceledException)
            {
                notes.Add($"The emulator on {instance.Spec.Describe} couldn't be read: {ex.Message}");
            }
        }
        return EmulatorFigures.Build(links, commands, faults, seen, calls, frequency, notes);
    }

    public async ValueTask DisposeAsync()
    {
        // One emulator that can't be ended mustn't leave the others running, holding their ports.
        Exception? first = null;
        foreach (var instance in _instances)
        {
            try { await instance.DisposeAsync(); }
            catch (Exception ex) { first ??= ex; }
        }
        _instances.Clear();
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }
}

/// <summary>What the emulator saw, from the mount's end of the link: independent of the server's own figures.</summary>
public sealed record EmulatorFigures
{
    public List<string> Links { get; init; } = [];
    public long Commands { get; init; }

    /// <summary>Pulses the emulator saw, and how many it could match to a pulse the harness asked for.</summary>
    public int Pulses { get; init; }
    public int Matched { get; init; }

    /// <summary>Pulse length as the mount saw it, less the length asked for (absolute, ms).</summary>
    public double LengthErrorP95 { get; init; }
    public double LengthErrorMax { get; init; }

    /// <summary>From the harness's PulseGuide call to the command that started the pulse at the mount (ms).</summary>
    public double StartDelayP50 { get; init; }
    public double StartDelayP95 { get; init; }
    public double StartDelayP99 { get; init; }
    public double StartDelayMax { get; init; }

    /// <summary>Pulses the harness asked for that the emulator never saw.</summary>
    public int Unseen { get; init; }
    public List<string> Faults { get; init; } = [];
    public List<string> Notes { get; init; } = [];

    /// <summary>How long after a call the mount's start command can come and still be that call's (the rest are another's).</summary>
    public static readonly TimeSpan MatchWindow = TimeSpan.FromSeconds(2);

    public static EmulatorFigures Build(List<string> links, long commands, List<string> faults, List<(bool Ra, long Start, double Length)> seen,
        IReadOnlyList<PulseCall> calls, long frequency, List<string> notes)
    {
        var error = new LoadHistogram();
        var delay = new LoadHistogram();
        var matched = 0;
        var window = (long)(MatchWindow.TotalSeconds * frequency);
        foreach (var axis in new[] { true, false })
        {
            var queue = new Queue<PulseCall>(calls.Where(c => c.Ra == axis).OrderBy(c => c.Ticks));
            foreach (var pulse in seen.Where(s => s.Ra == axis).OrderBy(s => s.Start))
            {
                while (queue.Count > 0 && queue.Peek().Ticks < pulse.Start - window) queue.Dequeue();
                if (queue.Count == 0 || queue.Peek().Ticks > pulse.Start) continue;
                var call = queue.Dequeue();
                matched++;
                error.Add(Math.Abs(pulse.Length - call.Ms));
                delay.Add((pulse.Start - call.Ticks) * 1000.0 / frequency);
            }
        }
        return new EmulatorFigures
        {
            Links = links, Commands = commands, Pulses = seen.Count, Matched = matched, Faults = faults, Notes = notes,
            LengthErrorP95 = error.Percentile(95), LengthErrorMax = error.MaxMs,
            StartDelayP50 = delay.Percentile(50), StartDelayP95 = delay.Percentile(95), StartDelayP99 = delay.Percentile(99), StartDelayMax = delay.MaxMs,
            Unseen = Math.Max(0, calls.Count - matched)
        };
    }
}
