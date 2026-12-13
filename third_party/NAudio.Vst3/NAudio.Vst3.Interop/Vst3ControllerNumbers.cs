namespace NAudio.Vst3.Interop;

/// <summary>
/// Well-known VST 3 MIDI controller numbers (<c>Vst::ControllerNumbers</c>). Values 0–127 are the
/// standard MIDI CCs; the host also maps channel pressure and pitch-bend as "controllers" 128/129.
/// </summary>
internal static class Vst3ControllerNumbers
{
	public const short ModWheel = 1;

	public const short Expression = 11;

	public const short SustainOnOff = 64;

	public const short AfterTouch = 128;

	public const short PitchBend = 129;
}
