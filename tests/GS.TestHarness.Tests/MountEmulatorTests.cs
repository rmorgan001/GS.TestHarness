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
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using GS.MountEmulator;
using Xunit;

namespace GS.TestHarness.Tests;

/// <summary>The mount emulator: the Sky-Watcher protocol, believable axes, pulses seen from the commands, timing, and faults on cue.</summary>
public sealed class MountEmulatorTests
{
    private sealed class Clock
    {
        public long Ticks;
        public void Advance(double seconds) => Ticks += (long)(seconds * Stopwatch.Frequency);
        public long At(double seconds) => (long)(seconds * Stopwatch.Frequency);
    }

    private static string Ask(SkyWatcherModel m, Clock clock, string command) => m.Handle(command + "\r", clock.Ticks)!;

    private static SkyWatcherModel Make(Clock clock, MountSpec? spec = null) => new(spec, () => clock.Ticks);

    [Fact]
    public void It_answers_the_start_up_questions_like_a_controller()
    {
        var clock = new Clock();
        var m = Make(clock);
        Assert.Equal("=032723", Ask(m, clock, ":e1"));      // 3.39 on model 0x23
        Assert.Equal("=" + SkyWatcherModel.Hex24(9_024_000), Ask(m, clock, ":a2"));
        Assert.Equal("=" + SkyWatcherModel.Hex24(64_935), Ask(m, clock, ":b1"));
        Assert.Equal("=10", Ask(m, clock, ":g1"));
        Assert.Equal("=100", Ask(m, clock, ":f1"));         // slew, stopped, not initialised
        Assert.Equal("=", Ask(m, clock, ":F1"));
        Assert.EndsWith("1", Ask(m, clock, ":f1"));        // now initialised
        Assert.Equal("=000080", Ask(m, clock, ":j1"));     // at the datum, 0x800000 least significant byte first
        Assert.Equal("!0", Ask(m, clock, ":Y1"));          // not a command it knows
        Assert.Null(m.Handle("garbage", 0));
        Assert.Equal(8, Ask(m, clock, ":X10002").Length - 1);
    }

    [Fact]
    public void Firmware_without_the_advanced_set_refuses_it()
    {
        var clock = new Clock();
        var m = Make(clock, new MountSpec { FirmwareMajor = 2, FirmwareMinor = 16 });
        Assert.False(m.Spec.Advanced);
        Assert.Equal("!0", Ask(m, clock, ":X10001"));
        Assert.Equal("=", Ask(m, clock, ":F1"));
    }

    [Fact]
    public void An_axis_turns_at_the_commanded_rate_and_reports_where_it_is()
    {
        var clock = new Clock();
        var m = Make(clock);
        Ask(m, clock, ":G110");           // slew, low speed, forward
        Ask(m, clock, ":I1" + SkyWatcherModel.Hex24(648));   // 64935 / 648 = 100.2 steps a second
        Ask(m, clock, ":J1");
        clock.Advance(2);
        var steps = m.PositionOf(0);
        Assert.InRange(steps, 195, 206);
        Assert.Equal("=" + SkyWatcherModel.Hex24((long)Math.Round(steps) + 0x800000), Ask(m, clock, ":j1"));
        Assert.StartsWith("=11", Ask(m, clock, ":f1"));   // slewing, running
        Ask(m, clock, ":K1");
        var stopped = m.PositionOf(0);
        clock.Advance(1);
        Assert.Equal(stopped, m.PositionOf(0));
        Assert.False(m.RunningOf(0));
    }

    [Fact]
    public void A_goto_runs_to_its_target_and_stops_there()
    {
        var clock = new Clock();
        var m = Make(clock);
        Ask(m, clock, ":G120");           // goto, low speed, forward
        Ask(m, clock, ":H1" + SkyWatcherModel.Hex24(10_000));
        Ask(m, clock, ":J1");
        Assert.StartsWith("=01", Ask(m, clock, ":f1")); // goto (bit 0 clear), moving
        clock.Advance(1);                  // 40,000 steps a second: there in a quarter of it
        Assert.Equal(10_000, m.PositionOf(0));
        Assert.False(m.RunningOf(0));
    }

