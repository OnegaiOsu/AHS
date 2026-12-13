namespace NAudio.Vst3.Interop;

/// <summary>
/// Bus description (<c>Vst::BusInfo</c>) returned by <c>IComponent::getBusInfo</c>.
/// </summary>
/// <remarks>
/// The C++ struct uses <c>String128</c> = <c>char16[128]</c> for the name, so the entire struct
/// is 4 + 4 + 4 + 256 + 4 + 4 = 276 bytes with natural alignment.
/// </remarks>
internal struct BusInfo
{
	public MediaType MediaType;

	public BusDirection Direction;

	public int ChannelCount;

	/// <summary>UTF-16 name buffer (<c>String128</c>).</summary>
	public unsafe fixed char Name[128];

	public BusType BusType;

	public uint Flags;
}
