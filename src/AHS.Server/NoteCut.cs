using System.Collections.Concurrent;
using HSAssist.Core.Audio;
using HSAssist.Core.Dsp;
using HSAssist.Core.IO;
using HSAssist.Osu;
using HSAssist.Plugins;
using HSAssist.Server.Playback;

namespace HSAssist.Server;

/// <summary>
/// Notes of an instrument that plays one at a time (a mono synth): in playback the next note takes over from the one
/// before, release and all. osu! plays every file to its end, so there each note's file has to stop where the next starts.
/// </summary>
public sealed class NoteCut
{
    /// <summary>Notes closer than this (seconds) start together: a chord, no cut.</summary>
    public const double Together = 0.005;
    /// <summary>Cuts are placed on this raster, so notes played by hand do not all get a file of their own.</summary>
    private const double RasterMs = 5;
    /// <summary>What is left after the cut is only cut off when it can be heard: over -50 dB of the note's peak.</summary>
    private const float Audible = 0.00316f;

    private readonly Dictionary<(string, int), string> _known = [];
    /// <summary>The notes that are silent by such a time (ms), while the app runs: every look at the export asks again, and a file's name says all that is in it.</summary>
    private static readonly ConcurrentDictionary<(string, int), bool> Over = new();

    /// <summary>The note's file ending <paramref name="seconds"/> after its start (the file itself when it is silent by then).</summary>
    public string Cut(string file, double seconds, bool render)
    {
        int ms = (int)(Math.Max(1, Math.Round(seconds * 1000 / RasterMs)) * RasterMs);
        if (_known.TryGetValue((file, ms), out string? known)) return known;
        string path = RenderCache.Ask(Path.Combine(Path.GetDirectoryName(file)!, $"{Path.GetFileNameWithoutExtension(file)}-cut{ms}.wav"));
        if (PackedSound.Exists(path)) return _known[(file, ms)] = path;
        if (!PackedSound.Exists(file)) return path;            // only named so far
        if (Over.ContainsKey((file, ms))) return _known[(file, ms)] = file;
        var audio = AudioFile.Read(file);
        int end = (int)(ms / 1000.0 * audio.SampleRate);
        float all = 0, after = 0;
        foreach (float[] channel in audio.Channels)
            for (int i = 0; i < channel.Length; i++)
            {
                float v = Math.Abs(channel[i]);
                all = Math.Max(all, v);
                if (i >= end) after = Math.Max(after, v);
            }
        if (after <= all * Audible)
        {
            Over[(file, ms)] = true;
            return _known[(file, ms)] = file;
        }
        if (!render) return path;
        SampleBouncer.Save(path, SampleBouncer.Trim(audio, new SampleTrim(0, ms)));
        return _known[(file, ms)] = path;
    }

    // --- Does the instrument play one note at a time? Asked once for each of its states, and kept beside its notes.

    private const int A = 45, B = 51;                               // a tritone apart: few overtones in common
    private const double First = 2, Second = 5, Both = 8, Apart = 0.1, Held = 0.6;

    /// <summary>
    /// Whether a second note silences the first while both are held. The instrument plays one note, the other, then both, in
    /// the engine playback uses, and what sounds with both held is compared with the second alone and with the two together.
    /// </summary>
    public static bool OneAtATime(ProjectSession p, PluginService? plugins, ChainDevice instrument, bool render)
    {
        string path = AnswerPath(p, instrument), folder = Path.GetDirectoryName(path)!;
        if (File.Exists(path)) return AtomicFile.ReadAllText(path).Trim() == "one";
        if (!render || plugins is null) return RenderAhead.Looking;       // counted as if it did: the count only goes down
        Directory.CreateDirectory(folder);
        string wav = Path.Combine(folder, $"voices-{Guid.NewGuid():N}.float.wav");
        try
        {
            LiveHit Note(double time, int pitch, double seconds) => new(time, 0, null, 0, 0, 1, 1, 1, 0.8f, Note: pitch, NoteSeconds: seconds);
            var arrangement = new LiveArrangement(null, [], [new LiveLane("voices", [], new LiveDevice(instrument.Id, instrument.File, instrument.ClassId, instrument.State, false))],
                [Note(First, A, Held + Apart), Note(Second + Apart, B, Held), Note(Both, A, Held + Apart), Note(Both + Apart, B, Held)], [], 4, Both + 1);
            plugins.Try(new(instrument.File, instrument.ClassId, instrument.State), new LiveRenderArgs(arrangement, new LiveMix(1, 0, 1, [], [], [], null, false, Limit: false), 0, Both + 1, wav),
                                   TimeSpan.FromSeconds(180));
            var audio = AudioFile.Read(wav);
            bool one = OneAtATime(Spectrum(audio, First), Spectrum(audio, Second), Spectrum(audio, Both));
            AtomicFile.WriteAllText(path, one ? "one" : "many");
            return one;
        }
        // The notes stay whole; rendering them says what is wrong. Not when the user stopped it: it would only be waited for again.
        catch (Exception e) when (e is PluginHostException or PluginHostCrashedException { ByUser: false }) { return false; }
        catch (PluginHostCrashedException e) { throw ChainEndpoints.NotRendered("", e); }
        finally { ChainEndpoints.Discard(wav); }
    }

    internal static string AnswerPath(ProjectSession p, ChainDevice instrument) =>
        Path.Combine(OsuEndpoints.WorkFolder(p), SampleBouncer.Folder, "notes",
                     $"voices-{ChainFile.StateDigest(instrument.Path.ToLowerInvariant() + "|" + instrument.ClassId + "|" + instrument.State)}.txt");

    /// <summary>The power in each quarter-tone while both notes would be held.</summary>
    private static double[] Spectrum(AudioBuffer audio, double start) =>
        Spectrum(audio.Channels, audio.SampleRate, start + Apart + 0.05);

    internal static double[] Spectrum(float[][] channels, int rate, double from)
    {
        const int size = 16384;
        var bands = new double[24 * 10];
        int at = (int)(from * rate);
        foreach (float[] channel in channels)
        {
            var real = new double[size]; var imaginary = new double[size];
            for (int i = 0; i < size && at + i < channel.Length; i++) real[i] = channel[at + i] * (0.5 - 0.5 * Math.Cos(2 * Math.PI * i / size));
            Fft.ForSize(size).Forward(real, imaginary);
            for (int k = 1; k < size / 2; k++)
            {
                int band = (int)(24 * Math.Log2(k * (double)rate / size / 20));
                if (band >= 0 && band < bands.Length) bands[band] += real[k] * real[k] + imaginary[k] * imaginary[k];
            }
        }
        return bands;
    }

    /// <summary>
    /// Both held is much nearer to the second note alone than to the two together. A first note that is nearly gone by then
    /// says nothing (a pluck): such notes stay whole.
    /// </summary>
    internal static bool OneAtATime(double[] first, double[] second, double[] both)
    {
        double a = first.Sum(), b = second.Sum();
        if (a < 0.05 * b || b <= 0) return false;
        double asOne = 0, asTwo = 0;
        for (int i = 0; i < both.Length; i++)
        {
            asOne += Math.Abs(both[i] - second[i]);
            asTwo += Math.Abs(both[i] - first[i] - second[i]);
        }
        return asOne < 0.5 * asTwo;
    }
}
