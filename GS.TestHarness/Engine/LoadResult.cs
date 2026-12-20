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

namespace GS.TestHarness.Engine;

/// <summary>What was timed for one member (a property get, <c>PulseGuide</c>, <c>SlewToCoordinatesAsync</c>...) across every client.</summary>
public sealed class LoadMemberStats
{
    public required string Member { get; init; }

    /// <summary>The call alone (sent, answered), as the client's own thread timed it.</summary>
    public LoadHistogram Service { get; } = new();

    /// <summary>How late the call began against when it was due: the client's lateness plus any wait behind an earlier call.</summary>
    public LoadHistogram Delay { get; } = new();

    public long Calls { get; set; }
    public long Errors { get; set; }

    /// <summary>Calls that didn't answer within the call timeout.</summary>
    public long Hung { get; set; }

    /// <summary>Calls the mount refused with InvalidOperationException, which ASCOM allows for PulseGuide while slewing, not tracking, or with a pulse already running: counted, not errors.</summary>
    public long Refused { get; set; }

    internal void Add(LoadMemberStats other)
    {
        Service.Add(other.Service);
        Delay.Add(other.Delay);
        Calls += other.Calls;
        Errors += other.Errors;
        Hung += other.Hung;
        Refused += other.Refused;
    }
}

/// <summary>A kind of error a member gave, how many times, and the first message.</summary>
public sealed record LoadErrorKind(string Member, string Kind, long Count, string FirstMessage);

/// <summary>Pulse lengths as the client saw them (IsPulseGuiding watched every 10 ms), against what was asked for.</summary>
public sealed class LoadPulseStats
{
    public string Axis { get; init; } = "";
    public long Pulses { get; set; }

    /// <summary>How far the observed length was from the requested one (either way), in ms.</summary>
    public LoadHistogram Error { get; } = new();
}

/// <summary>Everything a Load run measured on the client side.</summary>
public sealed class LoadRunResult
{
    public required string ScenarioId { get; init; }
    public DateTimeOffset StartedAt { get; init; }

    /// <summary>How long the run's schedule actually ran, in seconds.</summary>
    public double Seconds { get; set; }

    public bool Cancelled { get; set; }

    /// <summary>The number of driver connections (clients) the run made.</summary>
    public int Clients { get; set; }

    public Dictionary<string, LoadMemberStats> Members { get; } = new(StringComparer.Ordinal);
    public List<LoadErrorKind> ErrorKinds { get; } = [];

    /// <summary>The first message of each member's refusals (see <see cref="LoadMemberStats.Refused"/>).</summary>
    public Dictionary<string, string> RefusalExamples { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, LoadPulseStats> Pulses { get; } = new(StringComparer.Ordinal);

    /// <summary>Every PulseGuide call: which axis, when it was made (the clock the emulator shares) and how long it asked for.</summary>
    public List<PulseCall> PulseCalls { get; } = [];

    /// <summary>The prompts of a guided run, with when each was shown and done.</summary>
    public List<LoadPromptRecord> Prompts { get; } = [];

    /// <summary>The stretches in which a client's calls were failing (kept for a scenario with prompts).</summary>
    public List<LoadOutage> Outages { get; } = [];

    /// <summary>What the mount emulator saw (null: no emulator).</summary>
    public EmulatorFigures? Emulator { get; set; }

    /// <summary>Scheduled calls skipped because an earlier one overran their time, by client name.</summary>
    public Dictionary<string, long> MissedTicks { get; } = new(StringComparer.Ordinal);

    /// <summary>Calls that didn't answer in time, by client name.</summary>
    public Dictionary<string, long> HungByClient { get; } = new(StringComparer.Ordinal);

    /// <summary>How late the harness's own scheduling was (only where the client was free and on time to begin).</summary>
    public LoadHistogram HarnessLate { get; } = new();

    public long Actions { get; set; }
    public long LateActions { get; set; }

    /// <summary>The harness fell behind its own schedule, so the timings can't be blamed on the server.</summary>
    public bool HarnessOverloaded { get; set; }
    public string? OverloadReason { get; set; }

    /// <summary>What happened that isn't a measurement: events that ran, events that couldn't, the state put back.</summary>
    public List<string> Notes { get; } = [];

    /// <summary>What the server reported about itself (null: not asked).</summary>
    public ServerFigures? Server { get; set; }

    /// <summary>What each slot's server reported, when the run used more than one slot (the first slot's is also <see cref="Server"/>); empty for one slot.</summary>
    public Dictionary<int, ServerFigures> SlotServers { get; } = [];

    public string? CsvPath { get; set; }
    public long CsvRows { get; set; }
}
