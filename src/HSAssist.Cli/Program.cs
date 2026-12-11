using System.Diagnostics;
using HSAssist.Cli;
using System.Globalization;
using HSAssist.Core.Drums;
using HSAssist.Core.Inference;
using HSAssist.Core.Pipeline;

var arguments = CommandLine.Parse(args);
if (arguments.Command == "osu")
    return OsuCommands.Run(arguments, Paths.FindRepositoryRoot());
if (arguments.Command == "bench-noise")
{
    Commands.BenchNoise(arguments.GetOrNull("kick"), arguments.GetOrNull("snare"), arguments.GetOrNull("hat"), arguments.GetOrNull("out"));
    return 0;
}
if (arguments.Command == "bench-sounds")
{
    Commands.BenchSounds(arguments.GetOrNull("kick"), arguments.GetOrNull("snare"), arguments.GetOrNull("hat"));
    return 0;
}
if (arguments.Command == "sounds")
{
    foreach (string folder in arguments.Positional)
        Commands.Sounds(folder, arguments.GetOrNull("cut") is { } cut ? double.Parse(cut, CultureInfo.InvariantCulture) : null,
                        arguments.GetOrNull("library"));
    return 0;
}

if (arguments.Command is null or "help" || (arguments.Positional.Count == 0 && arguments.Command is not ("bench-autofill" or "bench-autofill-real")))
{
    Console.WriteLine("""
        HSAssist M0: song in, beat grid, drum stems and drum MIDI out.

        Usage:
          hsassist beats <audio>... [options]   Beat grid only (plus a click-track WAV to check by ear)
          hsassist drums <audio>... [options]   Full drum pipeline
          hsassist score <truth.mid> <song output folder>... [--bars 17-32]
                                                Score runs against a hand-corrected drums.mid
          hsassist bench-noise [--kick f] [--snare f] [--hat f] [--out results.csv]
                                                Sample fit against noise swept across the spectrum
          hsassist bench-sounds [--kick f] [--snare f] [--hat f]
                                                Clip grouping against volume automation and noise
          hsassist sounds <song output folder>... [--cut h] [--library dir]
                                                Group the drum stem's hits by sound (writes sounds/)
          hsassist bench-autofill [--kick f] [--clap f] [--hat f] [--windows 31:51,31:61] [--reuse-stems]
                                                Placement + autofill on a song with known hits:
                                                kick/clap/hat F before and after
          hsassist bench-autofill-real [--items items.json] [--stems dir] [--datasets mdb,star] [--window 30]
                                                The same on annotated real recordings (MDB/STAR Drums)

        Options:
          --out <dir>        Output root (default: out/ in the repository)
          --models <dir>     Model folder (default: models/ in the repository)
          --device cuda|cpu  Inference device (default: cuda)
          --shifts <n>       Random-shift passes per separator (default: 1)
          --drum-models <m>  Drum-stem ensemble, id=weight list
                             (default: htdemucs_ft_drums=1,bs_roformer_sw=1)
          --kit <id>         Kit splitter: drumsep6 (default) or drumsep
          --transcriber <t>  adtof_kit (ADTOF confirmed by kit onsets, default) or kit_onsets
          --quantize <mode>  auto (steady tempo only, default), on, off
          --refine <file>    v2 sample refinement settings for every song (default: each song's
                             refine.json in its output folder, if there is one)
          --reuse-stems      Reuse drums.wav and kit_*.wav from the last run (skips separation)
        """);
    return arguments.Command is "help" ? 0 : 1;
}

if (arguments.Command == "score")
{
    // score <truth.mid> <song output folder>... [--bars 17-32]
    Commands.Score(arguments.Positional[0], arguments.Positional.Skip(1).ToList(), arguments.GetOrNull("bars"));
    return 0;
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

DrumPipeline? pipeline = null;
if (arguments.Command is "drums" or "bench-autofill")
{
    var ensemble = arguments.Get("drum-models", $"{ModelCatalog.HtDemucsDrums}=1,{ModelCatalog.BsRoformerSw}=1")
        .Split(',', StringSplitOptions.RemoveEmptyEntries)
        .Select(part => part.Split('='))
        .ToDictionary(kv => kv[0].Trim(), kv => kv.Length > 1 ? double.Parse(kv[1], CultureInfo.InvariantCulture) : 1.0);
    var quantize = Enum.Parse<QuantizeMode>(arguments.Get("quantize", "auto"), ignoreCase: true);
    var catalog = new ModelCatalog(settings.ModelsDirectory, new OnnxSessionFactory(settings.Device));
    pipeline = new DrumPipeline(
        catalog,
        new DrumPipelineOptions(ensemble, arguments.Get("kit", ModelCatalog.DrumSep6), settings.Shifts, new QuantizeOptions(quantize)),
        catalog.CreateTranscriber(arguments.Get("transcriber", ModelCatalog.AdtofKitTranscriber)));
}

if (arguments.Command == "bench-autofill-real")
{
    Commands.BenchAutofillReal(settings,
        arguments.Get("items", @"X:\dev\HSAssist-experiments\items.json"),
        arguments.Get("stems", @"X:\dev\HSAssist-experiments\run\stems"),
        arguments.Get("datasets", "mdb,star").Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet(),
        double.Parse(arguments.Get("window", "30"), CultureInfo.InvariantCulture),
        new HSAssist.Core.Refinement.AutofillOptions(
            Neighbours: int.Parse(arguments.Get("neighbours", "5")),
            MinShare: double.Parse(arguments.Get("min-share", "0.9"), CultureInfo.InvariantCulture),
            AddShare: double.Parse(arguments.Get("add-share", "0.95"), CultureInfo.InvariantCulture),
            AddFactor: double.Parse(arguments.Get("add-factor", "1.0"), CultureInfo.InvariantCulture)),
        arguments.GetOrNull("quiet") is not null);
    return 0;
}
if (arguments.Command == "bench-autofill")
{
    Commands.BenchAutofill(settings, pipeline!, arguments.GetOrNull("kick"), arguments.GetOrNull("clap"), arguments.GetOrNull("hat"),
                           arguments.GetOrNull("windows"), arguments.GetOrNull("reuse-stems") == "true");
    pipeline!.Dispose();
    return 0;
}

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
            case "drums":
                Commands.Drums(audioPath, settings, pipeline!, arguments.GetOrNull("refine"), arguments.GetOrNull("reuse-stems") == "true");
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
pipeline?.Dispose();
Console.WriteLine($"Done in {total.Elapsed.TotalSeconds:F1} s{(failures > 0 ? $", {failures} failed" : "")}.");
return failures == 0 ? 0 : 1;
