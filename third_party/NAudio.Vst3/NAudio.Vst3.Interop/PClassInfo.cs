namespace NAudio.Vst3.Interop;

/// <summary>
/// VST 3 class-info v1 layout (<c>PClassInfo</c>). The first form of class metadata returned by
/// <c>IPluginFactory::getClassInfo</c>.
/// </summary>
/// <remarks>
/// All strings are UTF-8 char8 buffers. Plug-ins that set <see cref="F:NAudio.Vst3.Interop.FactoryFlags.Unicode" /> on
/// their factory still use UTF-8 strings here — the unicode flag affects the v2/v3 variants only.
/// </remarks>
internal struct PClassInfo
{
	public const int CategorySize = 32;

	public const int NameSize = 64;

	public const int ManyInstances = int.MaxValue;

	/// <summary>Class ID (16-byte raw TUID).</summary>
	public unsafe fixed byte Cid[16];

	/// <summary>Number of allowed instances — typically <see cref="F:NAudio.Vst3.Interop.PClassInfo.ManyInstances" />.</summary>
	public int Cardinality;

	/// <summary>Category string (e.g. <c>"Audio Module Class"</c>).</summary>
	public unsafe fixed byte Category[32];

	/// <summary>User-visible class name.</summary>
	public unsafe fixed byte Name[64];
}
