using HSAssist.Core.Audio;

namespace HSAssist.Core.Sounds;

/// <summary>Which files are samples: the kinds sample packs and osu! mapsets come with, and an export writes.</summary>
public static class SampleFiles
{
    public static readonly string[] Extensions = [".wav", ".ogg", ".mp3", ".flac"];

    /// <summary>For a window that asks for a file.</summary>
    public static readonly string[] Patterns = [.. Extensions.Select(e => "*" + e)];

    /// <summary>By its name alone.</summary>
    public static bool Is(string path) => Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>What a sample is called in a list: most are WAVs and go without the ending, "hat.ogg" may stand beside "hat".</summary>
    public static string NameOf(string path) => Is(path) && !IsWav(path) ? Path.GetFileName(path) : Path.GetFileNameWithoutExtension(path);

    internal static bool IsWav(string path) => Path.GetExtension(path).Equals(".wav", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether there is a sound in it that AHS can read, whatever it is called.</summary>
    public static bool Readable(string path)
    {
        if (SoundHeader.Of(path) is not null) return true;
        if (!Is(path)) return false;
        // An MP3 may have more in front of it than its first bytes show.
        try { return AudioFile.Read(path).Length > 0; }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { return false; }
    }
}
