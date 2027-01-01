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

using System.Globalization;
using System.Text;

namespace GS.MountEmulator;

/// <summary>What the emulated controller is: its firmware, model and gearing.</summary>
public sealed record MountSpec
{
    /// <summary>Firmware 3.39 has the advanced :X commands GS.Mounts polls with; 2.x answers the older set only.</summary>
    public int FirmwareMajor { get; init; } = 3;
    public int FirmwareMinor { get; init; } = 39;
    public int Model { get; init; } = 0x23;

    /// <summary>Microsteps per revolution of an axis.</summary>
    public long StepsPerRevolution { get; init; } = 9_024_000;
    public long TimerFrequency { get; init; } = 64_935;
    public int HighSpeedRatio { get; init; } = 16;

    /// <summary>How many finer counts the advanced set makes of one step.</summary>
    public int Resolution { get; init; } = 16;

    /// <summary>How fast a goto runs, in steps a second.</summary>
    public double GotoStepsPerSecond { get; init; } = 40_000;

    public bool Advanced => (FirmwareMajor << 16 | FirmwareMinor << 8 | Model) > 0x032200;
}

/// <summary>One axis of the controller.</summary>
internal sealed class AxisState
{
    public double Position;            // steps from the datum
    public int Mode = 1;               // G: 0 goto high, 1 slew low, 2 goto low, 3 slew high
    public bool Backward;
    public long Period = 0xFFFFFF;     // I
    public long Distance;              // H
    public bool Running;
    public bool Initialised;
    public double? Target;             // a goto's destination
    public double AdvancedRate;        // X02, steps a second, signed
    public bool UsingAdvancedRate;
    public bool Goto => Mode is 0 or 2 || Target is not null;
}

/// <summary>
/// Sky-Watcher's motor controller protocol, answered like the real thing: a command is <c>:</c>, a letter, the axis digit, hex data and
/// a carriage return; the reply is <c>=</c> and hex data, or <c>!</c> and an error digit. Axes move with the commanded rates, gotos
/// and stops, so polls return believable positions. The older set and the advanced <c>:X</c> set are both answered.
/// </summary>
public sealed class SkyWatcherModel
{
    private const long Datum = 0x800000;
    private readonly AxisState[] _axes = [new(), new()];
    private readonly Func<long> _ticks;
    private long _lastUpdate;
    private readonly object _gate = new();

    public SkyWatcherModel(MountSpec? spec = null, Func<long>? ticks = null)
    {
        Spec = spec ?? new MountSpec();
        _ticks = ticks ?? System.Diagnostics.Stopwatch.GetTimestamp;
        _lastUpdate = _ticks();
        StartTicks = _lastUpdate;
    }

    public MountSpec Spec { get; }
    public long StartTicks { get; }
    public PulseTracker Pulses { get; } = new();
    public Dictionary<char, long> Counts { get; } = [];

    /// <summary>A copy of <see cref="Counts"/> taken while no command is being handled: safe to read while the link is busy.</summary>
    public Dictionary<char, long> CountsSnapshot() { lock (_gate) return new Dictionary<char, long>(Counts); }

    /// <summary>An axis's position in steps from the datum.</summary>
    public double PositionOf(int axis) { lock (_gate) { Advance(_ticks()); return _axes[axis].Position; } }

    public bool RunningOf(int axis) { lock (_gate) { Advance(_ticks()); return _axes[axis].Running; } }

