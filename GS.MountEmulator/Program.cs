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
using GS.MountEmulator;

// GS.MountEmulator --serial COM22 [--baud 115200] | --udp [11880]   [--pipe name] [--firmware 3.39] [--delay 1:2] [--parent pid]
// Answers like a Sky-Watcher mount on the far end of the link. Prints "ready" when it is listening, then runs until told to quit.
string? Value(string name)
{
    var i = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}
bool Has(string name) => args.Contains(name, StringComparer.OrdinalIgnoreCase);

if (Has("--help") || (!Has("--serial") && !Has("--udp")))
{
    Console.Error.WriteLine("GS.MountEmulator (--serial COM22 [--baud 115200] | --udp [port]) [--pipe name] [--firmware 3.39|2.16] [--delay min:max] [--parent pid]");
    return Has("--help") ? 0 : 2;
}

if (OperatingSystem.IsWindows()) timeBeginPeriod(1);

// A bad argument is said on the first line, where the harness looks for "ready" or "failed:".
int Bad(string problem)
{
    Console.Out.WriteLine("failed: " + problem);
    Console.Out.Flush();
    return 2;
}
var baud = 115_200;
if (Has("--baud") && !int.TryParse(Value("--baud"), out baud)) return Bad("--baud must be followed by a whole number.");
if (Has("--serial") && (Value("--serial") is not { } named || named.StartsWith("--", StringComparison.Ordinal)))
    return Bad("--serial must be followed by a port name, such as COM22.");
var firmware = (Value("--firmware") ?? "3.39").Split('.');
var firmwareMinor = 0;
if (!int.TryParse(firmware[0], out var firmwareMajor) || (firmware.Length > 1 && !int.TryParse(firmware[1], out firmwareMinor)))
    return Bad("--firmware must be followed by a version such as 3.39.");
var delay = (Value("--delay") ?? "1:2").Split(':');
if (!double.TryParse(delay[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var delayMin)
    || !double.TryParse(delay[^1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var delayMax))
    return Bad("--delay must be followed by milliseconds as min:max, such as 1:2.");

IEmulatorLink link;
if (Value("--serial") is { } port)
{
    if (!SerialLink.Exists(port))
    {
        Console.Out.WriteLine($"failed: {port} isn't a serial port on this PC. A virtual pair (com0com) is needed; the other end of {port} is where the server connects.");
        return 1;
    }
    link = new SerialLink(port, baud);
}
else link = new UdpLink(int.TryParse(Value("--udp"), out var udp) ? udp : 11880);

var spec = new MountSpec { FirmwareMajor = firmwareMajor, FirmwareMinor = firmwareMinor };
var options = new EmulatorOptions { DelayMinMs = delayMin, DelayMaxMs = delayMax, Baud = baud };

await using var host = new EmulatorHost(link, new SkyWatcherModel(spec), options);
try { host.Start(); }
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException or InvalidOperationException)
{
    Console.Out.WriteLine("failed: " + ex.Message.ReplaceLineEndings(" "));
    return 1;
}
if (Value("--pipe") is { } pipe) host.ListenOnPipe(pipe);
Console.Out.WriteLine("ready " + link.Describe);
Console.Out.Flush();

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
// Ends when told to, when its input closes (the harness has gone), or when its parent process ends.
_ = Task.Run(() => { try { while (Console.In.Read() >= 0) { } } catch (IOException) { } cts.Cancel(); });
if (int.TryParse(Value("--parent"), out var parent))
    _ = Task.Run(() => { try { using var p = Process.GetProcessById(parent); p.WaitForExit(); } catch (ArgumentException) { } cts.Cancel(); });
try { await Task.WhenAny(host.Quit, Task.Delay(Timeout.Infinite, cts.Token)); }
catch (OperationCanceledException) { }
return 0;

[DllImport("winmm.dll")]
static extern uint timeBeginPeriod(uint period);
