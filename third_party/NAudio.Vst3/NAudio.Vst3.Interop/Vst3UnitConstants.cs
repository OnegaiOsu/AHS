namespace NAudio.Vst3.Interop;

/// <summary>Well-known sentinel ids for <see cref="T:NAudio.Vst3.Interop.UnitInfo" /> / <see cref="T:NAudio.Vst3.Interop.ProgramListInfo" />.</summary>
internal static class Vst3UnitConstants
{
	/// <summary>The always-present root unit (<c>kRootUnitId</c>).</summary>
	public const int RootUnitId = 0;

	/// <summary>"No parent" sentinel for the root unit (<c>kNoParentUnitId</c>).</summary>
	public const int NoParentUnitId = -1;

	/// <summary>"No program list" sentinel (<c>kNoProgramListId</c>).</summary>
	public const int NoProgramListId = -1;
}
