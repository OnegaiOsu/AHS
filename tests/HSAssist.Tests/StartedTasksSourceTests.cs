using System.Text.RegularExpressions;

namespace HSAssist.Tests;

/// <summary>
/// Work that nobody waits for starts through Studio.Start or Studio.Background, which say what goes wrong in it. An error in a task that is
/// simply let go is never seen: a click that does nothing, and says nothing.
/// </summary>
public sealed partial class StartedTasksSourceTests
{
    /// <summary>A task let go: a call whose result goes nowhere, or a continuation of a Task.Run that nobody holds.</summary>
    [GeneratedRegex(@"(?<![\w,(] )(?<![\w,(])_ = (?!new\b|await\b)(?<call>[\w.]+(?:\(|\s+switch\b))|^\s*(?<call>Task\.(?:Run|Factory\.StartNew)\()", RegexOptions.Multiline)] private static partial Regex LetGo();

    private static IEnumerable<string> In(string source) => LetGo().Matches(source).Select(m => m.Groups["call"].Value).Where(c => !c.EndsWith(".TryParse(", StringComparison.Ordinal));

    [Fact]
    public void No_task_in_the_app_is_let_go_with_its_errors()
    {
        var found = TextSizeSourceTests.Sources().Where(s => s.File.EndsWith(".cs", StringComparison.Ordinal)).SelectMany(s => In(s.Text).Select(call => $"{s.File}: {call}")).ToList();
        // The helper itself.
        Assert.Equal(["Studio.cs: Run("], found);
    }

    [Theory]
    [InlineData("button.Click += (_, _) => _ = Rename(lane);", "Rename(")]
    [InlineData("        _ = Task.Run(() =>", "Task.Run(")]
    [InlineData("        Task.Run(() => Read(path));", "Task.Run(")]
    [InlineData("if (key == Key.F2) _ = _studio.Updates.CheckAsync();", "_studio.Updates.CheckAsync(")]
    [InlineData("button.Click += (_, _) => _ = updater.State switch", "updater.State switch")]
    public void One_that_is_let_go_is_found(string source, string call) => Assert.Equal([call], In(source));

    [Theory]
    [InlineData("_ = long.TryParse(text, out n);")]
    [InlineData("var found = await Task.Run(() => Read(path));")]
    [InlineData("_studio.Start(() => Rename(lane));")]
    [InlineData("_closing = Task.Run(Work);")]
    public void What_somebody_looks_after_is_not(string source) => Assert.Empty(In(source));
}
