namespace HSAssist.Osu;

/// <summary>A track's sound in a hitsound file.</summary>
/// <param name="Tracks">Whose it is. Several: the devices of a group or Main made one sound of theirs. None: a sound of an earlier export, which stays as it is.</param>
/// <param name="Full">Its length without a limit, in seconds.</param>
/// <param name="Seconds">Its length in the file.</param>
public sealed record SoundPart(IReadOnlyList<string> Tracks, double Full, double Seconds)
{
    /// <summary>Its length with these limits (seconds, by track). A sound of several tracks is cut only when each of them has one.</summary>
    internal double With(IReadOnlyDictionary<string, double> limits) =>
        Tracks.Count == 0 ? Seconds : Tracks.All(t => limits.TryGetValue(t, out double most) && most > 0) ? Math.Min(Full, Tracks.Max(t => limits[t])) : Full;
}

/// <summary>A hitsound file a dry run made.</summary>
/// <param name="Seconds">Its length.</param>
/// <param name="Rate">The highest sample rate of the sounds in it, before the export's format.</param>
/// <param name="Channels">The most channels any of them has.</param>
/// <param name="Ogg">It is Vorbis, whatever the export asked for (<see cref="AsItIs"/>).</param>
/// <param name="Bytes">Its size.</param>
/// <param name="Packed">What it takes in a .osz.</param>
/// <param name="Parts">The tracks' sounds in it.</param>
public sealed record ExportedSound(double Seconds, int Rate, int Channels, bool Ogg, long Bytes, long Packed, IReadOnlyList<SoundPart> Parts)
{
    /// <summary>
    /// What it takes in a .osz as the user's own file (0: it is not one). A sound that is alone in its file goes in like that with
    /// "WAV, as they are", as long as nothing is done to it: with 24 bits, or as an OGG.
    /// </summary>
    public long AsItIs { get; init; }

    /// <summary>How far its limiter held it down at most, in dB (0: not at all).</summary>
    public double LimitedDb { get; init; }

    /// <summary>What it would take in another format or with other length limits: about, unless both are the dry run's.</summary>
    public long With(SampleFormat was, SampleFormat then, IReadOnlyDictionary<string, double> limits)
    {
        double seconds = Parts.Count == 0 ? Seconds : Math.Max(0.02, Seconds + Parts.Max(x => x.With(limits)) - Parts.Max(x => x.Seconds));
        if (was == then && Math.Abs(seconds - Seconds) < 0.001) return Packed;
        if (then.Untouched && AsItIs > 0 && Parts.All(x => x.With(limits) == x.Full)) return AsItIs;
        // The same kind of file: it packs as well as the one that was measured did.
        if (then.Kind == "ogg" && was.Kind == "ogg" && Ogg) return (long)(Packed * (then.EstimatePacked(seconds, Rate, Channels) / (double)was.EstimatePacked(Seconds, Rate, Channels)));
        if (then.Kind == "wav" && !Ogg && Bytes > 0)
        {
            static double Share(SampleFormat f, double s, int rate, int channels) => f.EstimatePacked(s, rate, channels) / (double)f.EstimateBytes(s, rate, channels);
            double share = Share(then, seconds, Rate, Channels);
            // But not a file of the user's with 24 or 32 bits: once something is done to it, it is written with 16.
            if (Bytes <= was.EstimateBytes(Seconds, Rate, Channels) * 1.1) share *= Packed / (double)Bytes / Share(was, Seconds, Rate, Channels);
            // One cut short packs worse, as what goes is the quiet end: by the power 0.35 of the length, on 300 hitsounds.
            return (long)(then.EstimateBytes(seconds, Rate, Channels) * Math.Min(1, share * Math.Pow(Math.Max(0.02, Seconds) / seconds, 0.35)));
        }
        return then.EstimatePacked(seconds, Rate, Channels);
    }
}
