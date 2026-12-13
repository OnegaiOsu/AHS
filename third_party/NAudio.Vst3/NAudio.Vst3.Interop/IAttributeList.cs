using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace NAudio.Vst3.Interop;

/// <summary>
/// Typed attribute store (<c>Vst::IAttributeList</c>) — string-keyed dictionary supporting four
/// value kinds: <c>int64</c>, <c>double</c>, UTF-16 string, and binary blob. Used by
/// <see cref="T:NAudio.Vst3.Interop.IMessage" /> and as the in-memory carrier for plug-in state on JUCE-wrapped and
/// Steinberg-SDK-helper plug-ins. Defined in <c>pluginterfaces/vst/ivstattributes.h</c>.
/// </summary>
/// <remarks>
/// Each method's <c>id</c> parameter is a <c>const char*</c> (the SDK's <c>AttrID</c> typedef);
/// <c>setString</c>/<c>getString</c> use UTF-16 (<c>TChar*</c>) for the value and report buffer
/// sizes in <em>bytes</em>, not characters. <c>setBinary</c> copies the supplied bytes; the
/// pointer returned from <c>getBinary</c> is owned by the attribute list and remains valid until
/// the value is overwritten or the list is released.
/// </remarks>
[GeneratedComInterface]
[Guid("1E5F0AEB-CC7F-4533-A254-401138AD5EE4")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal partial interface IAttributeList
{
	[PreserveSig]
	int SetInt(nint id, long value);

	[PreserveSig]
	int GetInt(nint id, out long value);

	[PreserveSig]
	int SetFloat(nint id, double value);

	[PreserveSig]
	int GetFloat(nint id, out double value);

	/// <summary><paramref name="value" /> is a null-terminated UTF-16 (<c>TChar*</c>) string.</summary>
	[PreserveSig]
	int SetString(nint id, nint value);

	/// <summary>
	/// Writes the stored UTF-16 string into the caller's buffer, null-terminated, truncated to
	/// fit <paramref name="sizeInBytes" />.
	/// </summary>
	[PreserveSig]
	int GetString(nint id, nint value, uint sizeInBytes);

	/// <summary>The implementation copies <paramref name="data" />; the caller may free it.</summary>
	[PreserveSig]
	int SetBinary(nint id, nint data, uint sizeInBytes);

	/// <summary>
	/// Returns a borrowed pointer to the stored bytes. Lifetime is tied to the attribute list and
	/// to subsequent overwrites of the same key.
	/// </summary>
	[PreserveSig]
	int GetBinary(nint id, out nint data, out uint sizeInBytes);
}
