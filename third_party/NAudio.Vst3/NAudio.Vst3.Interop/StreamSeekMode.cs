namespace NAudio.Vst3.Interop;

/// <summary>
/// Stream seek modes used by <see cref="M:NAudio.Vst3.Interop.IBStream.Seek(System.Int64,NAudio.Vst3.Interop.StreamSeekMode,System.IntPtr)" /> (<c>IBStream::IStreamSeekMode</c>).
/// </summary>
internal enum StreamSeekMode
{
	Set,
	Cur,
	End
}
