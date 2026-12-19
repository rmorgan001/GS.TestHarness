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

namespace GS.TestHarness.Services;

/// <summary>The top tabs: the conformance test (with Run, Reports and Recommendations under it),
/// the ConformU Debug Log Test and the options.</summary>
public enum RunPageTab
{
    /// <summary>A full compliance check.</summary>
    Conformance,

    /// <summary>Following up a ConformU log.</summary>
    ConformU,

    /// <summary>The Load test: a scenario's clients timed against the server.</summary>
    Load,

    /// <summary>What a run may do, and how long it waits.</summary>
    Options,

    /// <summary>How much each test matters (its own page, test-weights, not a panel of the Run page).</summary>
    Weights
}

/// <summary>
/// The Run tab's state for the browser tab's session: the sub-tab shown and the ConformU log dropped on it, so both
/// are still there after looking at a report and coming back.
/// </summary>
public sealed class RunPageState
{
    /// <summary>The largest ConformU log accepted: a full run's debug log is a few MB; this leaves plenty of room.</summary>
    public const long MaxBytes = 200L * 1024 * 1024;

    /// <summary>The tab or the log changed: the layout's top tabs (and the ConformU count on them) follow it.</summary>
    public event Action? Changed;

    public RunPageTab Tab
    {
        get;
        set { if (field == value) return; field = value; Changed?.Invoke(); }
    } = RunPageTab.Conformance;

    public ConformULog? Log
    {
        get;
        set { field = value; Changed?.Invoke(); }
    }

    /// <summary>
    /// The run group (its first report's ID, see <see cref="RunGroups"/>) that Reviews and Summary show, chosen on the Reports tab; null
    /// for the default, the newest run of each device.
    /// </summary>
    public string? GroupId
    {
        get;
        set { if (field == value) return; field = value; Changed?.Invoke(); }
    }

    /// <summary>
    /// Where the ConformU Debug Log Test's own pages live: conformu/reports and conformu/recommendations. The address
    /// says which test's runs a page shows, so a reload, a reconnect or a link opened on its own can't mix them.
    /// </summary>
    public const string ConformUPrefix = "conformu/";

    /// <summary>Whether the page at this base-relative address is one of the ConformU Debug Log Test's own.</summary>
    public static bool IsConformUPage(string relativePath)
        => relativePath.StartsWith(ConformUPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Where the Load test's own pages live: load/reports.</summary>
    public const string LoadPrefix = "load/";

    /// <summary>Whether the page at this base-relative address is one of the Load test's own.</summary>
    public static bool IsLoadPage(string relativePath)
        => relativePath.StartsWith(LoadPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Which test's page the address is: the Load test's, the ConformU Debug Log Test's, or else the conformance check's.</summary>
    public static TestKind KindOfPage(string relativePath)
        => IsLoadPage(relativePath) ? TestKind.Load : IsConformUPage(relativePath) ? TestKind.ConformU : TestKind.Conformance;

    /// <summary>The top tab a test's pages are under.</summary>
    public static RunPageTab TabOf(TestKind kind)
        => kind switch { TestKind.Load => RunPageTab.Load, TestKind.ConformU => RunPageTab.ConformU, _ => RunPageTab.Conformance };

    /// <summary>The address prefix of a test's own pages: "", "conformu/" or "load/".</summary>
    public static string PrefixOf(TestKind kind) => kind switch { TestKind.Load => LoadPrefix, TestKind.ConformU => ConformUPrefix, _ => "" };

    /// <summary>A test's name, as the tabs and lists say it.</summary>
    public static string NameOf(TestKind kind)
        => kind switch { TestKind.Load => "Load test", TestKind.ConformU => "ConformU Debug Log Test", _ => "ASCOM Conformance Check" };

    /// <summary>The runs a test's own pages show.</summary>
    public static List<RunReport> Shown(IEnumerable<RunReport> runs, TestKind kind)
        => [.. runs.Where(r => r.Kind == kind)];

    // The Load panel's choices, kept for the browser tab's session like the ConformU log.

    /// <summary>The scenario picked on the Load tab (its file name without .json), or null for the first.</summary>
    public string? LoadScenario { get; set; }

    /// <summary>Overrides the scenario's length, in minutes (null: its own).</summary>
    public int? LoadMinutes { get; set; }

    /// <summary>Scales the scenario's client counts.</summary>
    public int LoadClients { get; set; } = 1;

    /// <summary>The load generators: CPU share (0 = the scenario's), disk, Defender scan; and the USB topology for the PC information.</summary>
    public int LoadCpu { get; set; }
    public bool LoadDisk { get; set; }
    public bool LoadDefender { get; set; }
    public string LoadUsb { get; set; } = "";
    public string LoadEmulator { get; set; } = "";
    public string LoadCameras { get; set; } = "";

    /// <summary>GS.Mounts slots to load, such as "1,2,3" (blank: the scenario's).</summary>
    public string LoadSlots { get; set; } = "";

    /// <summary>
    /// The runs Reports and Recommendations show: each test's own. Under the ConformU Debug Log Test only ConformU
    /// runs (the ones that followed up a log); under the ASCOM Conformance Check only its runs.
    /// </summary>
    public static List<RunReport> Shown(IEnumerable<RunReport> runs, bool conformU)
        => Shown(runs, conformU ? TestKind.ConformU : TestKind.Conformance);

    /// <summary>A ConformU Debug Log Test run (it followed up a ConformU log), not a full ASCOM Conformance Check.</summary>
    public static bool IsConformU(RunReport r) => r.ConformULog is not null;

    /// <summary>Why the last ConformU file couldn't be read, or null.</summary>
    public string? Error { get; set; }
}
