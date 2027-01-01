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
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace GS.TestHarness.Engine;

/// <summary>One minute's average of the host's load (the harness, the whole PC and the server's process), as a point on the run's timeline.</summary>
public sealed record HostPoint(double Seconds, double HarnessCpu, double PcCpu, double? ServerCpu, double? ServerWorkingSetMb);

/// <summary>
/// The harness's own CPU and the whole PC's, sampled every second of a run, so a busy harness (or PC) on a small machine is visible in the
/// report, and the server's own process CPU and working set where it can be found. CPU is a share of the whole PC (all cores).
/// </summary>
public sealed record HostFigures
{
    public int Samples { get; init; }
    public int Cores { get; init; }
    public double HarnessCpuAvg { get; init; }
    public double HarnessCpuP95 { get; init; }
    public double HarnessCpuMax { get; init; }
    public double PcCpuAvg { get; init; }
    public double PcCpuP95 { get; init; }
    public double PcCpuMax { get; init; }

    /// <summary>The server's process, as found ("GSServer.exe (pid 1234)"), or null if it couldn't be.</summary>
    public string? ServerProcess { get; init; }
    public double? ServerCpuAvg { get; init; }
    public List<HostPoint> Points { get; init; } = [];
    public List<string> Notes { get; init; } = [];
}

public sealed class HostSampler : IDisposable
{
    private readonly Func<(Process? Process, string? Why)>? _findServer;
    private readonly TimeSpan _interval;
    private readonly TimeSpan _pointEvery;
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;
    private readonly List<double> _harness = [], _pc = [], _server = [];
    private readonly List<HostPoint> _points = [];
    private readonly List<string> _notes = [];
    private string? _serverName;
    private DateTime _started;

    /// <param name="findServer">Finds the server's process (null: not asked).</param>
    public HostSampler(Func<(Process? Process, string? Why)>? findServer = null, TimeSpan? interval = null, TimeSpan? pointEvery = null)
    {
        _findServer = findServer;
        _interval = interval ?? TimeSpan.FromSeconds(1);
        _pointEvery = pointEvery ?? TimeSpan.FromMinutes(1);
    }

    public void Start()
    {
        _started = DateTime.UtcNow;
        _loop = Task.Run(Loop);
    }

