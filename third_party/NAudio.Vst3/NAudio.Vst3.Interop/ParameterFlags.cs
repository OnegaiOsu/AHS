using System;

namespace NAudio.Vst3.Interop;

/// <summary>
/// Parameter flags (<c>ParameterInfo::ParameterFlags</c>).
/// </summary>
[Flags]
internal enum ParameterFlags
{
	NoFlags = 0,
	CanAutomate = 1,
	IsReadOnly = 2,
	IsWrapAround = 4,
	IsList = 8,
	IsHidden = 0x10,
	IsProgramChange = 0x8000,
	IsBypass = 0x10000
}
