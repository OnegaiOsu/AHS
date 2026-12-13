using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace NAudio.Vst3.Interop;

/// <summary>
/// VST 3 component base (<c>Vst::IComponent</c>) — common interface every audio module class must
/// implement. Defined in <c>pluginterfaces/vst/ivstcomponent.h</c>.
/// </summary>
/// <remarks>
/// Inherits from <see cref="T:NAudio.Vst3.Interop.IPluginBase" />; vtable order is Initialize, Terminate, then the
/// IComponent methods listed below.
/// </remarks>
[GeneratedComInterface]
[Guid("E831FF31-F2D5-4301-928E-BBEE25697802")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal partial interface IComponent
{
	[PreserveSig]
	int Initialize(nint context);

	[PreserveSig]
	int Terminate();

	/// <summary>Fills <paramref name="classId" /> with the controller's class ID (16 bytes).</summary>
	[PreserveSig]
	int GetControllerClassId(nint classId);

	[PreserveSig]
	int SetIoMode(IoMode mode);

	[PreserveSig]
	int GetBusCount(MediaType type, BusDirection dir);

	[PreserveSig]
	int GetBusInfo(MediaType type, BusDirection dir, int index, out BusInfo bus);

	[PreserveSig]
	int GetRoutingInfo(ref RoutingInfo inInfo, out RoutingInfo outInfo);

	[PreserveSig]
	int ActivateBus(MediaType type, BusDirection dir, int index, byte state);

	[PreserveSig]
	int SetActive(byte state);

	[PreserveSig]
	int SetState(nint state);

	[PreserveSig]
	int GetState(nint state);
}
