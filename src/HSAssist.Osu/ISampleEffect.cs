using HSAssist.Core.Audio;

namespace HSAssist.Osu;

/// <summary>
/// An effect on a finished hitsound file, applied after its sounds are mixed and before it is
/// written. This is the seam for the main lane's limiter and the built-in limiter and utility
/// effects planned for later; the export runs with none today.
/// </summary>
public interface ISampleEffect
{
    AudioBuffer Process(AudioBuffer audio);
}
