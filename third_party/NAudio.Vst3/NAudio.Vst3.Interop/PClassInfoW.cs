namespace NAudio.Vst3.Interop;

/// <summary>
/// VST 3 class-info unicode layout (<c>PClassInfoW</c>). Same shape as <see cref="T:NAudio.Vst3.Interop.PClassInfo2" />
/// but with UTF-16 strings for everything that is user-visible.
/// </summary>
internal struct PClassInfoW
{
	public unsafe fixed byte Cid[16];

	public int Cardinality;

	public unsafe fixed byte Category[32];

	/// <summary>UTF-16 name buffer (<c>char16[NameSize]</c>).</summary>
	public unsafe fixed char Name[64];

	public uint ClassFlags;

	public unsafe fixed byte SubCategories[128];

	/// <summary>UTF-16 vendor buffer.</summary>
	public unsafe fixed char Vendor[64];

	/// <summary>UTF-16 version buffer.</summary>
	public unsafe fixed char Version[64];

	/// <summary>UTF-16 SDK-version buffer.</summary>
	public unsafe fixed char SdkVersion[64];
}
