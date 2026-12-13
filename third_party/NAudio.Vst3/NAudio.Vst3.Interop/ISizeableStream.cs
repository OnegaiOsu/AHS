using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace NAudio.Vst3.Interop;

/// <summary>
/// Optional extension on top of <see cref="T:NAudio.Vst3.Interop.IBStream" /> that lets a plug-in query and resize the
/// underlying stream (<c>Steinberg::ISizeableStream</c>, also in <c>pluginterfaces/base/ibstream.h</c>).
/// </summary>
/// <remarks>
/// Hosts that supply a stream the plug-in can QI for this extension allow the plug-in to size
/// its read buffer in one shot rather than walking the stream to find the end. Some plug-ins
/// (notably ValhallaSupermassive's <c>setState</c>) dereference the QI result without checking
/// for failure, so a host CCW returning <see cref="F:NAudio.Vst3.Interop.TResultCodes.NoInterface" /> from QI can fault
/// — implementing the extension as a thin wrapper over the backing buffer's length is the safe
/// choice even when the plug-in could function without it.
/// </remarks>
[GeneratedComInterface]
[Guid("04F9549E-E02F-4E6E-87E8-6A8747F4E17F")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal partial interface ISizeableStream
{
	[PreserveSig]
	int GetStreamSize(out long size);

	[PreserveSig]
	int SetStreamSize(long size);
}
