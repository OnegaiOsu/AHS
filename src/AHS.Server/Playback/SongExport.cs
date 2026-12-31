using AHS.Core.Audio;
using AHS.Osu.Effects;

namespace AHS.Server.Playback;

/// <summary>The MP3 of what is heard: a render of the song, limited and encoded.</summary>
public static class SongExport
{
    /// <summary>
    /// Renders into a temporary WAV and writes it as an MP3, peaks over <see cref="OggWriter.PeakDb"/> limited; returns the most they were, in dB.
    /// Cancelled at any point before the finished file takes its place, it leaves nothing behind and an MP3 already there as it was.
    /// </summary>
    /// <param name="render">Renders the song into the WAV file given; it watches <paramref name="cancel"/> itself.</param>
    public static double WriteMp3(string path, Action<string> render, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        string wav = Path.Combine(Path.GetTempPath(), $"ahs-mp3-{Guid.NewGuid():N}.wav");
        try
        {
            render(wav);
            cancel.ThrowIfCancellationRequested();
            // At the rate it is encoded with: another one has other peaks.
            var audio = Mp3Writer.Prepare(AudioFile.Read(wav));
            cancel.ThrowIfCancellationRequested();
            var limiter = new Limiter(new LimiterSettings(OggWriter.PeakDb));
            audio = limiter.Process(audio);
            Mp3Writer.Write(path, audio, cancel: cancel);
            return limiter.LastReductionDb;
        }
        finally { File.Delete(wav); }
    }
}
