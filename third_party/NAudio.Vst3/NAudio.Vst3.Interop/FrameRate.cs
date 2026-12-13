namespace NAudio.Vst3.Interop;

/// <summary>
/// Frame rate (<c>Vst::FrameRate</c>) — part of <see cref="T:NAudio.Vst3.Interop.ProcessContext" />.
/// </summary>
internal struct FrameRate
{
	public uint FramesPerSecond;

	public uint Flags;
}
