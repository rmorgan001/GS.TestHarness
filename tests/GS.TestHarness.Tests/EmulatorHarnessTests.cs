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
using System.Net;
using System.Net.Sockets;
using System.Text;
using GS.TestHarness.Engine;
using Xunit;

namespace GS.TestHarness.Tests;

/// <summary>The harness's side of the mount emulator: its link names, how it sets pulses against the mount's own account of them, scenario events, and the real program started and read.</summary>
[Collection("LoadRun")]
public sealed class EmulatorHarnessTests
{
    [Theory]
    [InlineData("COM21:COM22", "COM21", "COM22", null)]
    [InlineData("com5:com6", "COM5", "COM6", null)]
    [InlineData("udp", null, null, 11880)]
    [InlineData("udp:12000", null, null, 12000)]
    public void Links_are_read(string text, string? server, string? emulator, int? udp)
    {
        var (spec, problem) = EmulatorSpec.Parse(text);
        Assert.Null(problem);
        Assert.Equal(new EmulatorSpec(server, emulator, udp), spec);
    }

    [Theory]
    [InlineData("COM21")]
    [InlineData("COM21:COM21")]
    [InlineData("udp:0")]
    [InlineData("udp:99999")]
    [InlineData("tcp")]
    public void A_link_that_cant_be_used_says_what_is_wanted(string text)
    {
        var (spec, problem) = EmulatorSpec.Parse(text);
        Assert.Null(spec);
        Assert.Contains("COM21:COM22", problem);
    }

    private const long Hz = 1_000_000;   // a made-up clock: one tick a microsecond

    [Fact]
    public void Pulses_are_matched_to_their_calls_and_judged_by_the_mounts_account()
    {
        var calls = new List<PulseCall> { new(true, 1_000_000, 100), new(true, 3_000_000, 200), new(false, 3_100_000, 50), new(true, 9_000_000, 100) };
        // What the mount saw: the first started 2 ms after its call and ran 100.3; the second 5 ms after, 199.6; the dec 1 ms after, 50.0; the last never came.
        var seen = new List<(bool, long, double)> { (true, 1_002_000, 100.3), (true, 3_005_000, 199.6), (false, 3_101_000, 50.0) };
        var f = EmulatorFigures.Build(["x"], 500, [], seen, calls, Hz, []);
        Assert.Equal(3, f.Pulses);
        Assert.Equal(3, f.Matched);
        Assert.Equal(1, f.Unseen);
        Assert.Equal(0.4, f.LengthErrorMax, 3);
        Assert.Equal(5, f.StartDelayMax, 3);
        Assert.InRange(f.StartDelayP50, 1.9, 2.3);
    }

    [Fact]
    public void A_pulse_the_mount_saw_long_after_the_call_is_not_that_calls()
    {
        var calls = new List<PulseCall> { new(true, 1_000_000, 100) };
        var seen = new List<(bool, long, double)> { (true, 1_000_000 + 5_000_000, 100) };
        var f = EmulatorFigures.Build([], 1, [], seen, calls, Hz, []);
        Assert.Equal(0, f.Matched);
        Assert.Equal(1, f.Unseen);
    }

    [Fact]
    public void The_pulse_limits_use_the_emulator_over_the_servers_figures()
    {
        var (limits, problems) = LoadLimitSet.Parse(System.Text.Json.JsonSerializer.Serialize(new
        {
            limits = new[]
            {
                new { id = "pulse-accuracy-p95", figure = "pulseAccuracyP95", title = "t", source = "emulator", percentile = 95, max = 2.0, unit = "ms", members = new[] { "PulseGuide" } },
                new { id = "pulse-accuracy-max", figure = "pulseAccuracyMax", title = "t", source = "emulator", percentile = 100, max = 10.0, unit = "ms", members = new[] { "PulseGuide" } }
            }
        }), "limits.json", "test");
        Assert.Empty(problems);
        var good = EmulatorFigures.Build(["x"], 1, [], [(true, 10, 100.4)], [new(true, 0, 100)], 1000, []);
        var rows = limits!.Evaluate("S", [], true, emulator: good);
        Assert.All(rows, r => Assert.Equal(LoadLimitRow.Pass, r.Status));
        Assert.Contains("emulator", rows[0].Measured);
        var bad = EmulatorFigures.Build(["x"], 1, [], [(true, 10, 115)], [new(true, 0, 100)], 1000, []);
        Assert.All(limits.Evaluate("S", [], true, emulator: bad), r => Assert.Equal(LoadLimitRow.Fail, r.Status));
        Assert.All(limits.Evaluate("S", [], true), r => Assert.Equal(LoadLimitRow.NotMeasured, r.Status));
    }