    /// <summary>
    /// Answers a command that arrived at <paramref name="arrival"/> (clock ticks). Returns the reply text without its carriage return
    /// (<c>=...</c> or <c>!n</c>), or null if the text is not a command.
    /// </summary>
    public string? Handle(string command, long arrival)
    {
        command = command.Trim('\r', '\n', ' ', '\0');
        if (command.Length < 3 || command[0] != ':' || !char.IsAsciiLetter(command[1]) || command[2] is not ('1' or '2')) return null;
        var letter = command[1];
        var axisNumber = command[2] - '1';
        var data = command[3..];
        lock (_gate)
        {
            Advance(arrival);
            Counts[letter] = Counts.GetValueOrDefault(letter) + 1;
            string reply;
            // Data that isn't hex (line noise, a garbled command) is refused, as a controller would, not thrown at the link.
            try { reply = Execute(letter, axisNumber, data); }
            catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException) { reply = "!3"; }
            Observe(axisNumber, arrival);
            return reply;
        }
    }

    /// <summary>Whether a command only reads (the Normal lane's polls and queries), as the emulator can tell it from the pulse and motion commands.</summary>
    public static bool IsQuery(string command)
    {
        command = command.Trim();
        if (command.Length < 3) return false;
        var letter = command[1];
        if (letter == 'X') return command.Length >= 7 && command[3..7] is "0001" or "0002" or "0003" or "000B" or "000E" || command[3..].StartsWith("0F", StringComparison.Ordinal);
        return "abdefghijkmnqsD".Contains(letter, StringComparison.Ordinal);
    }

    // ---- The controller's own time -------------------------------------------------------------------------

    private void Advance(long now)
    {
        // A command stamped before the last update (it waited in the queue) must not pull the clock back: the time
        // between would be counted twice.
        if (now <= _lastUpdate) return;
        var dt = (now - _lastUpdate) / (double)System.Diagnostics.Stopwatch.Frequency;
        _lastUpdate = now;
        foreach (var a in _axes)
        {
            if (!a.Running) continue;
            if (a.Target is { } target)
            {
                var step = Spec.GotoStepsPerSecond * dt;
                var to = target - a.Position;
                if (Math.Abs(to) <= step) { a.Position = target; a.Target = null; a.Running = false; }
                else a.Position += Math.Sign(to) * step;
            }
            else a.Position += Rate(a) * dt;
        }
    }

    /// <summary>An axis's speed in steps a second, signed (0 when it is not turning).</summary>
    public double Rate(int axis) { lock (_gate) return Rate(_axes[axis]); }

    private double Rate(AxisState a)
    {
        if (!a.Running) return 0;
        if (a.UsingAdvancedRate) return a.AdvancedRate;
        var perSecond = Spec.TimerFrequency / (double)Math.Max(1, a.Period) * (a.Mode == 3 ? Spec.HighSpeedRatio : 1);
        return a.Backward ? -perSecond : perSecond;
    }

    // ---- Pulses: the ground truth ---------------------------------------------------------------------------

    private void Observe(int axis, long arrival)
    {
        var a = _axes[axis];
        Pulses.Observe(axis, a.Goto && a.Running ? null : Rate(a), arrival);
    }

    // ---- Commands -------------------------------------------------------------------------------------------

    private string Execute(char letter, int axis, string data)
    {
        var a = _axes[axis];
        string Ok() => "=";
        switch (letter)
        {
            case 'e': return "=" + $"{Spec.FirmwareMajor:X2}{Spec.FirmwareMinor:X2}{Spec.Model:X2}";
            case 'a': return "=" + Hex24(Spec.StepsPerRevolution);
            case 'b': return "=" + Hex24(Spec.TimerFrequency);
            case 'g': return "=" + Spec.HighSpeedRatio.ToString("X2", CultureInfo.InvariantCulture);
            case 's': return "=" + Hex24(Spec.StepsPerRevolution / 180);
            case 'd': return "=" + Hex24(0);
            case 'D': return "=" + Hex24(Spec.TimerFrequency / 2);
            case 'h': return "=" + Hex24(a.Distance);
            case 'i': return "=" + Hex24(a.Period);
            case 'j': return "=" + Hex24((long)Math.Round(a.Position) + Datum);
            case 'k' or 'm': return "=" + Hex24(0);
            case 'n': return "=00";
            case 'f': return "=" + Status(a);
            case 'q': return data.StartsWith("03", StringComparison.Ordinal) ? "=" + Hex24(1200) : "=" + Hex24(0); // 12.00 V
            case 'F': a.Initialised = true; return Ok();
            case 'E': a.Position = ParseHex24(data) - Datum; return Ok();
            case 'G':
                if (a.Running && !a.Goto) { } // the real controller refuses a mode change while running; the driver stops first
                a.Mode = data.Length > 0 ? data[0] - '0' : 1;
                a.Backward = data.Length > 1 && data[1] == '1';
                a.UsingAdvancedRate = false;
                return Ok();
            case 'H': a.Distance = ParseHex24(data); return Ok();
            case 'I': a.Period = Math.Max(1, ParseHex24(data)); return Ok();
            case 'M': return Ok();
            case 'J':
                a.Running = true;
                if (a.Mode is 0 or 2) a.Target = a.Position + (a.Backward ? -a.Distance : a.Distance);
                return Ok();
            case 'K' or 'L': a.Running = false; a.Target = null; a.UsingAdvancedRate = false; return Ok();
            case 'O' or 'P' or 'R' or 'S' or 'T' or 'U' or 'V' or 'W' or 'z' or 'A' or 'B' or 'C' or 'N': return Ok();
            case 'X': return Advanced(a, data);
            default: return "!0";
        }
    }

    // A=bit 0 slew (1) or goto (0), bit 1 backwards, bit 2 high speed; B=bit 0 moving; C=bit 0 initialised.
    private static string Status(AxisState a)
    {
        var first = (a.Goto ? 0 : 1) | (a.Backward ? 2 : 0) | (a.Mode is 0 or 3 ? 4 : 0);
        return $"{first:X}{(a.Running ? 1 : 0):X}{(a.Initialised ? 1 : 0):X}";
    }

    private string Advanced(AxisState a, string data)
    {
        if (!Spec.Advanced) return "!0";
        var other = a == _axes[0] ? _axes[1] : _axes[0];
        switch (data)
        {
            case "0001": return "=" + (((a.Running ? 1 : 0) | (a.Initialised ? 0x40 : 0)).ToString("X8", CultureInfo.InvariantCulture));
            case "0002": return "=" + ((int)(Spec.StepsPerRevolution * Spec.Resolution)).ToString("X8", CultureInfo.InvariantCulture);
            case "0003": return "=" + Counts32(a.Position);
            case "000B": return "=00000000";
            case "000E": return "=" + ((int)(Spec.StepsPerRevolution / 180 * Spec.Resolution)).ToString("X8", CultureInfo.InvariantCulture);
            case "0505": a.Initialised = true; return "=";
            case "0501": a.Running = false; a.Target = null; a.UsingAdvancedRate = false; return "=";
        }
        if (data.StartsWith("0F", StringComparison.Ordinal))
        {
            var micros = (long)((_lastUpdate - StartTicks) * 1_000_000.0 / System.Diagnostics.Stopwatch.Frequency);
            return "=" + Counts32(_axes[0].Position) + Counts32(_axes[1].Position) + micros.ToString("X16", CultureInfo.InvariantCulture);
        }
        if (data.StartsWith("01", StringComparison.Ordinal) && data.Length == 10)
        {
            a.Position = (int)Convert.ToUInt32(data[2..], 16) / (double)Spec.Resolution;
            return "=";
        }
        if (data.StartsWith("02", StringComparison.Ordinal) && data.Length == 18)
        {
            // Counts a 1024th of a second, two's complement.
            var rate = (long)Convert.ToUInt64(data[2..], 16) / 1024.0 / Spec.Resolution;
            a.AdvancedRate = rate;
            a.UsingAdvancedRate = true;
            a.Backward = rate < 0;
            a.Mode = 1;
            a.Target = null;
            a.Running = Math.Abs(rate) > 1e-9;
            return "=";
        }
        if (data.StartsWith("04", StringComparison.Ordinal) && data.Length == 26)
        {
            a.Target = (int)Convert.ToUInt32(data[2..10], 16) / (double)Spec.Resolution;
            a.UsingAdvancedRate = false;
            a.Mode = 2;
            a.Running = true;
            _ = other;
            return "=";
        }
        return "!0";
    }

    private string Counts32(double steps) => ((int)Math.Round(steps * Spec.Resolution)).ToString("X8", CultureInfo.InvariantCulture);

    /// <summary>A number as three hex bytes, the least significant first: 31 is <c>1F0000</c>.</summary>
    public static string Hex24(long number)
    {
        var sb = new StringBuilder(6);
        for (var i = 0; i < 3; i++, number >>= 8) sb.Append((number & 0xFF).ToString("X2", CultureInfo.InvariantCulture));
        return sb.ToString();
    }

    public static long ParseHex24(string data)
    {
        long value = 0;
        for (var i = 0; i + 1 < data.Length && i < 6; i += 2) value |= (long)Convert.ToInt32(data.Substring(i, 2), 16) << (4 * i);
        return value;
    }
}
