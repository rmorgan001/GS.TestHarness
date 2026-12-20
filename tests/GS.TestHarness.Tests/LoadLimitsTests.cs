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
        foreach (var axis in new[] { "ra", "dec" })
        {
            Assert.Equal(50, set.Limits.Single(l => l.Id == $"pulse-dispatch-typical-{axis}").Percentile);   // each axis is judged the same way
            Assert.Equal(12, set.Limits.Single(l => l.Id == $"pulse-dispatch-typical-{axis}").Max);
            Assert.Equal(5, set.Limits.Single(l => l.Id == $"pulse-dispatch-spread-{axis}").Max);
        }
        Assert.DoesNotContain("pulse-dispatch-p99", ids);
    }

    [Theory]
    [InlineData(10.75, 11.9)]   // 10% more is 11.825, rounded up to a tenth
    [InlineData(5, 6)]          // 10% is only 0.5 ms, so 1 ms more
    [InlineData(40, 44)]
    public void A_baselines_limit_is_ten_percent_or_a_millisecond_above_it_whichever_is_more(double typical, double limit)
        => Assert.Equal(limit, LoadLimitSet.LimitFromBaseline(typical));

    private static ServerFigures Baseline(double? raP50, double? decP50) => new()
    {
        Last = new ServerSample
        {
            Pulses = new PulseFigures
            {
                Ra = raP50 is { } r ? new PulseAxisFigures { Dispatch = new Spread { P50 = r, P99 = r + 0.5 } } : null,
                Dec = decP50 is { } d ? new PulseAxisFigures { Dispatch = new Spread { P50 = d, P99 = d + 0.5 } } : null
            }
        }
    };

    private static LoadLimitSet BuiltIn()
        => LoadLimitSet.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestFiles", "Load", "limits.json")), "limits.json", "built-in").Set!;

    [Fact]
    public void A_baseline_sets_each_axis_from_its_own_figure_and_says_where_it_came_from()
    {
        var set = BuiltIn();
        var (based, changed) = set.WithBaseline(Baseline(0.65, 10.75), "1-RLT0200", sameScenario: false);
        Assert.Equal(2, changed);
        Assert.Equal(5, based.Limits.Single(l => l.Id == "pulse-dispatch-typical-ra").Max);       // 0.65 ms is under the floor
        Assert.Contains("floor of 5 ms", based.Limits.Single(l => l.Id == "pulse-dispatch-typical-ra").Title);
        Assert.Equal(11.9, based.Limits.Single(l => l.Id == "pulse-dispatch-typical-dec").Max);   // 10.75 ms plus 10%
        Assert.Contains("1-RLT0200", based.Limits.Single(l => l.Id == "pulse-dispatch-typical-dec").Title);
        Assert.Contains("baseline 1-RLT0200", based.Origin);
        Assert.Equal(12, set.Limits.Single(l => l.Id == "pulse-dispatch-typical-dec").Max);        // the original is not changed
        var others = new[] { "pulse-dispatch-typical-ra", "pulse-dispatch-typical-dec" };
        Assert.Equal(set.Limits.Where(l => !others.Contains(l.Id)).Select(l => (l.Id, l.Max)), based.Limits.Where(l => !others.Contains(l.Id)).Select(l => (l.Id, l.Max)));
    }

    [Fact]
    public void An_axis_the_baseline_didnt_measure_keeps_its_limit_and_a_baseline_with_neither_changes_nothing()
    {
        var (onlyDec, one) = BuiltIn().WithBaseline(Baseline(null, 8), "1-RLT0200", sameScenario: false);
        Assert.Equal(1, one);
        Assert.Equal(12, onlyDec.Limits.Single(l => l.Id == "pulse-dispatch-typical-ra").Max);
        Assert.Equal(9.0, onlyDec.Limits.Single(l => l.Id == "pulse-dispatch-typical-dec").Max);   // 8 ms plus 1 ms (10% is only 0.8)
        var (same, none) = BuiltIn().WithBaseline(Baseline(null, null), "1-RLT0200");
        Assert.Equal(0, none);
        Assert.DoesNotContain("baseline", same.Origin);
    }

    [Fact]
    public void A_baseline_of_another_scenario_leaves_the_spread_and_worst_limits_as_they_were_and_says_so()
    {
        var (based, changed) = BuiltIn().WithBaseline(Baseline(0.65, 10.75), "1-RLT0200", sameScenario: false);
        Assert.Equal(2, changed);   // the typical limits only
        Assert.Equal(5, based.Limits.Single(l => l.Id == "pulse-dispatch-spread-dec").Max);
        Assert.Equal(20, based.Limits.Single(l => l.Id == "pulse-dispatch-max").Max);
        Assert.Contains("need a baseline of this scenario", based.Origin);
    }

    [Fact]
    public void A_baseline_of_the_same_scenario_sets_the_spread_and_worst_limits_from_its_own_figures()
    {
        // Dec: p50 10.75, p99 19.15 (spread 8.4), worst 21.7. RA: p50 0.65, p99 3.9 (spread 3.25), worst 5.4.
        var figures = new ServerFigures
        {
            Last = new ServerSample
            {
                Pulses = new PulseFigures
                {
                    Ra = new PulseAxisFigures { Dispatch = new Spread { P50 = 0.65, P99 = 3.9, Max = 5.4 } },
                    Dec = new PulseAxisFigures { Dispatch = new Spread { P50 = 10.75, P99 = 19.15, Max = 21.7 } }
                }
            }
        };
        var (based, changed) = BuiltIn().WithBaseline(figures, "1-RLT0206", sameScenario: true);
        Assert.Equal(5, changed);   // typical RA and Dec, spread RA and Dec, worst
        Assert.Equal(9.4, based.Limits.Single(l => l.Id == "pulse-dispatch-spread-dec").Max);    // 8.4 ms plus 1 ms
        Assert.Equal(5, based.Limits.Single(l => l.Id == "pulse-dispatch-spread-ra").Max);       // 3.25 ms is under the floor
        Assert.Equal(23.9, based.Limits.Single(l => l.Id == "pulse-dispatch-max").Max);          // the worst of the two axes, 21.7 ms, plus 10%
        Assert.DoesNotContain("keep their defaults", based.Origin);
    }

    [Theory]
    [InlineData(2, 5, "floor")]        // 2.2 ms is below what the plan allows: never stricter than 5 ms
    [InlineData(10.75, 11.9, "")]
    [InlineData(60, 25, "ceiling")]    // a bad baseline can't make the limit outrageous
    public void A_baselines_limit_is_kept_between_the_floor_and_the_ceiling(double typical, double limit, string kept)
    {
        var row = BuiltIn().WithBaseline(Baseline(typical, typical), "1-RLT0200").Set.Limits.Single(l => l.Id == "pulse-dispatch-typical-dec");
        Assert.Equal(limit, row.Max);
        if (kept.Length == 0) Assert.DoesNotContain("kept to", row.Title);
        else Assert.Contains($"kept to the {kept}", row.Title);
    }

    [Fact]
    public void An_informational_limit_shows_its_figure_and_never_fails_but_a_missing_figure_is_still_not_measured()
    {
        var set = LoadLimitSet.Parse("""
            { "limits": [ { "id": "pulse", "title": "Pulse", "members": ["PulseGuide"], "percentile": 100, "max": 15, "informational": true },
                          { "id": "other", "title": "Other", "members": ["Altitude"], "percentile": 100, "max": 15, "informational": true } ] }
            """, "limits.json", "built-in").Set!;
        var rows = set.Evaluate("S3", [Row("PulseGuide", 40)], true);
        Assert.Equal(LoadLimitRow.Info, rows.Single(r => r.Id == "pulse").Status);          // 40 ms is over 15, and it is not a failure
        Assert.Contains("40", rows.Single(r => r.Id == "pulse").Measured);
        Assert.Equal(LoadLimitRow.NotMeasured, rows.Single(r => r.Id == "other").Status);
    }

    [Fact]
    public void The_built_in_spread_and_worst_dispatch_limits_are_informational_and_the_typical_ones_are_not()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestFiles", "Load", "limits.json");
        var set = LoadLimitSet.Parse(File.ReadAllText(path), "limits.json", "built-in").Set!;
        foreach (var id in new[] { "pulse-dispatch-spread-ra", "pulse-dispatch-spread-dec", "pulse-dispatch-max" })
            Assert.True(set.Limits.Single(l => l.Id == id).Informational, id);
        foreach (var id in new[] { "pulse-dispatch-typical-ra", "pulse-dispatch-typical-dec" })
            Assert.False(set.Limits.Single(l => l.Id == id).Informational, id);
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