    [Fact]
    public void Emulator_events_are_checked_and_need_no_client()
    {
        string Make(string events) => """
            { "id": "T", "name": "T", "minutes": 1, "needs": { "motion": false },
              "clients": [ { "name": "A", "count": 1, "read": ["RightAscension"], "hz": 10 } ],
              "events": [ 
            """ + events + " ] }";
        Assert.Empty(LoadScenarios.Parse(Make("""{ "at": "10s", "do": "slowreply", "ms": 400 }, { "at": "20s", "do": "badreply" }, { "at": "30s", "do": "silence", "ms": 2000 }, { "at": "40s", "do": "unplug" }""")).Problems);
        var bad = LoadScenarios.Parse(Make("""{ "at": "10s", "do": "slowreply" }""")).Problems;
        Assert.Contains(bad, p => p.Contains("ms"));
    }

    private static string Own(string dll) => dll;

    [Fact]
    public async Task The_real_emulator_is_started_faulted_and_read_over_UDP()
    {
        var dll = typeof(GS.MountEmulator.EmulatorHost).Assembly.Location;
        var before = EmulatorSet.Launcher;
        EmulatorSet.Launcher = args =>
        {
            var info = new ProcessStartInfo("dotnet");
            info.ArgumentList.Add(dll);
            foreach (var a in args) info.ArgumentList.Add(a);
            return info;
        };
        try
        {
            using var probe = new UdpClient(0);
            var port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
            probe.Dispose();
            await using var set = await EmulatorSet.StartAsync([new EmulatorSpec(null, null, port)], CancellationToken.None);
            using var client = new UdpClient(0);
            async Task<(string? Reply, double Ms)> Ask(string text, int wait = 30000)
            {
                var watch = Stopwatch.StartNew();
                await client.SendAsync(Encoding.ASCII.GetBytes(text), new IPEndPoint(IPAddress.Loopback, port));
                using var cts = new CancellationTokenSource(wait);
                try { var r = await client.ReceiveAsync(cts.Token); return (Encoding.ASCII.GetString(r.Buffer), watch.Elapsed.TotalMilliseconds); }
                catch (Exception ex) when (ex is OperationCanceledException or SocketException) { return (null, watch.Elapsed.TotalMilliseconds); }
            }
            string Rate(double perSecond) => ((long)(perSecond * 1024 * 16)).ToString("X16");

            Assert.Equal("=032723\r", (await Ask(":e1\r")).Reply);
            await Ask(":X102" + Rate(100) + "\r");
            await Task.Delay(150);
            // The pulse's length is what this test measures between its own two sends, not the 300 ms it asked a delay for (a delay can overrun).
            var started = Stopwatch.GetTimestamp();
            await Ask(":X102" + Rate(160) + "\r");
            await Task.Delay(300);
            var ended = Stopwatch.GetTimestamp();
            await Ask(":X102" + Rate(100) + "\r");
            var call = new PulseCall(true, started, (int)Math.Round(Stopwatch.GetElapsedTime(started, ended).TotalMilliseconds));

            await set.FaultAsync("slow", 300);
            var (_, ms) = await Ask(":j1\r");
            Assert.True(ms >= 290, $"{ms} ms"); // a lower limit only: the fault is the least the reply can take

            var figures = await set.FiguresAsync([call]);
            Assert.Equal(1, figures.Matched);
            Assert.InRange(figures.LengthErrorMax, 0, 150);    // the length the mount saw against the one measured here, give or take this PC's scheduling
            Assert.True(figures.StartDelayMax >= 0, $"{figures.StartDelayMax} ms"); // how late the mount saw it has no upper limit on a busy PC
            Assert.True(figures.Commands >= 5);
            Assert.Single(figures.Faults);
        }
        finally { EmulatorSet.Launcher = before; }
    }

    [Fact]
    public async Task A_serial_pair_that_isnt_there_is_said_with_how_to_get_it()
    {
        if (!OperatingSystem.IsWindows()) return;
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            EmulatorSet.StartAsync([new EmulatorSpec("COM250", "COM251", null)], CancellationToken.None));
        Assert.Contains("com0com", ex.Message);
        Assert.Contains("COM250", ex.Message);
    }
}
