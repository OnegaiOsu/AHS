namespace NAudio.Vst3.Interop;

/// <summary>
/// Program-list descriptor (<c>Vst::ProgramListInfo</c>). Returned by
/// <c>IUnitInfo::getProgramListInfo</c>.
/// </summary>
internal struct ProgramListInfo
{
	/// <summary>Program-list identifier (<c>ProgramListID</c> = <c>int32</c>).</summary>
	public int Id;

	/// <summary>UTF-16 program-list name (<c>String128</c>).</summary>
	public unsafe fixed char Name[128];

	/// <summary>Number of programs in the list.</summary>
	public int ProgramCount;
}