    [Fact]
    public void The_advanced_set_reads_positions_of_both_axes_and_the_clock_and_takes_a_rate()
    {
        var clock = new Clock();
        var m = Make(clock);
        var perSecond = 100.0;
        var rate = ((long)(perSecond * 1024 * m.Spec.Resolution)).ToString("X16");
        Assert.Equal("=", Ask(m, clock, ":X1" + "02" + rate));
        clock.Advance(1.5);
        var both = Ask(m, clock, ":X10F00000000");
        Assert.Equal(1 + 32, both.Length);
        var axis1 = (int)Convert.ToUInt32(both.Substring(1, 8), 16) / (double)m.Spec.Resolution;
        Assert.InRange(axis1, 148, 152);
        Assert.Equal(0, (int)Convert.ToUInt32(both.Substring(9, 8), 16));
        Assert.InRange(Convert.ToInt64(both[17..], 16), 1_490_000, 1_510_000); // microseconds since it started
        Assert.Equal("=00000001", Ask(m, clock, ":X10001"));  // running
    }

    private static string Rate(double perSecond, int resolution = 16) => ((long)(perSecond * 1024 * resolution)).ToString("X16");

    [Fact]
    public void A_pulse_is_the_time_between_the_command_that_leaves_the_tracking_rate_and_the_one_that_returns_to_it_advanced_set()
    {
        var clock = new Clock();
        var m = Make(clock);
        Ask(m, clock, ":X102" + Rate(100));   // tracking
        clock.Advance(2);
        Ask(m, clock, ":j1");                  // polls change nothing
        Ask(m, clock, ":X102" + Rate(150));   // the pulse starts
        clock.Advance(0.250);
        Ask(m, clock, ":X102" + Rate(100));   // restored
        clock.Advance(1);
        var pulse = Assert.Single(m.Pulses.Pulses);
        Assert.Equal("ra", pulse.Axis);
        Assert.Equal(250, pulse.LengthMs, 0.01);
        Assert.Equal(150, pulse.Rate, 0.01);
        Assert.Equal(clock.At(2), pulse.StartTicks);
    }

    [Fact]
    public void A_pulse_is_seen_through_the_older_sets_stop_and_start_and_on_the_dec_axis_too()
    {
        var clock = new Clock();
        var m = Make(clock);
        void Track(string axis, long period) { Ask(m, clock, ":K" + axis); Ask(m, clock, ":G" + axis + "10"); Ask(m, clock, ":I" + axis + SkyWatcherModel.Hex24(period)); Ask(m, clock, ":J" + axis); }
        Track("2", 648);                       // dec is tracking
        clock.Advance(3);
        var start = clock.Ticks;
        Track("2", 400);                       // the pulse: a stop, then a faster rate
        clock.Advance(0.120);
        Track("2", 648);                       // back
        var pulse = Assert.Single(m.Pulses.Pulses);
        Assert.Equal("dec", pulse.Axis);
        Assert.Equal(120, pulse.LengthMs, 0.01);
        Assert.Equal(start, pulse.StartTicks);
    }

    [Fact]
    public void A_rate_that_lasts_longer_than_a_pulse_is_a_new_tracking_rate_and_a_goto_is_not_a_pulse()
    {
        var clock = new Clock();
        var m = Make(clock);
        Ask(m, clock, ":X102" + Rate(100));
        clock.Advance(1);
        Ask(m, clock, ":X102" + Rate(120));   // a change that is kept
        clock.Advance(PulseTracker.Longest.TotalSeconds + 1);
        Ask(m, clock, ":j1");                  // the next command says the change was the new rate
        Ask(m, clock, ":X102" + Rate(120));
        Ask(m, clock, ":X102" + Rate(100));   // a change away from it, then back: one pulse, from here
        clock.Advance(0.1);
        Ask(m, clock, ":X102" + Rate(120));
        Assert.Single(m.Pulses.Pulses);

        // A goto in between ends the matter for its axis.
        Ask(m, clock, ":X102" + Rate(150));
        Ask(m, clock, ":X104" + "00001000" + new string('0', 16));
        Ask(m, clock, ":X102" + Rate(120));
        Assert.Single(m.Pulses.Pulses);
    }

    // ---- The host: a link, the timing model and the faults -----------------------------------------------

    private static int FreeUdpPort()
    {
        using var probe = new UdpClient(0);
        return ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
    }

    private static async Task<(string? Reply, double Ms)> AskUdp(UdpClient client, int port, string text, int waitMs = 30_000)
    {
        var watch = Stopwatch.StartNew();
        await client.SendAsync(Encoding.ASCII.GetBytes(text), new IPEndPoint(IPAddress.Loopback, port));
        using var cts = new CancellationTokenSource(waitMs);
        try
        {
            var r = await client.ReceiveAsync(cts.Token);
            return (Encoding.ASCII.GetString(r.Buffer), watch.Elapsed.TotalMilliseconds);
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException) { return (null, watch.Elapsed.TotalMilliseconds); }
    }

