using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace NAudio.Vst3.Interop;

/// <summary>
/// Connection point (<c>Vst::IConnectionPoint</c>) — used to wire <see cref="T:NAudio.Vst3.Interop.IComponent" /> and
/// <see cref="T:NAudio.Vst3.Interop.IEditController" /> together so they exchange messages when they live in separate
/// C++ objects.
/// </summary>
[GeneratedComInterface]
[Guid("70A4156F-6E6E-4026-9891-48BFAA60D8D1")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal partial interface IConnectionPoint
{
	[PreserveSig]
	int Connect(nint other);

	[PreserveSig]
	int Disconnect(nint other);

	[PreserveSig]
	int Notify(nint message);
}
