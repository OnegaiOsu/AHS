namespace NAudio.Vst3.Interop;

/// <summary>Note-on data (<c>Vst::NoteOnEvent</c>).</summary>
internal struct NoteOnEvent
{
	public short Channel;

	public short Pitch;

	/// <summary>Tuning offset in cents (1.0 = +1 cent).</summary>
	public float Tuning;

	/// <summary>Velocity, range [0, 1].</summary>
	public float Velocity;

	/// <summary>Length in samples (optional; -1 = unknown).</summary>
	public int Length;

	/// <summary>Note identifier; -1 if unused.</summary>
	public int NoteId;
}
