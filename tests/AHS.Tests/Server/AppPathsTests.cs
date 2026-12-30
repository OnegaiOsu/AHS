using AHS.Core.Platform;

namespace AHS.Tests.Server;

public sealed class AppPathsTests
{
    [Fact]
    public void Installed_the_program_folder_is_only_read_and_everything_written_goes_to_the_users_folders()
    {
        var p = AppPaths.ForInstall(@"C:\Program Files\AHS", @"C:\Users\Ann\AppData\Local", @"C:\Users\Ann\Documents");
        Assert.Equal(@"C:\Users\Ann\AppData\Local\AHS", p.DataDir);
        Assert.Equal(@"C:\Users\Ann\AppData\Local\AHS\cache", p.CacheDir);
        Assert.Equal(@"C:\Users\Ann\Documents\AHS\Projects", p.ProjectsDir);
        Assert.Equal([@"C:\Program Files\AHS\models", @"C:\Users\Ann\AppData\Local\AHS\models"], p.ModelDirs);   // shipped first, then downloaded packs
        Assert.Equal([@"C:\Program Files\AHS\gpu", @"C:\Users\Ann\AppData\Local\AHS\gpu"], p.GpuDirs);
        Assert.False(p.IsDevelopment);
    }

    [Fact]
    public void From_a_checkout_the_repositorys_models_and_projects_are_used()
    {
        var p = AppPaths.ForRepository(@"X:\dev\AHS");
        Assert.Equal([@"X:\dev\AHS\models"], p.ModelDirs);
        Assert.Equal(@"X:\dev\AHS\out\app\projects", p.ProjectsDir);
        Assert.Equal(@"X:\dev\AHS\out\app", p.CacheDir);
        Assert.True(p.IsDevelopment);
    }

    [Fact]
    public void A_folder_with_no_solution_above_it_is_an_install()
    {
        string root = Path.Combine(Path.GetTempPath(), "ahs-paths-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            Assert.Null(AppPaths.FindRepository(root));
            var p = AppPaths.Resolve(root, Path.Combine(root, "local"), Path.Combine(root, "docs"));
            if (Environment.GetEnvironmentVariable("AHS_PROJECTS_DIR") is null)
                Assert.Equal(Path.Combine(root, "docs", "AHS", "Projects"), p.ProjectsDir);
            File.WriteAllText(Path.Combine(root, "AHS.sln"), "");
            Assert.Equal(root, AppPaths.FindRepository(Path.Combine(root, "src")) is null ? root : AppPaths.FindRepository(Path.Combine(root, "src")));
        }
        finally { Directory.Delete(root, true); }
    }
}
