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

using ASCOM.Common.DeviceInterfaces;
using GS.TestHarness.Engine;
using Xunit;

namespace GS.TestHarness.Tests;

/// <summary>The pre-motion gate as the Load test uses it: before any group has run, with one client connected, before the load clients start.</summary>
public class LoadGateTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static CheckContext Context(ITelescopeSession session, IReadOnlyList<CheckResult>? earlier = null)
        => new(session, new TestTarget(), EngineTests.Everything, SourceLocator.None, _ => { }, CancellationToken.None, earlier);

    [Fact]
    public async Task A_quiet_mount_with_nothing_found_yet_raises_no_warnings()
    {
        await using var session = new DirectSession(new FakeTelescope());
        await session.ConnectClientAsync(Timeout);
        Assert.Empty(await MotionGate.EvaluateAsync(Context(session), unattended: true, requireReads: true));
    }

    [Fact]
    public async Task A_mount_already_slewing_is_warned_about_before_any_load_starts()
    {
        await using var session = new DirectSession(new FakeTelescope());
        await session.ConnectClientAsync(Timeout);
        await session.RunAsync(t => t.MoveAxis(TelescopeAxis.Primary, 1), Timeout);
        var warnings = await MotionGate.EvaluateAsync(Context(session), unattended: true, requireReads: true);
        Assert.Contains(warnings, w => w.Contains("already slewing"));
    }

    [Fact]
    public async Task Findings_made_earlier_still_count()
    {
        var earlier = new List<CheckResult>
        {
            new() { Id = "Properties.UTCDate.Read", Group = "Properties", Member = "UTCDate", Outcome = Outcome.Fail, Message = "UTCDate is hours out." }
        };
        await using var session = new DirectSession(new FakeTelescope());
        await session.ConnectClientAsync(Timeout);
        Assert.Contains(await MotionGate.EvaluateAsync(Context(session, earlier), unattended: true), w => w.Contains("hours out"));
    }

    [Fact]
    public async Task A_mount_that_cant_be_read_is_silent_unless_the_reads_are_required()
    {
        // Not connected: the reads fail. The conformance run has its own findings for that, so the gate says nothing.
        await using var session = new DirectSession(new FakeTelescope());
        Assert.Empty(await MotionGate.EvaluateAsync(Context(session), unattended: true));

        // A Load run has no findings yet, so a gate that couldn't look must say so, not pass.
        var warnings = await MotionGate.EvaluateAsync(Context(session), unattended: true, requireReads: true);
        var warning = Assert.Single(warnings);
        Assert.Contains("couldn't read", warning);
        Assert.Contains("Slewing", warning);
    }
}
