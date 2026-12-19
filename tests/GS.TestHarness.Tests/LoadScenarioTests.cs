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
using Xunit;

namespace GS.TestHarness.Tests;

/// <summary>Scenario files: the built-in ones load, and one that can't be run is refused with every reason.</summary>
public class LoadScenarioTests
{
    private static string Builtin => Path.Combine(AppContext.BaseDirectory, "TestFiles", "Load");

    private const string Good = """
        {
          "id": "T1", "name": "Test", "minutes": 2,
          "clients": [ { "name": "reader", "count": 2, "read": ["RightAscension"], "hz": 5 } ],
          "needs": { "motion": false, "mount": "simulator" }
        }
        """;

    private static IReadOnlyList<string> Problems(string json) => LoadScenarios.Parse(json).Problems;

    /// <summary>The good scenario with one field replaced.</summary>
    private static string With(string from, string to) => Good.Replace(from, to);

    [Fact]
    public async Task Every_built_in_scenario_file_loads_and_passes_its_own_checks()
    {
        var files = Directory.GetFiles(Builtin, "*.json").Where(f => !Path.GetFileName(f).Equals("limits.json", StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.NotEmpty(files);
        foreach (var file in files)
        {
            var (scenario, problems) = await LoadScenarios.LoadAsync(file);
            Assert.True(problems.Count == 0, string.Join("; ", problems));
            // A built-in scenario is named by its file: S5.json holds S5.
            Assert.Equal(Path.GetFileNameWithoutExtension(file), scenario!.Id);
        }
    }

    [Fact]
    public async Task S5_is_the_guiding_storm()
    {
        var (s, problems) = await LoadScenarios.LoadAsync(Path.Combine(Builtin, "S5.json"));
        Assert.Empty(problems);
        Assert.Equal("Guiding storm", s!.Name);
        Assert.Equal(TimeSpan.FromMinutes(15), s.Length);
        Assert.Equal(TimeSpan.FromMilliseconds(100), s.Poll.Server!.Value.Value);
        Assert.Equal([1, 2, 3, 4, 5, 6], s.Slots); // the plan's S5 is six slots
        Assert.Equal(3, s.Clients.Count);
        Assert.Equal(6, s.Clients.Single(c => c.Name == "guider").Count);
        Assert.Equal(2, s.Clients.Single(c => c.Name == "planetarium").Count); // slews on two slots
        var guider = s.Clients.Single(c => c.Name == "guider");
        Assert.Equal(TimeSpan.FromSeconds(1), guider.Pulse!.Every.Value);
        Assert.Equal([50, 500], guider.Pulse.Ms);
        Assert.Equal(TimeSpan.FromSeconds(60), s.Clients.Single(c => c.Name == "planetarium").Slew!.Every.Value);
        Assert.Empty(s.Events);
        Assert.True(s.Needs.Motion);
    }

    [Fact]
    public void A_good_scenario_has_no_problems_and_comments_and_trailing_commas_are_allowed()
    {
        Assert.Empty(Problems(Good));
        Assert.Empty(Problems(With("\"minutes\": 2,", "\"minutes\": 2, // two minutes\n")));
        Assert.Empty(Problems(With("\"hz\": 5 }", "\"hz\": 5, }")));
    }

    [Theory]
    [InlineData("100ms", 100)]
    [InlineData("1s", 1000)]
    [InlineData("1.5s", 1500)]
    [InlineData("5m", 300_000)]
    [InlineData("2H", 7_200_000)]
    public void Times_are_written_with_their_unit(string text, double ms)
    {
        Assert.True(LoadDuration.TryParse(text, out var d));
        Assert.Equal(ms, d.Value.TotalMilliseconds);
    }

    [Theory]
    [InlineData("15")]
    [InlineData("0s")]
    [InlineData("-1s")]
    [InlineData("soon")]
    [InlineData("")]
    public void A_time_without_a_unit_or_not_above_zero_is_refused(string text)
        => Assert.False(LoadDuration.TryParse(text, out _));

    [Fact]
    public void Everything_wrong_is_reported_at_once()
    {
        var problems = Problems("""
            {
              "id": "", "name": "", "minutes": 0, "slots": [7],
              "clients": [
                { "name": "a", "count": 0, "read": ["NoSuchThing"], "hz": 500 },
                { "name": "A", "count": 1, "read": ["Slewing"] },
                { "name": "g", "pulse": { "every": "1s", "axes": "up", "ms": [500, 50] } },
                { "name": "", "count": 1 }
              ],
              "events": [ { "at": "1s", "client": "ghost", "do": "drop" }, { "at": "1s", "client": "g", "do": "stall" }, { "at": "1s", "client": "a", "do": "explode" } ],
              "load": { "cpu": 200 },
              "needs": { "motion": false, "mount": "tractor" }
            }
            """);
        Assert.Contains(problems, p => p.Contains("\"id\" is needed"));
        Assert.Contains(problems, p => p.Contains("\"name\" is needed"));
        Assert.Contains(problems, p => p.Contains("\"minutes\""));
        Assert.Contains(problems, p => p.Contains("\"slots\""));
        Assert.Contains(problems, p => p.Contains("two clients are called"));
        Assert.Contains(problems, p => p.Contains("\"count\""));
        Assert.Contains(problems, p => p.Contains("NoSuchThing"));
        Assert.Contains(problems, p => p.Contains("\"hz\""));
        Assert.Contains(problems, p => p.Contains("\"pulse.axes\""));
        Assert.Contains(problems, p => p.Contains("\"pulse.ms\""));
        Assert.Contains(problems, p => p.Contains("needs.motion"));
        Assert.Contains(problems, p => p.Contains("no client \"ghost\""));
        Assert.Contains(problems, p => p.Contains("could leave it moving"));
        Assert.Contains(problems, p => p.Contains("\"do\" is one of"));
        Assert.Contains(problems, p => p.Contains("\"load.cpu\""));
        Assert.Contains(problems, p => p.Contains("\"needs.mount\""));
        Assert.Contains(problems, p => p.Contains("every client needs a \"name\""));
    }

    [Theory]
    [InlineData("\"read\": [\"RightAscension\"]", "\"read\": [\"rightascension\"]", true)] // names aren't case-sensitive
    [InlineData("\"hz\": 5", "\"hz\": 0", false)]
    [InlineData("\"hz\": 5", "\"hz\": 101", false)]
    [InlineData("\"read\": [\"RightAscension\"], \"hz\": 5", "\"read\": [\"RightAscension\"]", false)] // reads need a rate
    [InlineData("\"minutes\": 2", "\"minutes\": 0.5", true)]
    [InlineData("\"mount\": \"simulator\"", "\"mount\": \"real\"", true)]
    public void Field_rules(string from, string to, bool ok)
        => Assert.Equal(ok, Problems(With(from, to)).Count == 0);

    [Fact]
    public void An_event_must_fall_inside_the_run_and_a_prompt_needs_text()
    {
        var late = With("\"needs\"", "\"events\": [ { \"at\": \"3m\", \"client\": \"reader\", \"do\": \"reconnect\" } ], \"needs\"");
        Assert.Contains(Problems(late), p => p.Contains("inside the run"));
        var prompt = With("\"needs\"", "\"events\": [ { \"at\": \"1m\", \"do\": \"prompt\" } ], \"needs\"");
        Assert.Contains(Problems(prompt), p => p.Contains("\"text\""));
        var ok = With("\"needs\"", "\"events\": [ { \"at\": \"1m\", \"do\": \"prompt\", \"text\": \"Unplug the lead\" } ], \"needs\"");
        Assert.Empty(Problems(ok));
    }

    [Fact]
    public void A_misspelt_field_is_refused_not_ignored()
        => Assert.Contains(Problems(With("\"minutes\"", "\"minuts\"")), p => p.Contains("minuts"));

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("null")]
    public void A_file_that_isnt_a_scenario_is_refused(string text)
        => Assert.NotEmpty(Problems(text));

    [Fact]
    public async Task A_missing_file_is_refused_with_its_name()
    {
        var (s, problems) = await LoadScenarios.LoadAsync(Path.Combine(Path.GetTempPath(), "gs-no-such-scenario.json"));
        Assert.Null(s);
        Assert.Contains("gs-no-such-scenario.json", Assert.Single(problems));
    }
}
