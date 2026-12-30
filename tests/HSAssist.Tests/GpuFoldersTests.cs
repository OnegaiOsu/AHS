using HSAssist.Core.Inference;

namespace HSAssist.Tests;

/// <summary>The graphics card's files are found through this process's PATH: their folders stand first in it, once.</summary>
[Collection("Alone")]
public sealed class GpuFoldersTests
{
    [Fact]
    public void They_stand_first_in_PATH_and_only_once_however_often_they_are_added()
    {
        string before = Environment.GetEnvironmentVariable("PATH")!, root = Path.Combine(Path.GetTempPath(), $"gpu-{Guid.NewGuid():N}");
        try
        {
            // Two packs, the later name first.
            string[] packs = [Path.Combine(root, "b"), Path.Combine(root, "a")];
            foreach (string pack in packs) File.WriteAllText(Path.Combine(Directory.CreateDirectory(pack).FullName, "cudart64_13.dll"), "");
            var folders = NativeLibrarySetup.AddGpuLibraryFolders(gpuPackFolders: packs);
            Assert.Equal(packs, folders.Take(2));
            string once = Environment.GetEnvironmentVariable("PATH")!;
            Assert.Equal($"{string.Join(';', folders)};{before}", once);

            // Each project window of the tests adds them again: a PATH that grows is full at some point, and then no program starts any more.
            for (int i = 0; i < 3; i++) Assert.Equal(folders, NativeLibrarySetup.AddGpuLibraryFolders(gpuPackFolders: packs));
            Assert.Equal(once, Environment.GetEnvironmentVariable("PATH"));

            // Others came before them meanwhile: they stand first again.
            Environment.SetEnvironmentVariable("PATH", $"{root};{once}");
            NativeLibrarySetup.AddGpuLibraryFolders(gpuPackFolders: packs);
            Assert.StartsWith($"{string.Join(';', folders)};{root};", Environment.GetEnvironmentVariable("PATH"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", before);
            Directory.Delete(root, recursive: true);
        }
    }
}
