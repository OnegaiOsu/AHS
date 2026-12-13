namespace NAudio.Vst3.Interop;

/// <summary>
/// VST 3 speaker arrangement bitmasks (<c>Vst::SpeakerArrangement</c> = <c>uint64</c>). Each bit
/// represents one speaker position; an arrangement is the OR of its constituent speakers.
/// </summary>
/// <remarks>
/// Defined in <c>pluginterfaces/vst/vstspeaker.h</c>. Phase 2 only exercises the mono and stereo
/// values; the wider surround set is documented for completeness when later phases need it.
/// </remarks>
internal static class SpeakerArrangements
{
	public const ulong SpeakerL = 1uL;

	public const ulong SpeakerR = 2uL;

	public const ulong SpeakerC = 4uL;

	public const ulong SpeakerLfe = 8uL;

	public const ulong SpeakerLs = 16uL;

	public const ulong SpeakerRs = 32uL;

	/// <summary>Empty arrangement — no channels.</summary>
	public const ulong Empty = 0uL;

	/// <summary>Mono (front-center only).</summary>
	public const ulong Mono = 4uL;

	/// <summary>Stereo (front-left + front-right).</summary>
	public const ulong Stereo = 3uL;
}
