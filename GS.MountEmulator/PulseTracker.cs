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

namespace GS.MountEmulator;

/// <summary>A guide pulse as the mount saw it: from the command that took the axis off its tracking rate to the one that put it back.</summary>
public sealed record SeenPulse(string Axis, long StartTicks, long EndTicks, double LengthMs, double Rate);

/// <summary>
/// Finds guide pulses from the commands themselves, independent of what the server says about them. An axis has a tracking rate (the
/// rate it is at when no pulse is under way); a pulse starts at the command that changes it and ends at the command that brings it
/// back. A change that lasts longer than the longest pulse is a new tracking rate, not a pulse; a goto ends the matter for its axis.
/// </summary>
public sealed class PulseTracker
{
    /// <summary>The longest a pulse can be (the harness's limit is 5 s); a rate held for longer is the new tracking rate.</summary>
    public static readonly TimeSpan Longest = TimeSpan.FromSeconds(10);

    private sealed class Axis
    {
        public double? Baseline;
        public long? Start;
        public double StartRate;
    }

    private readonly Axis[] _axes = [new(), new()];
    private readonly List<SeenPulse> _pulses = [];
    private readonly object _gate = new();

    public IReadOnlyList<SeenPulse> Pulses { get { lock (_gate) return [.. _pulses]; } }

    /// <summary>The axis's speed (steps a second, signed) after a command arrived at <paramref name="ticks"/>, or null when it is going to a target.</summary>
    public void Observe(int axis, double? rate, long ticks)
    {
        lock (_gate)
        {
            var a = _axes[axis];
            if (rate is not { } r) { a.Baseline = null; a.Start = null; return; }
            if (a.Start is { } start && (ticks - start) / (double)System.Diagnostics.Stopwatch.Frequency > Longest.TotalSeconds)
            {
                a.Baseline = r;
                a.Start = null;
                return;
            }
            // An axis that was at rest and starts turning is tracking beginning, not a pulse: guiding happens while tracking.
            if (a.Baseline is not { } b || Math.Abs(b) < 1e-6) { a.Baseline = r; a.Start = null; return; }
            if (Near(r, b))
            {
                if (a.Start is { } s)
                {
                    _pulses.Add(new SeenPulse(axis == 0 ? "ra" : "dec", s, ticks, (ticks - s) * 1000.0 / System.Diagnostics.Stopwatch.Frequency, a.StartRate));
                    a.Start = null;
                }
                return;
            }
            if (a.Start is null)
            {
                a.Start = ticks;
                a.StartRate = r;
            }
        }
    }

    private static bool Near(double rate, double baseline) => Math.Abs(rate - baseline) <= Math.Max(Math.Abs(baseline) * 0.01, 1e-6);
}
