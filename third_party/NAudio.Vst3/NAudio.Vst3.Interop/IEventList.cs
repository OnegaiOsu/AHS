using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace NAudio.Vst3.Interop;

/// <summary>
/// List of <see cref="T:NAudio.Vst3.Interop.Event" /> values for a single process block (<c>Vst::IEventList</c>).
/// </summary>
[GeneratedComInterface]
[Guid("3A2C4214-3463-49FE-B2C4-F397B9695A44")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal partial interface IEventList
{
	[PreserveSig]
	int GetEventCount();

	[PreserveSig]
	int GetEvent(int index, out Event e);

	[PreserveSig]
	int AddEvent(ref Event e);
}
