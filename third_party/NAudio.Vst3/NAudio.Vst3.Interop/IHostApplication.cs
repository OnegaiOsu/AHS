using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace NAudio.Vst3.Interop;

/// <summary>
/// Host application callback (<c>Vst::IHostApplication</c>) passed to
/// <see cref="M:NAudio.Vst3.Interop.IPluginBase.Initialize(System.IntPtr)" /> as the <c>context</c> argument. Defined in
/// <c>pluginterfaces/vst/ivsthostapplication.h</c>.
/// </summary>
/// <remarks>
/// Mandatory — many plug-ins refuse to initialise without it. <see cref="M:NAudio.Vst3.Interop.IHostApplication.GetName(System.IntPtr)" /> writes a
/// <c>String128</c> (UTF-16, 128 chars); <see cref="M:NAudio.Vst3.Interop.IHostApplication.CreateInstance(System.IntPtr,System.IntPtr,System.IntPtr@)" /> lets the plug-in ask the
/// host for host-side objects like <c>IMessage</c> / <c>IAttributeList</c>.
/// </remarks>
[GeneratedComInterface]
[Guid("58E595CC-DB2D-4969-8B6A-AF8C36A664E5")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal partial interface IHostApplication
{
	/// <summary>Write the host name into a UTF-16 buffer (<c>String128</c>, 128 chars).</summary>
	[PreserveSig]
	int GetName(nint name);

	[PreserveSig]
	int CreateInstance(nint cid, nint iid, out nint obj);
}
