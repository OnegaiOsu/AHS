using HSAssist.Core.Audio;
using HSAssist.Osu.Effects;

namespace HSAssist.Server.Playback;

/// <summary>The MP3 of what is heard: a render of the song, limited and encoded.</summary>
public static class SongExport
{
    /// <summary>
    /// Renders into a temporary WAV and writes it as an MP3, peaks over -0.3 dBFS limited; returns the most they were, in dB.
    /// Cancelled at any point before the finished file takes its place, it leaves nothing behind and an MP3 already there as it was.
    /// </summary>
    /// <param name="render">Renders the song into the WAV file given; it watches <paramref name="cancel"/> itself.</param>
    public static double WriteMp3(string path, Action<string> render, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        string wav = Path.Combine(Path.GetTempPath(), $"hsassist-mp3-{Guid.NewGuid():N}.wav");
        try
        {
            render(wav);
            cancel.ThrowIfCancellationRequested();
            var audio = AudioFile.Read(wav);
            cancel.ThrowIfCancellationRequested();
            var limiter = new Limiter(new LimiterSettings());
            audio = limiter.Process(audio);
            Mp3Writer.Write(path, audio, cancel: cancel);
            return limiter.LastReductionDb;
        }
        finally { File.Delete(wav); }
    }
}
