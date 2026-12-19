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

/// <summary>Where a Load file came from.</summary>
public enum LoadFileOrigin
{
    /// <summary>Shipped with the app, in <c>TestFiles\Load</c> beside it.</summary>
    BuiltIn,

    /// <summary>The user's own, in <c>Documents\GS.TestHarness\Load</c>: it replaced a built-in file of the same name, or is new.</summary>
    User
}

/// <summary>A scenario or limits file found by <see cref="LoadFiles"/>.</summary>
public sealed record LoadFile(string Name, string Path, LoadFileOrigin Origin)
{
    /// <summary>"built-in" or "your copy", for the report: it says which file a run used.</summary>
    public string OriginText => Origin == LoadFileOrigin.User ? "your copy" : "built-in";
}

/// <summary>
/// Finds the Load test's files (scenarios and the limits file). The built-in ones ship beside the app; the install folder
/// may not be writable, so a file the user edits or adds lives in <c>Documents\GS.TestHarness\Load</c> (beside the Reports
/// folder), and one there with the same file name replaces the built-in one.
/// </summary>
public sealed class LoadFiles(string builtInFolder, string userFolder)
{
    public string BuiltInFolder { get; } = builtInFolder;
    public string UserFolder { get; } = userFolder;

    /// <summary>The usual places: the app's own <c>TestFiles\Load</c>, and <c>Load</c> beside the reports folder.</summary>
    public static LoadFiles For(ReportStore store)
        => new(Path.Combine(AppContext.BaseDirectory, "TestFiles", "Load"), Path.Combine(store.SettingsFolder, "Load"));

    /// <summary>The file with this name (such as "S5.json" or "limits.json"): the user's copy if there is one, else the built-in one; null if neither.</summary>
    public LoadFile? Find(string name)
    {
        // A name only: it can't reach a file elsewhere.
        if (name.Length == 0 || name != Path.GetFileName(name)) return null;
        var user = Path.Combine(UserFolder, name);
        if (File.Exists(user)) return new LoadFile(name, user, LoadFileOrigin.User);
        var builtIn = Path.Combine(BuiltInFolder, name);
        return File.Exists(builtIn) ? new LoadFile(name, builtIn, LoadFileOrigin.BuiltIn) : null;
    }

    /// <summary>Every file matching <paramref name="pattern"/> ("*.json"), the user's copy winning over a built-in of the same name, by name.</summary>
    public IReadOnlyList<LoadFile> List(string pattern = "*.json")
    {
        var found = new Dictionary<string, LoadFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var (folder, origin) in new[] { (BuiltInFolder, LoadFileOrigin.BuiltIn), (UserFolder, LoadFileOrigin.User) })
        {
            if (!Directory.Exists(folder)) continue;
            foreach (var path in Directory.EnumerateFiles(folder, pattern, SearchOption.TopDirectoryOnly))
                found[Path.GetFileName(path)] = new LoadFile(Path.GetFileName(path), path, origin);
        }
        return [.. found.Values.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)];
    }
}
