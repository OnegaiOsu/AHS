using HSAssist.Core.Inference;

namespace HSAssist.Cli;

/// <summary>Minimal parser: <c>command positional... --name value --flag</c>.</summary>
public sealed class CommandLine
{
    private readonly Dictionary<string, string> _options = new(StringComparer.OrdinalIgnoreCase);

    public string? Command { get; private set; }
    public List<string> Positional { get; } = [];

    public static CommandLine Parse(string[] args)
    {
        var result = new CommandLine();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith("--", StringComparison.Ordinal))
            {
                // A flag without a value (last argument, or followed by another option) means "true".
                bool hasValue = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal);
                result._options[args[i][2..]] = hasValue ? args[++i] : "true";
            }
            else if (result.Command is null)
                result.Command = args[i];
            else
                result.Positional.Add(args[i]);
        }
        return result;
    }

    public string Get(string name, string fallback) => _options.TryGetValue(name, out var value) ? value : fallback;
    public string? GetOrNull(string name) => _options.TryGetValue(name, out var value) ? value : null;
}

public sealed record RunSettings(string ModelsDirectory, string OutputRoot, InferenceDevice Device, int Shifts);

public static class Paths
{
    /// <summary>The folder holding HSAssist.sln, searched upwards from the executable.</summary>
    public static string FindRepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "HSAssist.sln")))
                return dir.FullName;
        return Directory.GetCurrentDirectory();
    }

    /// <summary>Output folder per song, named after the song's folder (osu! folders name the song).</summary>
    public static string SongOutputFolder(string outputRoot, string audioPath)
    {
        string? folder = Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(audioPath)));
        if (string.IsNullOrEmpty(folder))
            folder = Path.GetFileNameWithoutExtension(audioPath);   // a file at a drive root
        string name = string.Concat(folder.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        return Path.Combine(outputRoot, name);
    }
}
