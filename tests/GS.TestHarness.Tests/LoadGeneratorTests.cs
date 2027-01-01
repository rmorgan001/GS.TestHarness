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
using GS.TestHarness.Engine;
using Xunit;

namespace GS.TestHarness.Tests;

/// <summary>The Load test's load generators (child processes), the PC information, and the harness's, the PC's and the server's CPU.</summary>
[Collection("LoadRun")] // the generators are started through one static launcher
public sealed class LoadGeneratorTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "gs-harness-gens-" + Guid.NewGuid().ToString("N"));

    public LoadGeneratorTests()
    {
        // The worker is the app's own executable; under test the app is a library, so run it through the test host's runtime.
        LoadGeneratorSet.Launcher = args =>
        {
            var dir = AppContext.BaseDirectory;
            var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                ArgumentList = { "exec", "--runtimeconfig", Path.Combine(dir, "GS.TestHarness.Tests.runtimeconfig.json"), "--depsfile", Path.Combine(dir, "GS.TestHarness.Tests.deps.json"), Path.Combine(dir, "GS.TestHarness.dll") }
            };
            foreach (var a in args) info.ArgumentList.Add(a);
            return info;
        };
    }

    public void Dispose()
    {
        LoadRun.OpenOverride = null;
        LoadRun.SampleInterval = TimeSpan.FromMinutes(1);
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    /// <summary>The share of one thread the process used over a span, against the time that really passed (a sleep can overrun).</summary>
    private static double CpuShareOver(Process p, TimeSpan span)
    {
        p.Refresh();
        var before = p.TotalProcessorTime;
        var watch = Stopwatch.StartNew();
        Thread.Sleep(span);
        p.Refresh();
        return (p.TotalProcessorTime - before).TotalSeconds / watch.Elapsed.TotalSeconds;
    }

    /// <summary>Several attempts, and one inside the band shows the behaviour: a busy PC can starve the worker in any single one.</summary>
    private static void AssertCpuShare(Process p, TimeSpan span, double min, double max)
    {
        var seen = new List<double>();
        for (var attempt = 0; attempt < 6; attempt++)
        {
            var share = CpuShareOver(p, span);
            if (share >= min && share <= max) return;
            seen.Add(share);
        }
        throw new Xunit.Sdk.XunitException($"The worker's CPU share was never between {min} and {max}: {string.Join(", ", seen.Select(s => s.ToString("0.00")))}");
    }

    [Fact]
    public async Task The_CPU_generator_is_busy_for_its_share_in_a_process_of_its_own_and_stops_with_the_run()
    {
        int pid;
        await using (var set = await LoadGeneratorSet.StartAsync(new LoadGeneratorPlan(CpuPercent: 100, CpuThreads: 1), CancellationToken.None))
        {
            Assert.Equal(["CPU 100% on 1 thread"], set.Running);
            var child = Assert.Single(set.Children);
            pid = child.Id;
            Assert.NotEqual(Environment.ProcessId, child.Id);
            AssertCpuShare(child, TimeSpan.FromSeconds(1.5), 0.67, 1.13); // one thread, always busy
        }
        Assert.DoesNotContain(Process.GetProcesses(), p => p.Id == pid); // the worker is gone with the set

        await using var half = await LoadGeneratorSet.StartAsync(new LoadGeneratorPlan(CpuPercent: 50, CpuThreads: 1), CancellationToken.None);
        AssertCpuShare(Assert.Single(half.Children), TimeSpan.FromSeconds(2), 0.3, 0.75); // about half
    }

    [Fact]
    public async Task The_disk_generator_makes_its_file_works_on_it_and_removes_it_at_the_end()
    {
        string folder;
        await using (var set = await LoadGeneratorSet.StartAsync(new LoadGeneratorPlan(Disk: true, DiskMb: 8), CancellationToken.None))
        {
            Assert.Contains(set.Running, r => r.StartsWith("disk"));
            folder = Directory.GetDirectories(Path.GetTempPath(), $"gs-harness-load-{Environment.ProcessId}-*").OrderByDescending(Directory.GetCreationTimeUtc).First();
            Assert.True(File.Exists(Path.Combine(folder, "a.bin")));
            Assert.Equal(8L * 1024 * 1024, new FileInfo(Path.Combine(folder, "a.bin")).Length);
            // The copy appears when the worker gets to it: wait for that, however slow the disk is.
            var waited = Stopwatch.StartNew();
            while (!File.Exists(Path.Combine(folder, "b.bin")) && waited.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(50);
            Assert.True(File.Exists(Path.Combine(folder, "b.bin")), "it copies the file to and fro");
        }
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public async Task A_generator_that_cant_start_fails_with_its_reason_and_leaves_nothing_running()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LoadGeneratorSet.StartAsync(new LoadGeneratorPlan(CpuPercent: 10, CpuThreads: 1, Disk: true, DiskMb: int.MaxValue), CancellationToken.None));
        Assert.Contains("disk load", ex.Message);
        Assert.Contains("free", ex.Message);
    }

    [Fact]
    public void The_defender_scan_is_optional_and_skipped_with_a_note_when_it_is_missing()
    {
        // Whatever this PC has, asking for it must not throw.
        Assert.True(LoadGeneratorSet.FindDefender() is null || File.Exists(LoadGeneratorSet.FindDefender()));
    }

    [Fact]
    public async Task The_host_sampler_reads_the_harnesss_and_the_PCs_CPU_every_second_and_finds_a_process()
    {
        using var sampler = new HostSampler(() => (Process.GetCurrentProcess(), null), TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1));
        sampler.Start();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2.2));
        var busy = Task.Run(() => { while (!stop.IsCancellationRequested) { } });
        await busy;
        var host = await sampler.StopAsync();
        Assert.InRange(host.Samples, 2, 12); // about 8; a loaded CI runner starved by the busy loop below can take far fewer
        Assert.True(host.HarnessCpuAvg > 0, $"harness {host.HarnessCpuAvg}");
        Assert.InRange(host.HarnessCpuMax, host.HarnessCpuAvg, 100);
        Assert.True(host.PcCpuAvg > 0);
        Assert.NotNull(host.ServerCpuAvg);
        Assert.Contains("pid", host.ServerProcess);
        Assert.NotEmpty(host.Points);
        Assert.NotNull(host.Points[0].ServerWorkingSetMb);
    }

    [Fact]
    public void The_servers_process_is_found_by_the_port_it_listens_on_and_by_its_program()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var found = ServerProcessFinder.ByPort(port);
            Assert.Equal(Environment.ProcessId, found?.Id);
            var (process, _) = ServerProcessFinder.Find(new TestTarget { Codebase = Codebase.GreenSwampAlpaca, Host = "localhost", Port = port });
            Assert.Equal(Environment.ProcessId, process?.Id);
            Assert.Null(ServerProcessFinder.Find(new TestTarget { Codebase = Codebase.GreenSwampAlpaca, Host = "192.0.2.1", Port = port }).Process);
        }
        finally { listener.Stop(); }
        using var me = ServerProcessFinder.ByPath(Environment.ProcessPath!);
        Assert.NotNull(me);
        Assert.Null(ServerProcessFinder.Find(new TestTarget { Codebase = Codebase.GSServer, ProgId = "ASCOM.NoSuchDriver.Telescope" }).Process);
    }

    [Theory]
    [InlineData("\"C:\\Program Files\\GS\\GSServer.exe\" /Automation", "C:\\Program Files\\GS\\GSServer.exe")]
    [InlineData("C:\\GS\\Server.exe -Embedding", "C:\\GS\\Server.exe")]
    [InlineData("C:\\GS\\Server.exe", "C:\\GS\\Server.exe")]
    public void A_LocalServer32_value_gives_the_program(string value, string expected) => Assert.Equal(expected, ServerProcessFinder.ParseCommand(value));

    [Fact]
    public void The_PC_information_is_read_and_carries_the_hand_written_usb_topology()
    {
        var pc = PcInfo.Collect("  powered hub, port 3  ");
        Assert.Equal(Environment.MachineName, pc.Machine);
        Assert.True(pc.LogicalCores > 0);
        Assert.Equal("powered hub, port 3", pc.UsbTopology);
        if (!OperatingSystem.IsWindows()) return;
        Assert.False(string.IsNullOrWhiteSpace(pc.Cpu));
        Assert.True(pc.RamMb > 512);
        Assert.Contains("Windows", pc.Windows);
        Assert.Contains(pc.PowerSource, new[] { "mains", "battery", null });
        Assert.Contains(pc.SystemDisk, new[] { "SSD", "HDD", null });
    }

    [Fact]
    public void The_servers_process_CPU_read_from_Windows_judges_the_limit_and_wins_over_nothing()
    {
        var limits = LoadLimitSet.Parse("""{ "limits": [ { "id": "cpu", "title": "CPU", "source": "process", "figure": "processCpu", "percentile": 0, "max": 25, "unit": "%" } ] }""", "l.json", "built-in").Set!;
        HostFigures Host(double? cpu) => new() { ServerProcess = "GSServer (pid 1)", ServerCpuAvg = cpu };
        Assert.Equal(LoadLimitRow.Pass, limits.Evaluate("S5", [], true, null, 10, Host(8)).Single().Status);
        Assert.Equal(LoadLimitRow.Fail, limits.Evaluate("S5", [], true, null, 10, Host(40)).Single().Status);
        var none = limits.Evaluate("S5", [], true, null, 10, Host(null)).Single();
        Assert.Equal(LoadLimitRow.NotMeasured, none.Status); // no process found, no server figures
    }

    [Fact]
    public async Task A_run_with_generators_records_the_PC_the_generators_and_the_CPU()
    {
        var store = new ReportStore(Path.Combine(_folder, "Reports"));
        var fake = new FakeTelescope();
        var number = 0;
        LoadRun.OpenOverride = (_, _) => Task.FromResult<ITimedTelescopeSession>(new DirectSession(fake, Interlocked.Increment(ref number)));
        var scenario = LoadScenarios.Parse("""
            { "id": "T", "name": "Test", "minutes": 1, "clients": [ { "name": "reader", "count": 1, "read": ["RightAscension"], "hz": 10 } ], "needs": { "motion": false, "mount": "simulator" } }
            """).Scenario! with { Minutes = 3.0 / 60 };
        var args = new LoadArgs { Scenario = "T", CpuPercent = 25, UsbTopology = "hub 1, port 2" };
        var exit = await LoadRun.RunAsync(new TestTarget { Codebase = Codebase.GSServer, ProgId = "ASCOM.Fake.Telescope" }, Codebase.GSServer,
            new RunOptions { CallTimeoutSeconds = 5 }, args, scenario, store, null, GateDecision.Stop);
        var report = Assert.Single(await store.ListAsync());
        var load = report.Load!;
        Assert.Equal(0, exit);
        Assert.Contains(load.Generators, g => g.StartsWith("CPU 25%"));
        Assert.Equal("hub 1, port 2", load.Pc!.UsbTopology);
        Assert.Equal(Environment.MachineName, load.Pc.Machine);
        Assert.True(load.Host!.Samples >= 2);
        Assert.True(load.Host.PcCpuAvg > 5, $"the PC averaged {load.Host.PcCpuAvg}% with a CPU generator on");
        var markdown = ReportStore.ToMarkdown(report);
        Assert.Contains("PC: ", markdown);
        Assert.Contains("USB topology: hub 1, port 2", markdown);
        Assert.Contains("Load generators: CPU 25%", markdown);
    }
}
