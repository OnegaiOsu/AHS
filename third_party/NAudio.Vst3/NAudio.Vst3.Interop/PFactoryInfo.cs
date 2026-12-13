namespace NAudio.Vst3.Interop;

/// <summary>
/// Raw factory-info layout (<c>PFactoryInfo</c>). Matches the C++ struct byte-for-byte so the
/// host can pass a pointer to <c>IPluginFactory::getFactoryInfo</c>.
/// </summary>
/// <remarks>
/// Strings are fixed-size char8 buffers in the SDK. We project them as inline byte buffers and
/// decode to <see cref="T:System.String" /> at the wrapper boundary. <see cref="F:NAudio.Vst3.Interop.PFactoryInfo.Vendor" />, <see cref="F:NAudio.Vst3.Interop.PFactoryInfo.Url" />,
/// and <see cref="F:NAudio.Vst3.Interop.PFactoryInfo.Email" /> are zero-terminated UTF-8 strings; the <see cref="F:NAudio.Vst3.Interop.FactoryFlags.Unicode" />
/// bit in <see cref="F:NAudio.Vst3.Interop.PFactoryInfo.Flags" /> is set when the class-info strings are UTF-16 but the factory-info
/// strings themselves are always UTF-8 (per the SDK).
/// </remarks>
internal struct PFactoryInfo
{
	public const int NameSize = 64;

	public const int UrlSize = 256;

	public const int EmailSize = 128;

	public unsafe fixed byte Vendor[64];

	public unsafe fixed byte Url[256];

	public unsafe fixed byte Email[128];

	public int Flags;
}
