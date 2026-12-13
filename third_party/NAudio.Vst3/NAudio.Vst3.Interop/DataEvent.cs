namespace NAudio.Vst3.Interop;

/// <summary>
/// SysEx / arbitrary data event (<c>Vst::DataEvent</c>).
/// </summary>
internal struct DataEvent
{
	public uint Size;

	/// <summary>Data-type discriminator; 0 = MIDI SysEx.</summary>
	public uint Type;

	public nint Bytes;
}
