namespace NAudio.Vst3.Interop;

/// <summary>
/// Chord info (<c>Vst::Chord</c>) — part of <see cref="T:NAudio.Vst3.Interop.ProcessContext" />.
/// </summary>
internal struct Chord
{
	public byte KeyNote;

	public byte RootNote;

	public short ChordMask;
}
