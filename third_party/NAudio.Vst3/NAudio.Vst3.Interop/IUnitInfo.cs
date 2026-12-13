using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace NAudio.Vst3.Interop;

/// <summary>
/// Unit / program-list information (<c>Vst::IUnitInfo</c>, from <c>ivstunits.h</c>). In VST 3 the
/// programs (presets) a plug-in ships are organised into <i>program lists</i> attached to <i>units</i>
/// (a hierarchy), rather than VST 2's single flat program bank. Implemented by the plug-in's
/// <c>IEditController</c>; QI for it (optional — many plug-ins don't implement it).
/// </summary>
/// <remarks>
/// Only the read-side methods the host needs for enumeration are declared, in their SDK vtable order
/// (getUnitCount, getUnitInfo, getProgramListCount, getProgramListInfo, getProgramName). The later
/// slots (getProgramInfo, hasProgramPitchNames, getProgramPitchName, getSelectedUnit, selectUnit,
/// getUnitByBus, setUnitProgramData) are intentionally omitted — they are never invoked, and omitting
/// trailing methods is safe because the declared ones still occupy the correct leading vtable slots.
/// </remarks>
[GeneratedComInterface]
[Guid("3D4BD6B5-913A-4FD2-A886-E768A5EB92C1")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal partial interface IUnitInfo
{
	/// <summary>Number of units the plug-in exposes (always ≥ 1 — the root unit — when implemented).</summary>
	[PreserveSig]
	int GetUnitCount();

	/// <summary>Fills <paramref name="info" /> for the unit at <paramref name="unitIndex" />.</summary>
	[PreserveSig]
	int GetUnitInfo(int unitIndex, out UnitInfo info);

	/// <summary>Number of program lists the plug-in exposes.</summary>
	[PreserveSig]
	int GetProgramListCount();

	/// <summary>Fills <paramref name="info" /> for the program list at <paramref name="listIndex" />.</summary>
	[PreserveSig]
	int GetProgramListInfo(int listIndex, out ProgramListInfo info);

	/// <summary>
	/// Writes the name of program <paramref name="programIndex" /> in list <paramref name="listId" />
	/// into <paramref name="name" /> (a <c>String128</c> = <c>char16[128]</c> buffer the host owns).
	/// </summary>
	[PreserveSig]
	int GetProgramName(int listId, int programIndex, nint name);
}
