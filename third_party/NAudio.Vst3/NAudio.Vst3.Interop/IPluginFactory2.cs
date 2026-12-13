using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace NAudio.Vst3.Interop;

/// <summary>
/// VST 3 class factory v2 (<c>Steinberg::IPluginFactory2</c>). Adds <see cref="M:NAudio.Vst3.Interop.IPluginFactory2.GetClassInfo2(System.Int32,NAudio.Vst3.Interop.PClassInfo2@)" />
/// for richer class metadata (vendor, version, sub-category).
/// </summary>
[GeneratedComInterface]
[Guid("0007B650-F24B-4C0B-A464-EDB9F00B2ABB")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal partial interface IPluginFactory2
{
	[PreserveSig]
	int GetFactoryInfo(out PFactoryInfo info);

	[PreserveSig]
	int CountClasses();

	[PreserveSig]
	int GetClassInfo(int index, out PClassInfo info);

	[PreserveSig]
	int CreateInstance(nint cid, nint iid, out nint obj);

	[PreserveSig]
	int GetClassInfo2(int index, out PClassInfo2 info);
}
