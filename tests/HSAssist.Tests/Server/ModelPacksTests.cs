using HSAssist.Core.Inference;
using HSAssist.Core.Packs;
using HSAssist.Core.Pipeline;
using HSAssist.Core.Platform;
using HSAssist.Server;

namespace HSAssist.Tests.Server;

public sealed class ModelPacksTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hsassist-models-" + Guid.NewGuid().ToString("N"));

    public ModelPacksTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Touch(string folder, string id, string file)
    {
        string dir = Path.Combine(_root, folder, id);
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, file);
        File.WriteAllBytes(path, [1]);
        return path;
    }

    [Fact]
    public void A_model_is_found_in_the_program_folder_or_in_a_downloaded_pack()
    {
        Touch("program", "htdemucs_ft_drums", "htdemucs_ft_drums.onnx");
        Touch("downloaded", "drumsep6", "drumsep_mdx23c_6stem.onnx");
        var catalog = new ModelCatalog([Path.Combine(_root, "program"), Path.Combine(_root, "downloaded")], new OnnxSessionFactory(InferenceDevice.Cpu));
        Assert.True(catalog.Has(ModelCatalog.HtDemucsDrums));
        Assert.True(catalog.Has(ModelCatalog.DrumSep6));
        Assert.False(catalog.Has(ModelCatalog.BsRoformerSw));
        Assert.False(catalog.Has(ModelCatalog.BeatThis));          // both its files are needed
        Touch("program", "beat_this", "beat_this_final0.onnx");
        Assert.False(catalog.Has(ModelCatalog.BeatThis));
        Touch("program", "beat_this", "mel-filterbank.bin");
        Assert.True(catalog.Has(ModelCatalog.BeatThis));
    }

    [Fact]
    public void A_missing_model_names_its_id_and_the_first_place_looked()
    {
        var catalog = new ModelCatalog([Path.Combine(_root, "program")], new OnnxSessionFactory(InferenceDevice.Cpu));
        var e = Assert.Throws<ModelMissingException>(() => catalog.CreateSeparator(ModelCatalog.BsRoformerSw));
        Assert.Equal(ModelCatalog.BsRoformerSw, e.ModelId);
        Assert.Contains(Path.Combine(_root, "program", "bs_roformer_sw"), e.Message);
        Assert.IsAssignableFrom<FileNotFoundException>(e);
    }

    private AppState State(PackManifest packs)
    {
        string install = Path.Combine(_root, "install");
        Directory.CreateDirectory(install);
        File.WriteAllText(Path.Combine(install, PackManifest.FileName), packs.ToJson());
        return new AppState(AppPaths.ForInstall(install, Path.Combine(_root, "local"), Path.Combine(_root, "docs")), []);
    }

    [Fact]
    public void A_pack_model_missing_says_which_pack_to_download_and_a_shipped_one_says_to_reinstall()
    {
        var pack = new PackInfo("kit-split", "Kit-split pack", "", PackInfo.Models, [new PackFile("drumsep6/drumsep_mdx23c_6stem.onnx", 1, "00", [])]);
        var state = State(new PackManifest(1, [pack]));
        string kit = state.MissingModelMessage(new ModelMissingException(ModelCatalog.DrumSep6, "x"));
        Assert.Contains("Kit-split pack", kit);
        Assert.Contains("Settings > Components", kit);
        string shipped = state.MissingModelMessage(new ModelMissingException(ModelCatalog.HtDemucsDrums, "x"));
        Assert.Contains("Reinstalling", shipped);
        Assert.DoesNotContain("FileNotFound", kit + shipped);
    }

    [Fact]
    public void Opening_a_song_without_its_models_fails_with_the_friendly_message_not_the_exception_text()
    {
        var state = State(new PackManifest(1, []));
        string song = Path.Combine(_root, "song.wav");
        HSAssist.Core.Audio.AudioFile.WriteWav(song, new HSAssist.Core.Audio.AudioBuffer(8000, [new float[8000], new float[8000]]));
        var job = state.NewProject(song);
        for (int i = 0; i < 400 && !job.Finished; i++) Thread.Sleep(25);
        Assert.True(job.Finished);
        Assert.NotNull(job.Error);
        Assert.Contains("Reinstalling HSAssist", job.Error);
        Assert.DoesNotContain(".onnx", job.Error);
    }
}
