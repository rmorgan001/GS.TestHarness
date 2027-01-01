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
using System.Text;
using System.Text.Json;

namespace GS.MountEmulator;

/// <summary>How the emulator behaves on the wire.</summary>
public sealed record EmulatorOptions
{
    /// <summary>The time a reply takes before the wire time (a controller's own work): between these, with jitter.</summary>
    public double DelayMinMs { get; init; } = 1;
    public double DelayMaxMs { get; init; } = 2;
    public int Baud { get; init; } = 115_200;
    public int Seed { get; init; } = 1;
}

/// <summary>
/// The emulator: a link, the mount behind it, a reply timing model, faults that can be set off on cue, and a control pipe the harness uses to
/// do so and to read the ground truth (every pulse as the mount saw it).
/// </summary>
public sealed class EmulatorHost : IAsyncDisposable
{
    private readonly IEmulatorLink _link;
    private readonly EmulatorOptions _options;
    private readonly Random _random;
    private readonly object _gate = new();
    private long _silentUntil;
    private int _slowNextMs;
    private bool _corruptNext, _unplugged;
    private readonly List<string> _faults = [];
    private CancellationTokenSource? _pipeStop;
    private readonly TaskCompletionSource _quit = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public EmulatorHost(IEmulatorLink link, SkyWatcherModel model, EmulatorOptions? options = null)
    {
        _link = link;
        Model = model;
        _options = options ?? new EmulatorOptions();
        _random = new Random(_options.Seed);
    }

    public SkyWatcherModel Model { get; }

    /// <summary>Completes when the harness asked it to quit.</summary>
    public Task Quit => _quit.Task;

    public void Start() => _link.Start(OnCommandAsync);

    // ---- Faults on cue -------------------------------------------------------------------------------------

    /// <summary>One of: <c>slow</c> (the next query is answered after <paramref name="ms"/>), <c>silence</c> (no replies for <paramref name="ms"/>), <c>corrupt</c> (the next reply is garbled), <c>unplug</c> (the link goes away for good).</summary>
    public string Fault(string kind, int ms)
    {
        lock (_gate)
        {
            switch (kind)
            {
                case "slow": _slowNextMs = Math.Max(1, ms); break;
                case "silence": _silentUntil = Stopwatch.GetTimestamp() + (long)(Math.Max(1, ms) / 1000.0 * Stopwatch.Frequency); break;
                case "corrupt": _corruptNext = true; break;
                case "unplug": _unplugged = true; _link.Unplug(); break;
                default: return $"error unknown fault {kind}";
            }
            _faults.Add($"{kind}{(ms > 0 ? " " + ms + " ms" : "")} at {(Stopwatch.GetTimestamp() - Model.StartTicks) * 1000.0 / Stopwatch.Frequency:0} ms");
            return "ok";
        }
    }

    private async Task OnCommandAsync(string command, long arrival, Func<string, Task> reply)
    {
        bool silent, corrupt;
        int slow;
        lock (_gate)
        {
            if (_unplugged) return;
            silent = Stopwatch.GetTimestamp() < _silentUntil;
            corrupt = _corruptNext;
            slow = SkyWatcherModel.IsQuery(command) ? _slowNextMs : 0;
            if (slow > 0) _slowNextMs = 0;
            if (corrupt && !silent) _corruptNext = false;
        }
        // The mount takes the command whether or not the reply gets back.
        var text = Model.Handle(command, arrival);
        if (text is null || silent) return;
        if (corrupt) text = "=" + new string('G', Math.Max(2, text.Length - 1));
        var wire = (command.Length + 1 + text.Length + 1) * 10.0 / _options.Baud * 1000;
        double jitter;
        lock (_gate) jitter = _options.DelayMinMs + _random.NextDouble() * Math.Max(0, _options.DelayMaxMs - _options.DelayMinMs);
        await PreciseDelayAsync(slow > 0 ? slow : jitter + wire, arrival);
        try { await reply(text + "\r"); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or System.Net.Sockets.SocketException) { }
    }

    /// <summary>Waits until <paramref name="ms"/> after <paramref name="from"/>: a sleep for most of it, then a spin, so a 1 ms delay is about 1 ms.</summary>
    private static async Task PreciseDelayAsync(double ms, long from)
    {
        var deadline = from + (long)(ms / 1000.0 * Stopwatch.Frequency);
        var rest = (deadline - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency;
        if (rest > 3) await Task.Delay(TimeSpan.FromMilliseconds(rest - 2));
        while (Stopwatch.GetTimestamp() < deadline) Thread.SpinWait(20);
    }

    // ---- Ground truth ---------------------------------------------------------------------------------------

    public string ReportJson()
    {
        // Copied under the model's own lock: the link goes on counting commands while the report is made.
        var counts = Model.CountsSnapshot();
        lock (_gate)
        {
            var report = new
            {
                ticksPerSecond = Stopwatch.Frequency,
                startTicks = Model.StartTicks,
                firmware = $"{Model.Spec.FirmwareMajor}.{Model.Spec.FirmwareMinor:D2}",
                link = _link.Describe,
                commands = counts.Values.Sum(),
                byCommand = counts.ToDictionary(c => c.Key.ToString(), c => c.Value),
                faults = _faults,
                pulses = Model.Pulses.Pulses.Select(p => new { axis = p.Axis, startTicks = p.StartTicks, endTicks = p.EndTicks, lengthMs = p.LengthMs, rate = p.Rate })
            };
            return JsonSerializer.Serialize(report, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        }
    }

    // ---- The control pipe -----------------------------------------------------------------------------------

    /// <summary>Listens on a named pipe for the harness's lines: <c>ping</c>, <c>fault &lt;kind&gt; [ms]</c>, <c>report</c>, <c>quit</c>. One answer line each.</summary>
    public void ListenOnPipe(string name)
    {
        _pipeStop = new CancellationTokenSource();
        var token = _pipeStop.Token;
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await pipe.WaitForConnectionAsync(token);
                    using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                    await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
                    while (await reader.ReadLineAsync(token) is { } line)
                    {
                        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        string answer;
                        // Every line gets an answer: a failure here must not end the listener and leave the harness waiting.
                        try
                        {
                            answer = parts switch
                            {
                                ["ping"] => "ok",
                                ["fault", var kind] => Fault(kind, 0),
                                ["fault", var kind, var ms] when int.TryParse(ms, out var n) => Fault(kind, n),
                                ["report"] => ReportJson(),
                                ["quit"] => "ok",
                                _ => "error unknown command"
                            };
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            answer = "error " + ex.Message.ReplaceLineEndings(" ");
                        }
                        await writer.WriteLineAsync(answer);
                        if (parts is ["quit"]) { _quit.TrySetResult(); return; }
                    }
                }
                catch (OperationCanceledException) { return; }
                catch (IOException) { /* the harness went away: wait for the next */ }
            }
        }, token);
    }

    public async ValueTask DisposeAsync()
    {
        _pipeStop?.Cancel();
        await _link.DisposeAsync();
    }
}
