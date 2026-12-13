namespace NAudio.Vst3.Interop;

/// <summary>Unit descriptor (<c>Vst::UnitInfo</c>). Returned by <c>IUnitInfo::getUnitInfo</c>.</summary>
internal struct UnitInfo
{
	/// <summary>Unit identifier (<c>UnitID</c> = <c>int32</c>); 0 is the root unit.</summary>
	public int Id;

	/// <summary>Parent unit id, or <see cref="F:NAudio.Vst3.Interop.Vst3UnitConstants.NoParentUnitId" /> for the root.</summary>
	public int ParentUnitId;

	/// <summary>UTF-16 unit name (<c>String128</c>).</summary>
	public unsafe fixed char Name[128];

	/// <summary>Id of the program list assigned to this unit, or <see cref="F:NAudio.Vst3.Interop.Vst3UnitConstants.NoProgramListId" />.</summary>
	public int ProgramListId;
}
