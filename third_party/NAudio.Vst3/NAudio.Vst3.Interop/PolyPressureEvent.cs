namespace NAudio.Vst3.Interop;

/// <summary>Poly-pressure data (<c>Vst::PolyPressureEvent</c>).</summary>
internal struct PolyPressureEvent
{
	public short Channel;

	public short Pitch;

	public float Pressure;

	public int NoteId;
}