    [Fact]
    public async Task Over_UDP_it_replies_after_the_modelled_delay_and_faults_come_on_cue()
    {
        var port = FreeUdpPort();
        await using var host = new EmulatorHost(new UdpLink(port), new SkyWatcherModel(), new EmulatorOptions { DelayMinMs = 5, DelayMaxMs = 6 });
        host.Start();
        using var client = new UdpClient(0);

        var (reply, ms) = await AskUdp(client, port, ":e1\r");
        Assert.Equal("=032723\r", reply);
        Assert.True(ms >= 5, $"answered in {ms} ms");       // not faster than its delay

        Assert.Equal("ok", host.Fault("slow", 300));
        (reply, ms) = await AskUdp(client, port, ":j1\r");
        Assert.NotNull(reply);
        Assert.True(ms >= 295, $"answered in {ms} ms");      // the next query is slow...
        // ...and only that one. A busy PC can hold any one answer up, so several are asked: a fault that stayed on would make
        // every one of them slow.
        var quickest = double.MaxValue;
        for (var attempt = 0; attempt < 10 && quickest >= 295; attempt++)
        {
            (reply, ms) = await AskUdp(client, port, ":j1\r");
            Assert.NotNull(reply);
            quickest = Math.Min(quickest, ms);
        }
        Assert.True(quickest < 295, $"every later answer took at least {quickest} ms");

        host.Fault("corrupt", 0);
        var (garbled, _) = await AskUdp(client, port, ":j1\r");
        Assert.Matches("^=G+\r$", garbled);
        (reply, _) = await AskUdp(client, port, ":j1\r");
        Assert.Matches("^=[0-9A-F]{6}\r$", reply);

        // A silence far longer than the test, so it can't run out before the query is handled; a new, 1 ms silence ends it.
        host.Fault("silence", 600_000);
        (reply, _) = await AskUdp(client, port, ":j1\r", waitMs: 200);
        Assert.Null(reply);
        host.Fault("silence", 1);
        await Task.Delay(50); // only a lower limit: the 1 ms silence is over however long this takes
        (reply, _) = await AskUdp(client, port, ":j1\r");
        Assert.NotNull(reply);

        host.Fault("unplug", 0);
        (reply, _) = await AskUdp(client, port, ":j1\r", waitMs: 300);
        Assert.Null(reply);
        Assert.Contains("unplug", host.ReportJson());
    }

    [Fact]
    public async Task The_ground_truth_report_and_the_control_pipe_say_what_the_mount_saw()
    {
        var port = FreeUdpPort();
        var pipeName = "gs-emulator-test-" + Guid.NewGuid().ToString("N");
        await using var host = new EmulatorHost(new UdpLink(port), new SkyWatcherModel(), new EmulatorOptions { DelayMinMs = 0, DelayMaxMs = 0 });
        host.Start();
        host.ListenOnPipe(pipeName);
        using var client = new UdpClient(0);
        await AskUdp(client, port, ":X102" + Rate(100) + "\r");
        await Task.Delay(100);
        // The pulse runs from the second command's arrival to the third's: the test times its own sends around both, so the
        // emulator's figure has a limit that moves with the PC's speed.
        var around = Stopwatch.StartNew();
        await AskUdp(client, port, ":X102" + Rate(150) + "\r");
        await Task.Delay(200);
        await AskUdp(client, port, ":X102" + Rate(100) + "\r");
        var atMost = around.Elapsed.TotalMilliseconds;

        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(30_000);
        using var reader = new StreamReader(pipe);
        await using var writer = new StreamWriter(pipe) { AutoFlush = true, NewLine = "\n" };
        await writer.WriteLineAsync("ping");
        Assert.Equal("ok", await reader.ReadLineAsync());
        await writer.WriteLineAsync("fault slow 50");
        Assert.Equal("ok", await reader.ReadLineAsync());
        await writer.WriteLineAsync("fault nonsense");
        Assert.StartsWith("error", await reader.ReadLineAsync());
        await writer.WriteLineAsync("report");
        using var report = JsonDocument.Parse((await reader.ReadLineAsync())!);
        var pulse = Assert.Single(report.RootElement.GetProperty("pulses").EnumerateArray());
        Assert.Equal("ra", pulse.GetProperty("axis").GetString());
        Assert.InRange(pulse.GetProperty("lengthMs").GetDouble(), 150, atMost);
        Assert.Equal(Stopwatch.Frequency, report.RootElement.GetProperty("ticksPerSecond").GetInt64());
        Assert.Equal(3, report.RootElement.GetProperty("byCommand").GetProperty("X").GetInt32());
        await writer.WriteLineAsync("quit");
        Assert.Equal("ok", await reader.ReadLineAsync());
        await host.Quit.WaitAsync(TimeSpan.FromSeconds(30));
    }
}
