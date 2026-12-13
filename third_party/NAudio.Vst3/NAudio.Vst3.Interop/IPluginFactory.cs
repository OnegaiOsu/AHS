using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace NAudio.Vst3.Interop;

/// <summary>
/// VST 3 class factory (<c>Steinberg::IPluginFactory</c>). Every <c>.vst3</c> module exposes one
/// via the exported <c>GetPluginFactory</c> entry point.
/// </summary>
/// <remarks>
/// Defined in <c>pluginterfaces/base/ipluginbase.h</c>. The TUID parameters to
/// <see cref="M:NAudio.Vst3.Interop.IPluginFactory.CreateInstance(System.IntPtr,System.IntPtr,System.IntPtr@)" /> are 16-byte raw GUID bytes — NOT C strings, despite the SDK's
/// <c>FIDString</c> (<c>const char*</c>) typedef. The caller must pin the IID/CID bytes for
/// the duration of the call.
/// </remarks>
[GeneratedComInterface]
[Guid("7A4D811C-5211-4A1F-AED9-D2EE0B43BF9F")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal partial interface IPluginFactory
{
	/// <summary>Fill a <see cref="T:NAudio.Vst3.Interop.PFactoryInfo" /> with vendor/url/email/flags.</summary>
	[PreserveSig]
	int GetFactoryInfo(out PFactoryInfo info);

	/// <summary>Number of classes this factory exposes.</summary>
	[PreserveSig]
	int CountClasses();

	/// <summary>Fill a <see cref="T:NAudio.Vst3.Interop.PClassInfo" /> for the class at <paramref name="index" />.</summary>
	[PreserveSig]
	int GetClassInfo(int index, out PClassInfo info);

	/// <summary>
	/// Instantiate the class identified by <paramref name="cid" /> and return the requested
	/// interface (<paramref name="iid" />) via <paramref name="obj" />.
	/// </summary>
	/// <param name="cid">Pointer to 16-byte class TUID.</param>
	/// <param name="iid">Pointer to 16-byte interface TUID.</param>
	/// <param name="obj">Returned native pointer to the requested interface.</param>
	[PreserveSig]
	int CreateInstance(nint cid, nint iid, out nint obj);
}
