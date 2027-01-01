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
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace GS.TestHarness.Engine;

/// <summary>What the PC was, recorded with every Load run and shown at the top of its report. A figure that couldn't be read is null.</summary>
public sealed record PcInfo
{
    public string? Machine { get; init; }
    public string? Cpu { get; init; }
    public int LogicalCores { get; init; }
    public long? RamMb { get; init; }

    /// <summary>"SSD", "HDD" or null, for the system drive.</summary>
    public string? SystemDisk { get; init; }
    public string? Windows { get; init; }
    public string? PowerPlan { get; init; }

    /// <summary>"mains", "battery" or null.</summary>
    public string? PowerSource { get; init; }
    public string? HarnessVersion { get; init; }

    /// <summary>Filled in by hand for the real-mount scenarios: hub, powered or not, which port each device uses, serial adapter and latency timer.</summary>
    public string? UsbTopology { get; init; }

    public static PcInfo Collect(string? usbTopology = null)
    {
        string? Try(Func<string?> read)
        {
            try { return read(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
        }
        var windows = OperatingSystem.IsWindows();
        return new PcInfo
        {
            Machine = Environment.MachineName,
            Cpu = windows ? Try(CpuName) : null,
            LogicalCores = Environment.ProcessorCount,
            RamMb = windows ? Ram() : null,
            SystemDisk = windows ? Try(SystemDisk_) : null,
            Windows = windows ? Try(WindowsName) : Environment.OSVersion.VersionString,
            PowerPlan = windows ? Try(PowerPlan_) : null,
            PowerSource = windows ? Try(PowerSource_) : null,
            HarnessVersion = typeof(PcInfo).Assembly.GetName().Version?.ToString(3),
            UsbTopology = string.IsNullOrWhiteSpace(usbTopology) ? null : usbTopology.Trim()
        };
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string? CpuName()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
        return (key?.GetValue("ProcessorNameString") as string)?.Trim();
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string? WindowsName()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        if (key is null) return null;
        var name = key.GetValue("ProductName") as string ?? "Windows";
        var build = key.GetValue("CurrentBuild") as string;
        // The registry still says "Windows 10" on Windows 11 (build 22000 and later).
        if (int.TryParse(build, out var b) && b >= 22000) name = name.Replace("Windows 10", "Windows 11");
        var version = key.GetValue("DisplayVersion") as string ?? key.GetValue("ReleaseId") as string;
        var revision = key.GetValue("UBR");
        return $"{name}{(version is null ? "" : " " + version)}, build {build}{(revision is null ? "" : "." + revision)}";
    }

    private static string? PowerPlan_()
    {
        var info = new ProcessStartInfo("powercfg", "/getactivescheme") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        using var p = Process.Start(info);
        if (p is null) return null;
        var reading = p.StandardOutput.ReadToEndAsync();
        if (!p.WaitForExit(5000) || !reading.Wait(5000))
        {
            try { p.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { /* already gone */ }
            return null;
        }
        var text = reading.Result;
        var open = text.IndexOf('(');
        var close = text.IndexOf(')', open + 1);
        return open >= 0 && close > open ? text[(open + 1)..close].Trim() : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerStatus { public byte AcLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag; public int BatteryLifeTime, BatteryFullLifeTime; }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out PowerStatus status);

    private static string? PowerSource_() => GetSystemPowerStatus(out var s) ? s.AcLineStatus switch { 0 => "battery", 1 => "mains", _ => null } : null;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private class MemoryStatus
    {
        public uint Length = (uint)Marshal.SizeOf<MemoryStatus>();
        public uint MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MemoryStatus status);

    private static long? Ram()
    {
        var status = new MemoryStatus();
        return GlobalMemoryStatusEx(status) ? (long)(status.TotalPhys / 1048576) : null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [StructLayout(LayoutKind.Sequential)]
    private struct StoragePropertyQuery { public int PropertyId, QueryType; public byte Extra; }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, ref StoragePropertyQuery input, int inSize, byte[] output, int outSize, out int returned, IntPtr overlapped);

    /// <summary>Whether the system drive has a seek penalty (a spinning disk), by asking the storage driver; no administrator rights are needed.</summary>
    private static string? SystemDisk_()
    {
        var root = Path.GetPathRoot(Environment.SystemDirectory)?.TrimEnd('\\');
        if (root is null) return null;
        using var handle = CreateFileW(@"\\.\" + root, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle.IsInvalid) return null;
        var query = new StoragePropertyQuery { PropertyId = 7 /* StorageDeviceSeekPenaltyProperty */, QueryType = 0 };
        var output = new byte[12];
        // IOCTL_STORAGE_QUERY_PROPERTY
        if (!DeviceIoControl(handle, 0x002D1400, ref query, Marshal.SizeOf<StoragePropertyQuery>(), output, output.Length, out var n, IntPtr.Zero) || n < 9) return null;
        return output[8] != 0 ? "HDD" : "SSD";
    }
}
