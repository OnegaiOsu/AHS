using HSAssist.Core.Audio;

namespace HSAssist.Osu;

/// <summary>
/// An effect on a sound, applied offline: on a lane's sample in its chain (the built-in Utility and
/// Limiter, between plug-ins), or on a finished hitsound file after its sounds are mixed (the
/// automatic limiter on shared files).
/// </summary>
public interface ISampleEffect
{
    /// <summary>The device's name as the device view shows it.</summary>
    string Name { get; }

    /// <summary>What the effect does with these settings, for render cache keys (equal keys, equal sound).</summary>
    string Key { get; }

    /// <summary>The settings leave the sound as it is (so a file can still be copied unchanged).</summary>
    bool Neutral { get; }

    AudioBuffer Process(AudioBuffer audio);
}
