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
/// The names of GS.Mounts' COM classes: a slot's telescope driver is <c>ASCOM.GS.Mount{N}.Telescope</c> (the device type ends it, as ASCOM's
/// tools expect) and its mount API <c>GS.Mount{N}.MountApi</c>. The names builds before 2026-12-01 used are not used.
/// </summary>
public static partial class GsMountsNames
{
    [GeneratedRegex(@"^ASCOM\.GS\.Mount(\d+)\.Telescope$", RegexOptions.IgnoreCase)]
    private static partial Regex Current();

    /// <summary>The slot a GS.Mounts telescope ProgID is for, or null if it isn't one.</summary>
    public static int? SlotOf(string progId)
    {
        var m = Current().Match(progId.Trim());
        return m.Success && int.TryParse(m.Groups[1].Value, out var slot) ? slot : null;
    }

    public static bool IsDriver(string progId) => SlotOf(progId) is not null;

    /// <summary>The ProgID of another slot's driver.</summary>
    public static string DriverFor(int slot) => $"ASCOM.GS.Mount{slot}.Telescope";

    /// <summary>The ProgID of a driver's mount API, or none if it isn't a GS.Mounts driver.</summary>
    public static IReadOnlyList<string> ApiProgIds(string driverProgId)
        => SlotOf(driverProgId) is { } slot ? [$"GS.Mount{slot}.MountApi"] : [];
}
