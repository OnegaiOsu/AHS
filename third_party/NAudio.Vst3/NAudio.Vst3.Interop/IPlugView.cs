using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace NAudio.Vst3.Interop;

/// <summary>
/// Plug-in view (<c>Steinberg::IPlugView</c>) — the embedded UI surface for a VST 3 plug-in.
/// Defined in <c>pluginterfaces/gui/iplugview.h</c>.
/// </summary>
/// <remarks>
/// On Windows, <see cref="M:NAudio.Vst3.Interop.IPlugView.Attached(System.IntPtr,System.IntPtr)" /> receives an <c>HWND</c> as the parent handle; the
/// plug-in creates a child window under it. The host must call <see cref="M:NAudio.Vst3.Interop.IPlugView.Removed" /> before
/// releasing the parent window.
/// </remarks>
[GeneratedComInterface]
[Guid("5BC32507-D060-49EA-A615-1B522B755B29")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal partial interface IPlugView
{
	[PreserveSig]
	int IsPlatformTypeSupported(nint type);

	[PreserveSig]
	int Attached(nint parent, nint type);

	[PreserveSig]
	int Removed();

	[PreserveSig]
	int OnWheel(float distance);

	/// <summary><paramref name="key" /> is a <c>char16</c> (UTF-16 code unit) — projected as
	/// <see cref="T:System.UInt16" /> to keep the binding free of ANSI-default marshalling.</summary>
	[PreserveSig]
	int OnKeyDown(ushort key, short keyCode, short modifiers);

	/// <summary><paramref name="key" /> is a <c>char16</c> — see <see cref="M:NAudio.Vst3.Interop.IPlugView.OnKeyDown(System.UInt16,System.Int16,System.Int16)" />.</summary>
	[PreserveSig]
	int OnKeyUp(ushort key, short keyCode, short modifiers);

	[PreserveSig]
	int GetSize(out ViewRect size);

	[PreserveSig]
	int OnSize(ref ViewRect newSize);

	[PreserveSig]
	int OnFocus(byte state);

	[PreserveSig]
	int SetFrame(nint frame);

	[PreserveSig]
	int CanResize();

	[PreserveSig]
	int CheckSizeConstraint(ref ViewRect rect);
}
