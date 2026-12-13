namespace NAudio.Vst3.Interop;

/// <summary>
/// VST 3 class-info v2 layout (<c>PClassInfo2</c>). Adds vendor / version / sub-category /
/// SDK-version strings on top of <see cref="T:NAudio.Vst3.Interop.PClassInfo" />.
/// </summary>
internal struct PClassInfo2
{
	public const int VendorSize = 64;

	public const int VersionSize = 64;

	public const int SubCategoriesSize = 128;

	public unsafe fixed byte Cid[16];

	public int Cardinality;

	public unsafe fixed byte Category[32];

	public unsafe fixed byte Name[64];

	/// <summary>Flags used by a specific category (<c>ComponentFlags</c>).</summary>
	public uint ClassFlags;

	/// <summary>Sub-categories, OR-combined (e.g. <c>"Fx|Reverb"</c>).</summary>
	public unsafe fixed byte SubCategories[128];

	public unsafe fixed byte Vendor[64];

	public unsafe fixed byte Version[64];

	public unsafe fixed byte SdkVersion[64];
}
