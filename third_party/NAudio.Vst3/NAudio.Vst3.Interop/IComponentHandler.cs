using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace NAudio.Vst3.Interop;

/// <summary>
/// Host callback (<c>Vst::IComponentHandler</c>) — receives parameter-edit notifications and
/// restart requests from the plug-in UI.
/// </summary>
/// <remarks>
/// The host implements this interface. The plug-in calls it from the UI thread, in the sequence
/// <see cref="M:NAudio.Vst3.Interop.IComponentHandler.BeginEdit(System.UInt32)" /> → <see cref="M:NAudio.Vst3.Interop.IComponentHandler.PerformEdit(System.UInt32,System.Double)" />(...) → <see cref="M:NAudio.Vst3.Interop.IComponentHandler.EndEdit(System.UInt32)" /> when the user
/// drags a control.
/// </remarks>
[GeneratedComInterface]
[Guid("93A0BEA3-0BD0-45DB-8E89-0B0CC1E46AC6")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal partial interface IComponentHandler
{
	[PreserveSig]
	int BeginEdit(uint id);

	[PreserveSig]
	int PerformEdit(uint id, double valueNormalized);

	[PreserveSig]
	int EndEdit(uint id);

	/// <summary>
	/// Plug-in requests a host-side restart for a set of <see cref="T:NAudio.Vst3.Interop.RestartFlags" /> reasons
	/// (e.g. latency changed, parameter values changed, bus configuration changed).
	/// </summary>
	[PreserveSig]
	int RestartComponent(int flags);
}
