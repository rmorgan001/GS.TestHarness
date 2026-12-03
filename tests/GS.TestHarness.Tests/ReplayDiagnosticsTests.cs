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

using GS.TestHarness.Engine;
using GS.TestHarness.Engine.Checks;

namespace GS.TestHarness.Tests;

/// <summary>
/// Tier 2 for a lost connection and for calls that hung: both run the tier 1 checks again, for the members involved,
/// to see whether it happens again and at which call.
/// </summary>
public class ReplayDiagnosticsTests
{
    private static readonly RunOptions Quick = EngineTests.Everything with { CallTimeoutSeconds = 1 };

    private static RunOptions TierTwo(RunReport first, string area, RunOptions? options = null)
    {
        var next = Tiers.Next(first);
        Assert.NotNull(next);
        Assert.Contains(area, next.Members);
        return Tiers.Options(options ?? EngineTests.Everything, next with { Members = [area] });
    }

    private static Task<RunReport> Dies() => EngineTests.RunAsync(new FakeTelescope(Defect.ServerDiesAtFirstSlew));

    [Fact]
    public async Task A_lost_connection_records_the_call_that_failed()
    {
        var report = await Dies();
        var lost = Assert.Single(report.Results, r => r.Id == "Motion.CommunicationLost");
        Assert.Matches(@"(?m)^Call: \S", lost.Actual);
    }

    [Fact]
    public async Task A_server_that_dies_again_is_a_failure_naming_the_call()
    {
        var first = await Dies();
        var report = await EngineTests.RunAsync(new FakeTelescope(Defect.ServerDiesAtFirstSlew),
            TierTwo(first, AreaDiagnostics.LostConnection), followsUp: first);
        var found = Assert.Single(report.Results, r => r.Id == "Diagnose.LostConnection");
        Assert.Equal(Outcome.Fail, found.Outcome);
        Assert.Contains("Call: ", found.Actual);
        Assert.NotNull(found.Fix);
        Assert.True(report.CommunicationLost);
        // The replayed checks' own findings aren't the diagnosis's.
        Assert.DoesNotContain(report.Results, r => r.Group == "Motion" && r.Id != "Motion.CommunicationLost");
    }

    [Fact]
    public async Task A_server_that_survives_the_same_checks_is_only_information()
    {
        var first = await Dies();
        var report = await EngineTests.RunAsync(new FakeTelescope(), TierTwo(first, AreaDiagnostics.LostConnection), followsUp: first);
        var found = Assert.Single(report.Results, r => r.Id == "Diagnose.LostConnection");
        Assert.Equal(Outcome.Info, found.Outcome);
        Assert.False(report.CommunicationLost);
        Assert.DoesNotContain(report.Results, r => r.Group == "Motion");
    }

    /// <summary>Reports saved before the call was recorded: all the checks that were running are run again.</summary>
    [Fact]
    public async Task A_report_without_the_call_runs_the_whole_group_again()
    {
        var first = await Dies();
        var i = first.Results.FindIndex(r => r.Id == "Motion.CommunicationLost");
        first.Results[i] = first.Results[i] with { Actual = "Last call: COMException: The remote procedure call failed." };
        var report = await EngineTests.RunAsync(new FakeTelescope(Defect.ServerDiesAtFirstSlew),
            TierTwo(first, AreaDiagnostics.LostConnection), followsUp: first);
        Assert.Equal(Outcome.Fail, Assert.Single(report.Results, r => r.Id == "Diagnose.LostConnection").Outcome);
    }

    [Fact]
    public async Task A_loss_while_moving_isnt_replayed_with_motion_off()
    {
        var first = await Dies();
        var report = await EngineTests.RunAsync(new FakeTelescope(Defect.ServerDiesAtFirstSlew),
            TierTwo(first, AreaDiagnostics.LostConnection, EngineTests.Everything with { AllowMotion = false }), followsUp: first);
        var found = Assert.Single(report.Results, r => r.Id == "Diagnose.LostConnection");
        Assert.Equal(Outcome.Skipped, found.Outcome);
        Assert.Contains("Move the mount", found.Message);
    }

    [Fact]
    public async Task A_call_that_hangs_again_is_a_failure_naming_the_member()
    {
        var first = await EngineTests.RunAsync(new FakeTelescope(Defect.UnknownActionHangs), Quick);
        var report = await EngineTests.RunAsync(new FakeTelescope(Defect.UnknownActionHangs),
            TierTwo(first, AreaDiagnostics.Hangs, Quick), followsUp: first);
        var found = Assert.Single(report.Results, r => r.Id == "Diagnose.Hangs");
        Assert.Equal(Outcome.Fail, found.Outcome);
        Assert.Contains("Action", found.Message);
        Assert.NotNull(found.Fix);
        Assert.DoesNotContain(report.Results, r => r.Group == "Common");
    }

    [Fact]
    public async Task A_call_that_answers_this_time_is_only_information()
    {
        var first = await EngineTests.RunAsync(new FakeTelescope(Defect.UnknownActionHangs), Quick);
        var report = await EngineTests.RunAsync(new FakeTelescope(), TierTwo(first, AreaDiagnostics.Hangs, Quick), followsUp: first);
        Assert.Equal(Outcome.Info, Assert.Single(report.Results, r => r.Id == "Diagnose.Hangs").Outcome);
    }
}
