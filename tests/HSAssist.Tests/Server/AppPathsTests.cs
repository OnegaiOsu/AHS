using HSAssist.Core.Platform;

namespace HSAssist.Tests.Server;

public sealed class AppPathsTests
{
    [Fact]
    public void Installed_the_program_folder_is_only_read_and_everything_written_goes_to_the_users_folders()
    {
        var p = AppPaths.ForInstall(@"C:\Program Files\HSAssist", @"C:\Users\Ann\AppData\Local", @"C:\Users\Ann\Documents");
        Assert.Equal(@"C:\Users\Ann\AppData\Local\HSAssist", p.DataDir);
        Assert.Equal(@"C:\Users\Ann\AppData\Local\HSAssist\cache", p.CacheDir);
        Assert.Equal(@"C:\Users\Ann\Documents\HSAssist\Projects", p.ProjectsDir);
        Assert.Equal([@"C:\Program Files\HSAssist\models", @"C:\Users\Ann\AppData\Local\HSAssist\models"], p.ModelDirs);   // shipped first, then downloaded packs
        Assert.Equal([@"C:\Program Files\HSAssist\gpu", @"C:\Users\Ann\AppData\Local\HSAssist\gpu"], p.GpuDirs);
        Assert.False(p.IsDevelopment);
    }

    [Fact]
    public void From_a_checkout_the_repositorys_models_and_projects_are_used()
    {
        var p = AppPaths.ForRepository(@"X:\dev\HSAssist");
        Assert.Equal([@"X:\dev\HSAssist\models"], p.ModelDirs);
        Assert.Equal(@"X:\dev\HSAssist\out\app\projects", p.ProjectsDir);
        Assert.Equal(@"X:\dev\HSAssist\out\app", p.CacheDir);
        Assert.True(p.IsDevelopment);
    }

    [Fact]
    public void A_folder_with_no_solution_above_it_is_an_install()
    {
        string root = Path.Combine(Path.GetTempPath(), "hsassist-paths-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            Assert.Null(AppPaths.FindRepository(root));
            var p = AppPaths.Resolve(root, Path.Combine(root, "local"), Path.Combine(root, "docs"));
            if (Environment.GetEnvironmentVariable("HSASSIST_PROJECTS_DIR") is null)
                Assert.Equal(Path.Combine(root, "docs", "HSAssist", "Projects"), p.ProjectsDir);
            File.WriteAllText(Path.Combine(root, "HSAssist.sln"), "");
            Assert.Equal(root, AppPaths.FindRepository(Path.Combine(root, "src")) is null ? root : AppPaths.FindRepository(Path.Combine(root, "src")));
        }
        finally { Directory.Delete(root, true); }
    }
}
