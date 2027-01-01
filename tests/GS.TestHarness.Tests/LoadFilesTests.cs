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

/// <summary>The Load test's files: built-in ones, the user's own copies, and which wins.</summary>
public sealed class LoadFilesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gs-harness-loadfiles-" + Guid.NewGuid().ToString("N"));
    private string BuiltIn => Path.Combine(_root, "app", "TestFiles", "Load");
    private string User => Path.Combine(_root, "Documents", "Load");

    private void Write(string folder, string name, string text = "{}")
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, name), text);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [Fact]
    public void A_built_in_file_is_found_and_says_so()
    {
        Write(BuiltIn, "S5.json");
        var file = new LoadFiles(BuiltIn, User).Find("S5.json");
        Assert.Equal(LoadFileOrigin.BuiltIn, file!.Origin);
        Assert.Equal("built-in", file.OriginText);
        Assert.Equal(Path.Combine(BuiltIn, "S5.json"), file.Path);
    }

    [Fact]
    public void A_users_copy_replaces_the_built_in_file_of_the_same_name()
    {
        Write(BuiltIn, "limits.json", "built-in");
        Write(User, "LIMITS.json", "mine");
        var file = new LoadFiles(BuiltIn, User).Find("limits.json");
        // Windows file names don't care about case.
        Assert.Equal(LoadFileOrigin.User, file!.Origin);
        Assert.Equal("your copy", file.OriginText);
        Assert.Equal("mine", File.ReadAllText(file.Path));
    }

    [Fact]
    public void A_users_new_scenario_is_listed_with_the_built_in_ones_once_each_by_name()
    {
        Write(BuiltIn, "S1.json");
        Write(BuiltIn, "S2.json");
        Write(BuiltIn, "README.txt");
        Write(User, "S2.json");
        Write(User, "mine.json");
        var list = new LoadFiles(BuiltIn, User).List();
        Assert.Equal(["mine.json", "S1.json", "S2.json"], list.Select(f => f.Name));
        Assert.Equal(LoadFileOrigin.User, list.Single(f => f.Name == "S2.json").Origin);
        Assert.Equal(LoadFileOrigin.BuiltIn, list.Single(f => f.Name == "S1.json").Origin);
    }

    [Fact]
    public void Missing_folders_and_files_find_nothing_and_make_no_folder()
    {
        var files = new LoadFiles(BuiltIn, User);
        Assert.Null(files.Find("S5.json"));
        Assert.Empty(files.List());
        Assert.False(Directory.Exists(User));
    }

    [Theory]
    [InlineData("")]
    [InlineData("..\\secret.json")]
    [InlineData("sub/S5.json")]
    [InlineData("C:\\Windows\\win.ini")]
    public void A_name_that_isnt_just_a_file_name_finds_nothing(string name)
    {
        Write(BuiltIn, "S5.json");
        Assert.Null(new LoadFiles(BuiltIn, User).Find(name));
    }

    [Fact]
    public void The_usual_places_are_the_apps_TestFiles_and_Load_beside_the_reports_folder()
    {
        var files = LoadFiles.For(new ReportStore(Path.Combine(_root, "Documents", "Reports")));
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "TestFiles", "Load"), files.BuiltInFolder);
        Assert.Equal(Path.Combine(_root, "Documents", "Load"), files.UserFolder);
    }
}
