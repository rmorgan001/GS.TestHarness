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

using System.Text.RegularExpressions;

namespace GS.TestHarness.Engine;

/// <summary>
/// The names of GS.Mounts' COM classes. A slot's telescope driver is <c>ASCOM.GS.Mount{N}.Telescope</c> (builds since 2026-12-01; the
/// device type ends it, as ASCOM's tools expect) and its mount API <c>GS.Mount{N}.MountApi</c>. Earlier builds called them
/// <c>ASCOM.GS.Mounts.Telescope{N}</c> and <c>GS.Mounts.MountApi{N}</c>; both are understood here, and a slot's name keeps the style it was given.
/// </summary>
public static partial class GsMountsNames
{
    [GeneratedRegex(@"^ASCOM\.GS\.Mount(\d+)\.Telescope$", RegexOptions.IgnoreCase)]
    private static partial Regex Current();

    [GeneratedRegex(@"^ASCOM\.GS\.Mounts\.Telescope(\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex Earlier();

    /// <summary>The slot a GS.Mounts telescope ProgID is for, or null if it isn't one.</summary>
    public static int? SlotOf(string progId)
    {
        var m = Current().Match(progId.Trim());
        if (!m.Success) m = Earlier().Match(progId.Trim());
        return m.Success && int.TryParse(m.Groups[1].Value, out var slot) ? slot : null;
    }

    public static bool IsDriver(string progId) => SlotOf(progId) is not null;

    /// <summary>The same style of ProgID for another slot.</summary>
    public static string DriverFor(string progId, int slot)
        => Earlier().IsMatch(progId.Trim()) ? $"ASCOM.GS.Mounts.Telescope{slot}" : $"ASCOM.GS.Mount{slot}.Telescope";

    /// <summary>The mount API ProgIDs to try for a driver, the one of its own style first; empty if it isn't a GS.Mounts driver.</summary>
    public static IReadOnlyList<string> ApiProgIds(string driverProgId)
    {
        if (SlotOf(driverProgId) is not { } slot) return [];
        return Earlier().IsMatch(driverProgId.Trim()) ? [$"GS.Mounts.MountApi{slot}", $"GS.Mount{slot}.MountApi"] : [$"GS.Mount{slot}.MountApi", $"GS.Mounts.MountApi{slot}"];
    }
}
