using System.Text.RegularExpressions;

namespace AHS.Tests.Updates;

/// <summary>What Setup's script says about a computer that has 0.2.3, whose program was HSAssist.exe.</summary>
public sealed class InstallerTests
{
    private static readonly string Repository = Above();
    private static readonly string Script = File.ReadAllText(Path.Combine(Repository, "installer", "AHS.iss"));

    private static string Above()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "AHS.sln"))) return dir.FullName;
        throw new DirectoryNotFoundException("AHS.sln not found above the test folder.");
    }

    private static string[] Section(string name) =>
        Regex.Match(Script, $@"^\[{name}\]\r?\n(.*?)(?=^\[\w+\]\r?$)", RegexOptions.Multiline | RegexOptions.Singleline).Groups[1].Value
            .Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0 && line[0] is not (';' or '#')).ToArray();

    [Fact]
    public void It_finds_the_copy_0_2_3_put_there()
    {
        Assert.Contains("#define AppId \"{6B1E5E0A-3A5C-4E57-9C6F-5B2D0B7C1A41}\"", Script);
        Assert.Contains("AppId={{#AppId}", Section("Setup"));
        // An update goes where the copy is, whatever a new install would be called.
        Assert.DoesNotContain(Section("Setup"), line => line.StartsWith("UsePreviousAppDir", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>All that Setup 0.1.0 to 0.2.3 installed under the old name.</summary>
    [Theory]
    [InlineData(@"HSAssist.exe")]
    [InlineData(@"HSAssist.dll")]
    [InlineData(@"HSAssist.deps.json")]
    [InlineData(@"HSAssist.runtimeconfig.json")]
    [InlineData(@"HSAssist.Core.dll")]
    [InlineData(@"HSAssist.Osu.dll")]
    [InlineData(@"HSAssist.Plugins.dll")]
    [InlineData(@"HSAssist.Server.dll")]
    [InlineData(@"HSAssist.PluginHost.exe")]
    [InlineData(@"HSAssist.PluginHost.deps.json")]
    [InlineData(@"HSAssist.PluginHost.runtimeconfig.json")]
    [InlineData(@"pluginhost\HSAssist.PluginHost.exe")]
    [InlineData(@"pluginhost\HSAssist.PluginHost.dll")]
    [InlineData(@"pluginhost\HSAssist.PluginHost.deps.json")]
    [InlineData(@"pluginhost\HSAssist.PluginHost.runtimeconfig.json")]
    [InlineData(@"pluginhost\HSAssist.Plugins.dll")]
    public void An_update_leaves_nothing_of_the_old_program(string file) =>
        Assert.Contains($@"Type: files; Name: ""{{app}}\{file}""", Section("InstallDelete"));

    [Fact]
    public void Nothing_but_the_old_programs_files_and_shortcuts_is_removed() =>
        Assert.All(Section("InstallDelete"), line =>
        {
            Assert.Contains("HSAssist", line);
            Assert.DoesNotContain("*", line);
            Assert.Matches("^Type: (files|dirifempty); ", line);
        });

    [Fact]
    public void Shortcuts_and_the_start_after_an_update_go_to_the_new_program()
    {
        Assert.Equal(4, Section("Icons").Concat(Section("Run")).Count(line => line.Contains(@"Filename: ""{app}\AHS.exe""")));
        Assert.All(Section("Icons").Concat(Section("Run")), line => Assert.DoesNotContain("HSAssist", line));
        // The Start menu's folder has the new name, also after an update.
        Assert.Contains("DefaultGroupName=AHS", Section("Setup"));
        Assert.Contains("UsePreviousGroup=no", Section("Setup"));
    }

    [Fact]
    public void The_program_is_called_as_the_installer_expects()
    {
        Assert.Contains("<AssemblyName>AHS</AssemblyName>", File.ReadAllText(Path.Combine(Repository, "src", "AHS.Desktop", "AHS.Desktop.csproj")));
        Assert.True(File.Exists(Path.Combine(Repository, "src", "AHS.PluginHost", "AHS.PluginHost.csproj")));
    }
}
