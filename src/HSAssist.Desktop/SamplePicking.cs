using Avalonia.Controls;
using Avalonia.Platform.Storage;
using HSAssist.Core.Sounds;

namespace HSAssist.Desktop;

/// <summary>A lane's sample from outside the browser: picked in a file window, or dropped on the lane.</summary>
internal static class SamplePicking
{
    /// <summary>Asks for a lane's file (null: none was picked, or it is no sound, which the status bar says then).</summary>
    public static Task<string?> Ask(Control at, Studio studio, string lane) => Pick(at, studio, $"Sample for {studio.NameOf(lane)}");

    public static async Task<string?> Pick(Control at, Studio studio, string title)
    {
        if (TopLevel.GetTopLevel(at) is not { } top) return null;
        return Sound(studio, await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title, AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Samples") { Patterns = SampleFiles.Patterns }],
        }));
    }

    /// <summary>The first of some files that is a sound (null: none is, which the status bar says).</summary>
    public static string? Sound(Studio studio, IEnumerable<IStorageItem>? files)
    {
        var paths = (files ?? []).Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
        if (paths.FirstOrDefault(SampleFiles.Readable) is { } path) return path;
        if (paths.Count > 0) IsSound(studio, paths[0]);
        return null;
    }

    /// <summary>Whether a file can be a lane's sample; the status bar says so if not.</summary>
    public static bool IsSound(Studio studio, string path)
    {
        if (SampleFiles.Readable(path)) return true;
        studio.Say(!File.Exists(path) && SampleFiles.Is(path) ? $"{Path.GetFileName(path)} is not there any more."
            : SampleFiles.Is(path) ? $"{Path.GetFileName(path)} cannot be read as a sound." : "Samples are WAV, OGG, MP3 or FLAC files.", info: !SampleFiles.Is(path));
        return false;
    }
}
