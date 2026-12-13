using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace NAudio.Vst3.Interop;

/// <summary>
/// Collection of per-parameter change queues for a single process block
/// (<c>Vst::IParameterChanges</c>). Only parameters that actually change carry a queue; unchanged
/// parameters are simply absent.
/// </summary>
[GeneratedComInterface]
[Guid("A4779663-0BB6-4A56-B443-84A8466FEB9D")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal partial interface IParameterChanges
{
	[PreserveSig]
	int GetParameterCount();

	/// <summary>Returns the native <c>IParamValueQueue*</c> at <paramref name="index" />.</summary>
	[PreserveSig]
	nint GetParameterData(int index);

	/// <summary>Adds a new queue for the given parameter id; returns its native pointer.</summary>
	[PreserveSig]
	nint AddParameterData(in uint id, out int index);
}
