using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using HSAssist.Core.Audio;

namespace HSAssist.Osu;

/// <summary>
/// Bakes pan and pitch into a sample file, once per distinct sound (the bounce engine, E1/E2).
/// Files are named by a hash of what made them (source file, its size and date, pan, pitch), so
/// an unchanged sound is never rendered twice and a changed source renders anew. A neutral sound
/// is the source file itself.
/// </summary>
public static class SampleBouncer
{
    private const int Version = 1;

    /// <summary>The file that plays <paramref name="source"/> at this pan and pitch (not rendered yet).</summary>
    public static string PathFor(string source, double pan, double pitch, string cacheFolder)
    {
        if (Math.Abs(pan) < 1e-9 && Math.Abs(pitch) < 1e-9) return source;
        var info = new FileInfo(source);
        string key = string.Join('|', Version, Path.GetFullPath(source).ToLowerInvariant(),
            info.Exists ? info.Length : -1, info.Exists ? info.LastWriteTimeUtc.Ticks : 0,
            pan.ToString("R", CultureInfo.InvariantCulture), pitch.ToString("R", CultureInfo.InvariantCulture));
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16].ToLowerInvariant();
        string label = string.Concat(Path.GetFileNameWithoutExtension(source).Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').Take(24));
        return Path.Combine(cacheFolder, $"{label}-p{pan.ToString("0.##", CultureInfo.InvariantCulture)}-t{pitch.ToString("0.##", CultureInfo.InvariantCulture)}-{hash}.wav");
    }

    /// <summary>Renders the sound if its file is not in the cache yet, and returns the file.</summary>
    public static string Bounce(string source, double pan, double pitch, string cacheFolder)
    {
        string path = PathFor(source, pan, pitch, cacheFolder);
        if (path == source || File.Exists(path) || !File.Exists(source)) return path;
        Directory.CreateDirectory(cacheFolder);
        var audio = Render(AudioFile.Read(source), pan, pitch);
        string temp = path + ".tmp";
        SampleWriter.WritePcm16(temp, audio);
        File.Move(temp, path, overwrite: true);
        return path;
    }

    /// <summary>
    /// Pitch by playing the sample faster or slower (a one-shot gets shorter when higher, as in a
    /// sampler), then pan as a balance that keeps the centre at full level.
    /// </summary>
    public static AudioBuffer Render(AudioBuffer audio, double pan, double pitch)
    {
        if (Math.Abs(pitch) > 1e-9)
        {
            double ratio = Math.Pow(2, pitch / 12);
            int rate = audio.SampleRate;
            // Resampling to rate / ratio and reading it back at rate plays it ratio times faster.
            int target = Math.Max(1000, (int)Math.Round(rate / ratio));
            audio = new AudioBuffer(rate, Resampler.Resample(audio, target).Channels);
        }
        if (Math.Abs(pan) > 1e-9)
        {
            var stereo = audio.ToStereo();
            float left = (float)Math.Min(1, 1 - pan), right = (float)Math.Min(1, 1 + pan);
            var l = stereo.Channels[0].Select(x => x * left).ToArray();
            var r = stereo.Channels[1].Select(x => x * right).ToArray();
            audio = new AudioBuffer(stereo.SampleRate, [l, r]);
        }
        return audio;
    }
}
