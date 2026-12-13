using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace NAudio.Vst3.Interop;

/// <summary>
/// VST 3.7+ extension (<c>Vst::IProcessContextRequirements</c>) — declares which
/// <see cref="T:NAudio.Vst3.Interop.ProcessContext" /> fields the plug-in actually reads, so the host can skip work for
/// the others.
/// </summary>
[GeneratedComInterface]
[Guid("2A654303-EF76-4E3D-95B5-FE83730EF6D0")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal partial interface IProcessContextRequirements
{
	/// <summary>Returns a bitmask of <see cref="T:NAudio.Vst3.Interop.ProcessContextRequirementFlags" />.</summary>
	[PreserveSig]
	uint GetProcessContextRequirements();
}
