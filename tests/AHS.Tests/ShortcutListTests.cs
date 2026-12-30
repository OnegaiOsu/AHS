using System.Text.RegularExpressions;

namespace HSAssist.Tests;

/// <summary>
/// The in-app shortcut list (Shortcuts.cs) names, for each entry, the code that handles its keys. Every one of those
/// pieces of code must still exist in the desktop sources, so a binding that is removed or renamed cannot stay listed.
/// </summary>
public sealed partial class ShortcutListTests
{
    private static string DesktopFolder()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "HSAssist.sln"))) return Path.Combine(dir.FullName, "src", "HSAssist.Desktop");
        throw new DirectoryNotFoundException("HSAssist.sln not found above the test folder.");
    }

    [GeneratedRegex("\"((?:[^\"\\\\]|\\\\.)*)\"")]
    private static partial Regex Literal();

    private static string Unescape(string s) => s.Replace("\\\"", "\"").Replace("\\\\", "\\");

    private static List<(string Keys, string[] Bound)> Entries()
    {
        var entries = new List<(string, string[])>();
        foreach (string line in File.ReadAllLines(Path.Combine(DesktopFolder(), "Shortcuts.cs")))
        {
            string t = line.Trim();
            if (!t.StartsWith("E(\"", StringComparison.Ordinal)) continue;
            var literals = Literal().Matches(t).Select(m => Unescape(m.Groups[1].Value)).ToList();
            entries.Add((literals[0], literals.Skip(2).ToArray()));
        }
        return entries;
    }

    [Fact]
    public void The_list_is_read_whole()
    {
        var entries = Entries();
        Assert.True(entries.Count > 40, $"only {entries.Count} entries found");
        Assert.Contains(entries, e => e.Keys == "G");
        Assert.Contains(entries, e => e.Keys == "Space");
    }

    [Fact]
    public void Every_listed_key_is_handled_by_code_that_still_exists()
    {
        string folder = DesktopFolder();
        var sources = Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") && Path.GetFileName(f) != "Shortcuts.cs")
            .Select(File.ReadAllText).ToList();
        var missing = new List<string>();
        foreach (var (keys, bound) in Entries())
            foreach (string code in bound)
                if (!sources.Any(s => s.Contains(code, StringComparison.Ordinal))) missing.Add($"{keys}: {code}");
        Assert.True(missing.Count == 0, "listed keys whose handling code is gone:\n" + string.Join("\n", missing));
    }

    [Fact]
    public void No_key_is_listed_twice_and_the_removed_features_are_not_listed()
    {
        var keys = Entries().Select(e => e.Keys).ToList();
        Assert.Equal(keys.Count, keys.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        string list = File.ReadAllText(Path.Combine(DesktopFolder(), "Shortcuts.cs"));
        Assert.DoesNotContain("ghost", list, StringComparison.OrdinalIgnoreCase);
    }
}
