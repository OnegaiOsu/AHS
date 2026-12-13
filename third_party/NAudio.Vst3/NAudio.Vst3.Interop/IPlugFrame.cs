using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace NAudio.Vst3.Interop;

/// <summary>
/// Host callback (<c>Steinberg::IPlugFrame</c>) — receives resize requests from the plug-in UI.
/// Defined in <c>pluginterfaces/gui/iplugview.h</c>.
/// </summary>
[GeneratedComInterface]
[Guid("367FAF01-AFA9-4693-8D4D-A2A0ED0882A3")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal partial interface IPlugFrame
{
	[PreserveSig]
	int ResizeView(nint view, ref ViewRect newSize);
}
