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

/// <summary>The Load test's limits: the file, and how a run's figures are judged by them.</summary>
public sealed class LoadLimitsTests
{
    private static LoadMemberRow Row(string member, double p99, double max = 0, long calls = 100)
        => new(member, calls, 0, 0, p99 / 2, p99 * 0.8, p99, max == 0 ? p99 : max, 0, 0, 0, 0);

    private static LoadLimitSet Set(string json = """
        { "limits": [
            { "id": "prop", "title": "Property", "members": ["properties"], "percentile": 99, "max": 10, "samePc": true },
            { "id": "pulse", "title": "Pulse", "members": ["PulseGuide"], "percentile": 100, "max": 15 },
            { "id": "cpu", "title": "CPU", "source": "process", "percentile": 0, "max": 25, "unit": "%" },
            { "id": "cold", "title": "Cold", "scenarios": ["S9"], "max": 15 } ] }
        """) => LoadLimitSet.Parse(json, "limits.json", "built-in").Set!;

    [Fact]
    public void The_built_in_limits_file_is_valid_and_has_the_specs_limits()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestFiles", "Load", "limits.json");
        var (set, problems) = LoadLimitSet.Parse(File.ReadAllText(path), "limits.json", "built-in");
        Assert.Empty(problems);
        var ids = set!.Limits.Select(l => l.Id).ToList();
        Assert.Contains("property-get", ids);
        Assert.Contains("pulseguide-call", ids);
        Assert.Equal(10, set.Limits.Single(l => l.Id == "property-get").Max);
        Assert.Equal(100, set.Limits.Single(l => l.Id == "pulseguide-call").Max);
        Assert.Equal(50, set.Limits.Single(l => l.Id == "pulse-dispatch-typical").Percentile);
        Assert.Equal(5, set.Limits.Single(l => l.Id == "pulse-dispatch-spread").Max);
    }

    [Theory]
    [InlineData(10.75, 11.9)]   // 10% more is 11.825, rounded up to a tenth
    [InlineData(5, 6)]          // 10% is only 0.5 ms, so 1 ms more
    [InlineData(40, 44)]
    public void A_baselines_limit_is_ten_percent_or_a_millisecond_above_it_whichever_is_more(double typical, double limit)
        => Assert.Equal(limit, LoadLimitSet.LimitFromBaseline(typical));

    [Fact]
    public void A_baseline_sets_only_the_typical_dispatch_limit_and_says_where_it_came_from()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestFiles", "Load", "limits.json");
        var set = LoadLimitSet.Parse(File.ReadAllText(path), "limits.json", "built-in").Set!;
        var based = set.WithBaseline(10.75, "1-RLT0200");
        Assert.Equal(11.9, based.Limits.Single(l => l.Id == "pulse-dispatch-typical").Max);
        Assert.Contains("1-RLT0200", based.Limits.Single(l => l.Id == "pulse-dispatch-typical").Title);
        Assert.Contains("baseline 1-RLT0200", based.Origin);
        Assert.Equal(12, set.Limits.Single(l => l.Id == "pulse-dispatch-typical").Max); // the original is not changed
        Assert.Equal(set.Limits.Where(l => l.Id != "pulse-dispatch-typical").Select(l => (l.Id, l.Max)),
            based.Limits.Where(l => l.Id != "pulse-dispatch-typical").Select(l => (l.Id, l.Max)));
    }

    [Theory]
    [InlineData(2, 5, "floor")]        // 2.2 ms is below what the plan allows: never stricter than 5 ms
    [InlineData(10.75, 11.9, "")]
    [InlineData(60, 25, "ceiling")]    // a bad baseline can't make the limit outrageous
    public void A_baselines_limit_is_kept_between_the_floor_and_the_ceiling(double typical, double limit, string kept)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestFiles", "Load", "limits.json");
        var row = LoadLimitSet.Parse(File.ReadAllText(path), "limits.json", "built-in").Set!.WithBaseline(typical, "1-RLT0200")
            .Limits.Single(l => l.Id == "pulse-dispatch-typical");
        Assert.Equal(limit, row.Max);
        if (kept.Length == 0) Assert.DoesNotContain("kept to", row.Title);
        else Assert.Contains($"kept to the {kept}", row.Title);
    }

    [Fact]
    public void A_floor_above_the_ceiling_is_refused()
        => Assert.Contains("baselineMin", LoadLimitSet.Parse("""{ "limits": [ { "id": "a", "max": 1, "baselineMin": 9, "baselineMax": 3 } ] }""", "x.json", "built-in").Problems[0]);

    [Fact]
    public void A_file_with_problems_is_refused_with_every_one()
    {
        var (set, problems) = LoadLimitSet.Parse("""
            { "limits": [ { "id": "a", "max": 0, "percentile": 42, "source": "moon" }, { "id": "a", "max": 1 } ] }
            """, "x.json", "your file");
        Assert.Null(set);
        Assert.Contains(problems, p => p.Contains("max must be more than 0"));
        Assert.Contains(problems, p => p.Contains("percentile 42"));
        Assert.Contains(problems, p => p.Contains("source \"moon\""));
        Assert.Contains(problems, p => p.Contains("different"));
        Assert.NotEmpty(LoadLimitSet.Parse("{ nonsense", "x.json", "built-in").Problems);
        Assert.NotEmpty(LoadLimitSet.Parse("""{ "limits": [ { "id": "a", "max": 1, "bogus": 1 } ] }""", "x.json", "built-in").Problems);
    }

    [Fact]
    public void A_figure_over_its_limit_fails_the_worst_member_is_named_and_methods_are_not_properties()
    {
        var rows = Set().Evaluate("S5", [Row("RightAscension", 4), Row("Declination", 12), Row("PulseGuide", 9, max: 14), Row("SlewToCoordinatesAsync", 300)], clientOnServerPc: true);
        var prop = rows.Single(r => r.Id == "prop");
        Assert.Equal(LoadLimitRow.Fail, prop.Status);
        Assert.Equal("12 ms (Declination)", prop.Measured); // the slew is a method: its 300 ms isn't a property get
        Assert.Equal("p99 ≤ 10 ms", prop.Limit);
        Assert.Equal(LoadLimitRow.Pass, rows.Single(r => r.Id == "pulse").Status);
        Assert.Equal("max ≤ 15 ms", rows.Single(r => r.Id == "pulse").Limit);
    }

    [Fact]
    public void A_limit_with_no_data_is_not_measured_never_a_pass()
    {
        var rows = Set().Evaluate("S5", [Row("RightAscension", 4)], clientOnServerPc: false);
        Assert.Equal(LoadLimitRow.NotMeasured, rows.Single(r => r.Id == "prop").Status);   // the client isn't on the server's PC
        Assert.Equal(LoadLimitRow.NotMeasured, rows.Single(r => r.Id == "pulse").Status);  // no PulseGuide calls
        var cpu = rows.Single(r => r.Id == "cpu");
        Assert.Equal(LoadLimitRow.NotMeasured, cpu.Status);
        Assert.Equal("≤ 25 %", cpu.Limit);
        Assert.DoesNotContain(rows, r => r.Id == "cold"); // S9's only
        Assert.Contains(Set().Evaluate("S9", [], true), r => r.Id == "cold");
    }

    [Fact]
    public void Same_pc_means_a_com_driver_or_this_machine()
    {
        Assert.True(LoadLimitSet.IsSamePc(new TestTarget { Codebase = Codebase.GSMounts, ProgId = "ASCOM.GS.Mount1.Telescope" }));
        Assert.True(LoadLimitSet.IsSamePc(new TestTarget { Codebase = Codebase.GreenSwampAlpaca, Host = "localhost" }));
        Assert.True(LoadLimitSet.IsSamePc(new TestTarget { Codebase = Codebase.GreenSwampAlpaca, Host = Environment.MachineName }));
        Assert.False(LoadLimitSet.IsSamePc(new TestTarget { Codebase = Codebase.GreenSwampAlpaca, Host = "192.168.1.50" }));
    }
}
