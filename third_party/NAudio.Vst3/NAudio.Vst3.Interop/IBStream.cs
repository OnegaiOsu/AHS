using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace NAudio.Vst3.Interop;

/// <summary>
/// VST 3 binary stream abstraction (<c>Steinberg::IBStream</c>). Used for state save/load and
/// any host&lt;-&gt;plug-in blob transfer.
/// </summary>
/// <remarks>
/// Defined in <c>pluginterfaces/base/ibstream.h</c>. Host-side implementations typically wrap
/// a managed <see cref="T:System.IO.MemoryStream" />.
/// </remarks>
[GeneratedComInterface]
[Guid("C3BF6EA2-3099-4752-9B6B-F9901EE33E9B")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal partial interface IBStream
{
	[PreserveSig]
	int Read(nint buffer, int numBytes, nint numBytesRead);

	[PreserveSig]
	int Write(nint buffer, int numBytes, nint numBytesWritten);

	[PreserveSig]
	int Seek(long pos, StreamSeekMode mode, nint result);

	[PreserveSig]
	int Tell(nint pos);
}
