using System.Text.Json;
using AHS.Core.Platform;
using AHS.Core.Refinement;
using AHS.Plugins;
using AHS.Server;

namespace AHS.Tests.Server;

/// <summary>What AHS 0.2.3 and earlier left on a computer is found where it is and stays there.</summary>
public sealed class OldNameTests : IDisposable
{
    /// <summary>The app's name up to 0.2.3.</summary>
    private const string Old = "HSAssist";

    private readonly string _root = Directory.CreateTempSubdirectory("ahs-old-name-").FullName;
    private string Local => Path.Combine(_root, "Local");
    private string Documents => Path.Combine(_root, "Documents");
    private string Program => Path.Combine(_root, "Program");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static string Write(string text, params string[] path)
    {
        string file = Path.Combine(path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
        return file;
    }

    /// <summary>The folders as 0.2.3 has them after some use.</summary>
    private void Setup023()
    {
        Write("""{"theme":"dark","sampleFolders":["D:\\Samples"]}""", Local, Old, "settings.json");
        Write("""{"version":1,"folders":[],"modules":[]}""", Local, Old, "plugins.json");
        Write("model", Local, Old, "models", "bs_roformer_sw", "model.onnx");
        Write("gpu", Local, Old, "gpu", "cudnn64_9.dll");
        Write("{}", Documents, Old, "Projects", "Song", RefineFile.DefaultName);
    }

    [Fact]
    public void Settings_components_caches_and_projects_of_0_2_3_are_found_where_they_are()
    {
        Setup023();
        string[] before = Directory.GetFileSystemEntries(_root, "*", SearchOption.AllDirectories);

        var paths = AppPaths.ForInstall(Program, Local, Documents);

        string data = Path.Combine(Local, Old);
        Assert.Equal(data, paths.DataDir);
        Assert.Equal(Path.Combine(data, "cache"), paths.CacheDir);
        Assert.Equal(Path.Combine(data, "models"), paths.DownloadedModelsDir);
        Assert.Equal(Path.Combine(data, "gpu"), paths.DownloadedGpuDir);
        Assert.Contains(paths.ModelDirs, folder => File.Exists(Path.Combine(folder, "bs_roformer_sw", "model.onnx")));
        Assert.Contains(paths.GpuDirs, folder => File.Exists(Path.Combine(folder, "cudnn64_9.dll")));
        Assert.True(File.Exists(Path.Combine(paths.ProjectsDir, "Song", RefineFile.DefaultName)));
        Assert.Equal(before, Directory.GetFileSystemEntries(_root, "*", SearchOption.AllDirectories));       // nothing moved, nothing new
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Without_anything_of_0_2_3_the_folders_have_the_new_name(bool emptyOnes)
    {
        if (emptyOnes)
        {
            Directory.CreateDirectory(Path.Combine(Local, Old));
            Directory.CreateDirectory(Path.Combine(Documents, Old, "Projects"));
        }
        var paths = AppPaths.ForInstall(Program, Local, Documents);
        Assert.Equal(Path.Combine(Local, "AHS"), paths.DataDir);
        Assert.Equal(Path.Combine(Documents, "AHS", "Projects"), paths.ProjectsDir);
    }

    [Fact]
    public void Settings_and_projects_are_looked_for_each_on_its_own()
    {
        Setup023();
        Directory.Delete(Path.Combine(Documents, Old), recursive: true);
        var paths = AppPaths.ForInstall(Program, Local, Documents);
        Assert.Equal(Path.Combine(Local, Old), paths.DataDir);
        Assert.Equal(Path.Combine(Documents, "AHS", "Projects"), paths.ProjectsDir);
    }

    [Fact]
    public void Projects_of_0_2_3_are_listed()
    {
        Setup023();
        Write("", Documents, Old, "Projects", "Song", "audio.mp3");

        var listed = new AppState(AppPaths.ForInstall(Program, Local, Documents), []).SavedProjects();

        Assert.Equal(Path.Combine(Documents, Old, "Projects", "Song"), Assert.Single(listed).Folder);
    }

    /// <summary>The settings, the list of plug-ins and the rest go together, wherever a test instance or an old folder has them.</summary>
    [Fact]
    public void The_settings_and_the_list_of_plug_ins_are_in_one_folder()
    {
        Assert.Equal(AppPaths.SettingsDir, AppSettings.Folder);
        Assert.Equal(Path.Combine(AppPaths.SettingsDir, "plugins.json"), PluginScanner.DefaultCachePath);
    }

    [Fact]
    public void A_built_in_effect_saved_by_0_2_3_is_read()
    {
        string json = $$"""{"id":"u1","path":"native:utility","classId":"","name":"Utility","vendor":"{{Old}}","state":"{}"}""";
        var device = JsonSerializer.Deserialize<ChainDevice>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.True(LaneChain.IsNative(device));
    }
}
