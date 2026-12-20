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
using GS.TestHarness.Engine;
using Xunit;

namespace GS.TestHarness.Tests;

/// <summary>--run Load: which server the command line names, its options, and what is refused.</summary>
public class LoadCliTests
{
    private static Func<string, string?> Values(string line)
    {
        var args = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return name =>
        {
            var i = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        };
    }

    private static (Codebase? Server, string? Problem) Server(string line) => LoadCli.ServerOf(Values(line));

    private static (LoadArgs? Args, string? Problem) Parse(string line)
    {
        var args = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return LoadCli.Parse(Values(line), n => args.Contains(n, StringComparer.OrdinalIgnoreCase), args);
    }

    [Theory]
    [InlineData("--progid ASCOM.GS.Mount1.Telescope", Codebase.GSMounts)]
    [InlineData("--progid ascom.gs.mount3.Telescope", Codebase.GSMounts)]
    [InlineData("--progid ASCOM.GS.Sky.Telescope", Codebase.GSServer)]
    [InlineData("--host localhost --port 31416 --device 0", Codebase.GreenSwampAlpaca)]
    public void A_progid_is_a_COM_driver_and_a_host_is_an_Alpaca_server(string line, Codebase expected)
        => Assert.Equal((expected, (string?)null), Server(line));

    [Theory]
    [InlineData("--scenario S5")]
    [InlineData("--progid ASCOM.GS.Mount1.Telescope --host localhost")]
    public void Both_or_neither_of_progid_and_host_is_refused(string line)
        => Assert.NotNull(Server(line).Problem);

    [Fact]
    public void The_options_are_read()
    {
        var (args, problem) = Parse("--scenario s5 --minutes 30 --slots 1,2,2,3 --clients 2 --cpu 80 --disk --defender --usb-topology hub1 --emulator COM11:COM12 --emulator COM13:COM14 --compare 1-RLT0004 --baseline 1-RLT0200");
        Assert.Null(problem);
        Assert.Equal("S5", args!.ScenarioId);
        Assert.Equal(30, args.Minutes);
        Assert.Equal([1, 2, 3], args.Slots);
        Assert.Equal(2, args.Clients);
        Assert.Equal(80, args.CpuPercent);
        Assert.True(args.Disk);
        Assert.True(args.Defender);
        Assert.Equal("hub1", args.UsbTopology);
        Assert.Equal(["1-RLT0200"], args.BaselineReports);
        Assert.Equal(["COM11:COM12", "COM13:COM14"], args.Emulators);
        Assert.Equal("1-RLT0004", args.Compare);
    }

    [Theory]
    [InlineData("--minutes 5")]                       // no scenario
    [InlineData("--scenario S16")]                    // not a built-in one
    [InlineData("--scenario P6")]
    [InlineData("--scenario S5 --minutes 0")]
    [InlineData("--scenario S5 --minutes x")]
    [InlineData("--scenario S5 --clients -1")]
    [InlineData("--scenario S5 --cpu 101")]
    [InlineData("--scenario S5 --slots 7")]
    [InlineData("--scenario S5 --slots 1,a")]
    public void Bad_options_are_refused(string line)
        => Assert.NotNull(Parse(line).Problem);

    [Fact]
    public void A_scenario_file_is_accepted_when_it_exists()
    {
        var file = Path.Combine(Path.GetTempPath(), "gs-harness-scenario-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(file, JsonSerializer.Serialize(new { id = "X" }));
        try
        {
            var (args, problem) = Parse($"--scenario {file}");
            Assert.Null(problem);
            Assert.False(args!.IsBuiltIn);
            Assert.Equal(file, args.ScenarioId);
        }
        finally { File.Delete(file); }
        Assert.NotNull(Parse($"--scenario {file}").Problem);
    }

    private static string? Check(string scenario, Codebase server, MountKind mount, string extra = "")
        => LoadCli.Check(Parse($"--scenario {scenario} {extra}").Args!, server, mount);

    [Fact]
    public void S3_runs_against_GS_Mounts_only()
    {
        Assert.Null(Check("S3", Codebase.GSMounts, MountKind.Simulator));
        Assert.Contains("GS.Mounts", Check("S3", Codebase.GreenSwampAlpaca, MountKind.Simulator));
        Assert.Contains("GS.Mounts", Check("S3", Codebase.GSServer, MountKind.Simulator));
    }

    [Fact]
    public void Slots_are_for_GS_Mounts_only()
    {
        Assert.Null(Check("S5", Codebase.GSMounts, MountKind.Simulator, "--slots 1,2"));
        Assert.NotNull(Check("S5", Codebase.GSServer, MountKind.Simulator, "--slots 1,2"));
    }

    [Fact]
    public void S10_to_S15_need_a_real_mount_and_the_others_refuse_one()
    {
        Assert.Null(Check("S12", Codebase.GSMounts, MountKind.RealMount));
        Assert.Contains("--mount real", Check("S12", Codebase.GSMounts, MountKind.Simulator));
        Assert.Contains("--mount real", Check("S10", Codebase.GSMounts, MountKind.Unknown));
        Assert.Contains("not a real mount", Check("S5", Codebase.GSMounts, MountKind.RealMount));
        Assert.Contains("not a real mount", Check("P1", Codebase.GSMounts, MountKind.RealMount));
        Assert.Null(Check("P1", Codebase.GSMounts, MountKind.Simulator));
    }

    [Fact]
    public void GS_Mounts_is_a_COM_codebase_saved_under_its_own_name()
    {
        Assert.Equal(TargetKind.Com, TestTarget.KindOf(Codebase.GSMounts));
        Assert.Equal("COM", Codebase.GSMounts.ServerType());
        var target = new TestTarget { Codebase = Codebase.GSMounts, ProgId = "ASCOM.GS.Mount1.Telescope" };
        var round = JsonSerializer.Deserialize<TestTarget>(JsonSerializer.Serialize(target, ReportStore.Json), ReportStore.Json)!;
        Assert.Equal(Codebase.GSMounts, round.Codebase);
        // Older files and the two other servers read as before.
        Assert.Equal(Codebase.GSServer, JsonSerializer.Deserialize<TestTarget>("""{"Codebase":"COM"}""", ReportStore.Json)!.Codebase);
        Assert.Equal(Codebase.GreenSwampAlpaca, JsonSerializer.Deserialize<TestTarget>("""{"Codebase":"Alpaca"}""", ReportStore.Json)!.Codebase);
        Assert.Equal(TargetKind.Com, TestTarget.KindOf(Codebase.GSServer));
        Assert.Equal(TargetKind.Alpaca, TestTarget.KindOf(Codebase.GreenSwampAlpaca));
    }

    [Fact]
    public void A_scenarios_own_needs_are_checked_against_motion_and_the_mount()
    {
        var moving = new LoadScenario { Id = "T", Needs = new LoadNeeds { Motion = true, Mount = "simulator" } };
        Assert.Null(LoadCli.CheckScenario(moving, true, MountKind.Simulator));
        Assert.Null(LoadCli.CheckScenario(moving, true, MountKind.Unknown));
        Assert.Contains("--motion", LoadCli.CheckScenario(moving, false, MountKind.Simulator));
        Assert.Contains("not a real mount", LoadCli.CheckScenario(moving, true, MountKind.RealMount));
        var real = new LoadScenario { Id = "T", Needs = new LoadNeeds { Motion = false, Mount = "real" } };
        Assert.Null(LoadCli.CheckScenario(real, false, MountKind.RealMount));
        Assert.Contains("--mount real", LoadCli.CheckScenario(real, false, MountKind.Simulator));
    }
}