    private async Task Loop()
    {
        var cores = Environment.ProcessorCount;
        using var me = Process.GetCurrentProcess();
        Process? server = null;
        if (_findServer is not null)
        {
            try
            {
                (server, var why) = _findServer();
                if (server is null) _notes.Add($"The server's process wasn't found ({why ?? "no reason given"}), so its CPU is not measured from Windows.");
                else _serverName = $"{server.ProcessName} (pid {server.Id})";
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { _notes.Add($"The server's process couldn't be looked for: {ex.Message}"); }
        }
        var (lastMe, lastServer, lastPc, lastAt) = (me.TotalProcessorTime, Cpu(server), Native.SystemTimes(), Stopwatch.GetTimestamp());
        var pointStart = (Seconds: 0.0, H: new List<double>(), P: new List<double>(), S: new List<double>(), W: new List<double>());
        using var timer = new PeriodicTimer(_interval);
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token))
            {
                var now = Stopwatch.GetTimestamp();
                var wall = (now - lastAt) / (double)Stopwatch.Frequency;
                lastAt = now;
                me.Refresh();
                var h = (me.TotalProcessorTime - lastMe).TotalSeconds / wall / cores * 100;
                lastMe = me.TotalProcessorTime;
                var pcNow = Native.SystemTimes();
                var p = Native.Busy(lastPc, pcNow);
                lastPc = pcNow;
                double? s = null, ws = null;
                if (server is not null)
                {
                    try
                    {
                        server.Refresh();
                        if (server.HasExited) { _notes.Add("The server's process ended during the run."); server = null; }
                        else
                        {
                            var cpu = Cpu(server);
                            s = (cpu - lastServer).TotalSeconds / wall / cores * 100;
                            lastServer = cpu;
                            ws = server.WorkingSet64 / 1048576.0;
                        }
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { server = null; }
                }
                h = Math.Clamp(h, 0, 100);
                _harness.Add(h);
                if (p is { } pc) _pc.Add(pc);
                if (s is { } sv) _server.Add(Math.Clamp(sv, 0, 100));
                pointStart.H.Add(h);
                if (p is { } pp) pointStart.P.Add(pp);
                if (s is { } ss) pointStart.S.Add(Math.Clamp(ss, 0, 100));
                if (ws is { } w) pointStart.W.Add(w);
                var at = (DateTime.UtcNow - _started).TotalSeconds;
                if (at - pointStart.Seconds >= _pointEvery.TotalSeconds)
                {
                    _points.Add(new HostPoint(Math.Round(at, 1), pointStart.H.Average(), pointStart.P.DefaultIfEmpty(0).Average(),
                        pointStart.S.Count > 0 ? pointStart.S.Average() : null, pointStart.W.Count > 0 ? pointStart.W.Average() : null));
                    pointStart = (at, [], [], [], []);
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            server?.Dispose();
        }
        if (pointStart.H.Count > 0)
            _points.Add(new HostPoint(Math.Round((DateTime.UtcNow - _started).TotalSeconds, 1), pointStart.H.Average(), pointStart.P.DefaultIfEmpty(0).Average(),
                pointStart.S.Count > 0 ? pointStart.S.Average() : null, pointStart.W.Count > 0 ? pointStart.W.Average() : null));
    }

    private static TimeSpan Cpu(Process? p)
    {
        try { return p?.TotalProcessorTime ?? TimeSpan.Zero; }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { return TimeSpan.Zero; }
    }

    private static double Percentile(List<double> values, double p)
    {
        if (values.Count == 0) return 0;
        var sorted = values.Order().ToList();
        return sorted[Math.Clamp((int)Math.Ceiling(p / 100 * sorted.Count) - 1, 0, sorted.Count - 1)];
    }

    /// <summary>Stops sampling and gives the figures.</summary>
    public async Task<HostFigures> StopAsync()
    {
        _stop.Cancel();
        if (_loop is not null) await _loop;
        return new HostFigures
        {
            Samples = _harness.Count, Cores = Environment.ProcessorCount,
            HarnessCpuAvg = _harness.DefaultIfEmpty(0).Average(), HarnessCpuP95 = Percentile(_harness, 95), HarnessCpuMax = _harness.DefaultIfEmpty(0).Max(),
            PcCpuAvg = _pc.DefaultIfEmpty(0).Average(), PcCpuP95 = Percentile(_pc, 95), PcCpuMax = _pc.DefaultIfEmpty(0).Max(),
            ServerProcess = _serverName, ServerCpuAvg = _server.Count > 0 ? _server.Average() : null,
            Points = _points, Notes = _notes
        };
    }

    public void Dispose() => _stop.Dispose();

    private static class Native
    {
        [DllImport("kernel32.dll")]
        private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

        public static (long Idle, long Total)? SystemTimes()
        {
            if (!OperatingSystem.IsWindows()) return null;
            return GetSystemTimes(out var idle, out var kernel, out var user) ? (idle, kernel + user) : null;
        }

        /// <summary>The share of the PC that was busy between two readings (kernel time includes idle).</summary>
        public static double? Busy((long Idle, long Total)? from, (long Idle, long Total)? to)
        {
            if (from is not { } a || to is not { } b || b.Total <= a.Total) return null;
            return (1 - (b.Idle - a.Idle) / (double)(b.Total - a.Total)) * 100;
        }
    }
}

/// <summary>
/// Finds the server's process on this PC: a COM driver's local server from the registry (the class's <c>LocalServer32</c> path, matched to a running
/// process), an Alpaca server by the port it listens on. A server that isn't on this PC, or a driver that runs inside the client, has none.
/// </summary>
public static class ServerProcessFinder
{
    public static (Process? Process, string? Why) Find(TestTarget target)
    {
        if (!OperatingSystem.IsWindows()) return (null, "only Windows is looked at");
        if (target.Kind == TargetKind.Alpaca)
        {
            if (!LoadLimitSet.IsSamePc(target)) return (null, "the server is on another PC");
            return ByPort(target.Port) is { } p ? (p, null) : (null, $"nothing is listening on port {target.Port}");
        }
        var path = LocalServerPath(target.ProgId);
        if (path is null) return (null, $"{target.ProgId} has no local server in the registry (it may run inside the client)");
        return ByPath(path) is { } found ? (found, null) : (null, $"{Path.GetFileName(path)} isn't running");
    }

    /// <summary>The program in a <c>LocalServer32</c> value: the path, without quotes or arguments.</summary>
    public static string ParseCommand(string command)
    {
        command = command.Trim();
        if (command.StartsWith('"')) { var end = command.IndexOf('"', 1); return end > 0 ? command[1..end] : command.Trim('"'); }
        var exe = command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exe > 0 ? command[..(exe + 4)] : command;
    }

    [SupportedOSPlatform("windows")]
    private static string? LocalServerPath(string progId)
    {
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, view);
            using var clsidKey = root.OpenSubKey(progId + "\\CLSID");
            if (clsidKey?.GetValue(null) is not string clsid) continue;
            using var server = root.OpenSubKey($"CLSID\\{clsid}\\LocalServer32");
            if (server?.GetValue(null) is string command && command.Length > 0) return ParseCommand(command);
        }
        return null;
    }

    public static Process? ByPath(string path)
    {
        Process? found = null;
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (found is null && string.Equals(p.MainModule?.FileName, path, StringComparison.OrdinalIgnoreCase)) { found = p; continue; }
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { /* not ours to look at */ }
            p.Dispose();
        }
        return found;
    }

    /// <summary>The process listening on a TCP port (IPv4 or IPv6).</summary>
    public static Process? ByPort(int port)
    {
        if (!OperatingSystem.IsWindows()) return null;
        foreach (var (family, portAt, pidAt) in new[] { (2, 8, 20), (23, 20, 52) })
        {
            var size = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref size, true, family, 3, 0);
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (GetExtendedTcpTable(buffer, ref size, true, family, 3, 0) != 0) continue;
                var rowSize = family == 2 ? 24 : 56;
                var count = Marshal.ReadInt32(buffer);
                for (var i = 0; i < count; i++)
                {
                    var row = buffer + 4 + i * rowSize;
                    var rowPort = (ushort)IPAddress.NetworkToHostOrder((short)Marshal.ReadInt32(row, portAt));
                    if (rowPort != port) continue;
                    try { return Process.GetProcessById(Marshal.ReadInt32(row, pidAt)); }
                    catch (ArgumentException) { /* gone since */ }
                }
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        return null;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int family, int tableClass, uint reserved);
}
