using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace NAudio.Vst3.Interop;

/// <summary>
/// Capability probe (<c>Vst::IPlugInterfaceSupport</c>) — exposed by the host application object
/// so plug-ins can ask "do you implement interface X?" before they bother to QI for it. Defined
/// in <c>pluginterfaces/vst/ivstpluginterfacesupport.h</c>.
/// </summary>
[GeneratedComInterface]
[Guid("4FB58B9E-9EAA-4E0F-AB36-1C1CCCB56FEA")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal partial interface IPlugInterfaceSupport
{
	/// <summary>
	/// Returns <see cref="F:NAudio.Vst3.Interop.TResultCodes.True" /> when the host implements the interface identified
	/// by the 16-byte TUID at <paramref name="iid" />, otherwise <see cref="F:NAudio.Vst3.Interop.TResultCodes.False" />.
	/// </summary>
	[PreserveSig]
	int IsPlugInterfaceSupported(nint iid);
}
