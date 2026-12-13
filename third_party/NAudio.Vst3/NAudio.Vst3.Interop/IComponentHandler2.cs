using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace NAudio.Vst3.Interop;

/// <summary>
/// Extended host callback (<c>Vst::IComponentHandler2</c>) — optional. Supports dirty-state
/// signalling, "please open the editor" requests, and grouping multiple parameter edits under a
/// single host timestamp.
/// </summary>
[GeneratedComInterface]
[Guid("F040B4B3-A360-45EC-ABCD-C045B4D5A2CC")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal partial interface IComponentHandler2
{
	[PreserveSig]
	int SetDirty(byte state);

	[PreserveSig]
	int RequestOpenEditor(nint name);

	[PreserveSig]
	int StartGroupEdit();

	[PreserveSig]
	int FinishGroupEdit();
}
