using System.Diagnostics;
using HSAssist.Cli;
using System.Globalization;
using HSAssist.Core.Drums;
using HSAssist.Core.Inference;
using HSAssist.Core.Pipeline;

var arguments = CommandLine.Parse(args);
if (arguments.Command == "osu")
    return OsuCommands.Run(arguments, Paths.FindRepositoryRoot());
if (arguments.Command is null or "help" || arguments.Positional.Count == 0)
{
    Console.WriteLine("""
        HSAssist command line: beat grids and osu! research.

        Usage:
          hsassist beats <audio>... [options]   Beat grid only (plus a click-track WAV to check by ear)
          hsassist osu ...                      osu! mapset tools (hsassist osu help)

        Options:
          --out <dir>        Output root (default: out/ in the repository)
          --models <dir>     Model folder (default: models/ in the repository)
          --device cuda|cpu  Inference device (default: cuda)
          --shifts <n>       Random-shift passes per separator (default: 1)
        """);
    return arguments.Command is "help" ? 0 : 1;
}

string repo = Paths.FindRepositoryRoot();
var device = arguments.Get("device", "cuda") == "cpu" ? InferenceDevice.Cpu : InferenceDevice.Cuda;
if (device == InferenceDevice.Cuda)
{
    foreach (string folder in NativeLibrarySetup.AddGpuLibraryFolders())
        Console.WriteLine($"GPU libraries: {folder}");
}

var settings = new RunSettings(
    ModelsDirectory: arguments.Get("models", Path.Combine(repo, "models")),
    OutputRoot: arguments.Get("out", Path.Combine(repo, "out")),
    Device: device,
    Shifts: int.Parse(arguments.Get("shifts", "1")));

var total = Stopwatch.StartNew();
int failures = 0;
foreach (string audioPath in arguments.Positional)
{
    try
    {
        switch (arguments.Command)
        {
            case "beats":
                Commands.Beats(audioPath, settings);
                break;
            default:
                Console.Error.WriteLine($"Unknown command '{arguments.Command}'.");
                return 1;
        }
    }
    catch (Exception ex) when (arguments.Positional.Count > 1)
    {
        // In a batch, report and carry on with the next song.
        failures++;
        Console.Error.WriteLine($"FAILED {audioPath}: {ex}");
        // The live view can scroll the message away, so keep it next to the song's outputs too.
        string folder = Paths.SongOutputFolder(settings.OutputRoot, audioPath);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "error.txt"), ex.ToString());
    }
}
Console.WriteLine($"Done in {total.Elapsed.TotalSeconds:F1} s{(failures > 0 ? $", {failures} failed" : "")}.");
return failures == 0 ? 0 : 1;
