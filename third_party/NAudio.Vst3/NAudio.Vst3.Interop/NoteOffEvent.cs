namespace NAudio.Vst3.Interop;

/// <summary>Note-off data (<c>Vst::NoteOffEvent</c>).</summary>
internal struct NoteOffEvent
{
	public short Channel;

	public short Pitch;

	public float Velocity;

	public int NoteId;

	public float Tuning;
}
