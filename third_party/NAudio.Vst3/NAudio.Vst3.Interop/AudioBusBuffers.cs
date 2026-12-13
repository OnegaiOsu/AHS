namespace NAudio.Vst3.Interop;

/// <summary>
/// Per-bus audio buffer set (<c>Vst::AudioBusBuffers</c>). The union of 32- and 64-bit channel
/// pointers is projected as a single <see cref="T:System.IntPtr" /> — interpret it as either
/// <c>float**</c> or <c>double**</c> depending on the active <see cref="T:NAudio.Vst3.Interop.SymbolicSampleSize" />.
/// </summary>
internal struct AudioBusBuffers
{
	public int NumChannels;

	public ulong SilenceFlags;

	/// <summary>
	/// Pointer to <c>float**</c> or <c>double**</c> per the symbolic sample size in
	/// <see cref="F:NAudio.Vst3.Interop.ProcessData.SymbolicSampleSize" />.
	/// </summary>
	public nint ChannelBuffers;
}
