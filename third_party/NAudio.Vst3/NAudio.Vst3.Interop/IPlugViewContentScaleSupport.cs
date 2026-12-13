using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace NAudio.Vst3.Interop;

/// <summary>
/// Host callback (<c>Steinberg::IPlugViewContentScaleSupport</c>) — pushes DPI scale to the view
/// before attach. Critical on Windows 4K displays.
/// </summary>
[GeneratedComInterface]
[Guid("65ED9690-8AC4-4525-8AAD-EF7A72EA703F")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal partial interface IPlugViewContentScaleSupport
{
	[PreserveSig]
	int SetContentScaleFactor(float factor);
}
