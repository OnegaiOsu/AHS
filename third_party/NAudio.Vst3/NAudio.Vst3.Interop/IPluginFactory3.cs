using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace NAudio.Vst3.Interop;

/// <summary>
/// VST 3 class factory v3 (<c>Steinberg::IPluginFactory3</c>). Adds unicode class info plus a
/// <see cref="M:NAudio.Vst3.Interop.IPluginFactory3.SetHostContext(System.IntPtr)" /> entry so the plug-in can receive the <c>IHostApplication</c> at
/// factory level (separate from per-component <see cref="M:NAudio.Vst3.Interop.IPluginBase.Initialize(System.IntPtr)" />).
/// </summary>
[GeneratedComInterface]
[Guid("4555A2AB-C123-4E57-9B12-291036878931")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal partial interface IPluginFactory3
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

	[PreserveSig]
	int GetClassInfoUnicode(int index, out PClassInfoW info);

	[PreserveSig]
	int SetHostContext(nint context);
}
