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

namespace GS.TestHarness.Tests;

public sealed class LoadBuiltInScenarioTests
{
    private static string Folder => Path.Combine(AppContext.BaseDirectory, "TestFiles", "Load");

    public static IEnumerable<object[]> Files => Directory.GetFiles(Folder, "*.json").Where(f => !f.EndsWith("limits.json")).Select(f => new object[] { Path.GetFileName(f) });

    [Theory]
    [MemberData(nameof(Files))]
    public async Task Every_built_in_scenario_file_can_be_run(string file)
    {
        var (scenario, problems) = await LoadScenarios.LoadAsync(Path.Combine(Folder, file));
        Assert.Empty(problems);
        Assert.Equal(Path.GetFileNameWithoutExtension(file), scenario!.Id);
    }

    [Fact]
    public void The_performance_plans_scenarios_are_all_there()
    {
        var names = Directory.GetFiles(Folder, "*.json").Select(Path.GetFileNameWithoutExtension).ToHashSet();
        foreach (var id in new[] { "S1", "S2", "S3", "S4", "S5", "S6", "S7", "S8", "S10", "S11", "S12", "S13", "S14", "S15", "P1", "P2", "P3", "P4", "P5" })
            Assert.Contains(id, names); // S9 (cold start) is a reboot, not a run
    }
}
