namespace NAudio.Vst3.Interop;

/// <summary>Legacy MIDI CC out event (<c>Vst::LegacyMIDICCOutEvent</c>).</summary>
internal struct LegacyMIDICCOutEvent
{
	public byte ControlNumber;

	public sbyte Channel;

	public sbyte Value;

	public sbyte Value2;
}
