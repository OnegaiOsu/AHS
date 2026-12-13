using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace NAudio.Vst3.Interop;

/// <summary>
/// Inter-object message (<c>Vst::IMessage</c>) — a named bag of attributes exchanged between the
/// component and controller halves of a plug-in over their <see cref="T:NAudio.Vst3.Interop.IConnectionPoint" /> link.
/// Defined in <c>pluginterfaces/vst/ivstmessage.h</c>.
/// </summary>
/// <remarks>
/// Host-allocated via <see cref="M:NAudio.Vst3.Interop.IHostApplication.CreateInstance(System.IntPtr,System.IntPtr,System.IntPtr@)" /> when the plug-in passes
/// <c>IMessage::iid</c> as both the class and interface id. JUCE-wrapped plug-ins also lean on
/// this allocator during <c>IComponent::getState</c> to build the binary parameter snapshot.
/// </remarks>
[GeneratedComInterface]
[Guid("936F033B-C6C0-47DB-BB08-82F813C1E613")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal partial interface IMessage
{
	/// <summary>Returns the message's identifier as a borrowed C string (UTF-8/ASCII).</summary>
	[PreserveSig]
	nint GetMessageId();

	/// <summary>Sets the message's identifier; the implementation copies the string.</summary>
	[PreserveSig]
	void SetMessageId(nint id);

	/// <summary>
	/// Returns a borrowed pointer to the message's owned <see cref="T:NAudio.Vst3.Interop.IAttributeList" />. Per the
	/// SDK convention the caller does not <c>Release</c> the returned pointer.
	/// </summary>
	[PreserveSig]
	nint GetAttributes();
}
