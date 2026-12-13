using System;

namespace NAudio.Vst3.Interop;

/// <summary>
/// Restart-component flags (<c>RestartFlags</c>) — passed to
/// <c>IComponentHandler::restartComponent</c> when plug-in state requires the host to re-query
/// parameters, buses, latency, etc.
/// </summary>
[Flags]
internal enum RestartFlags
{
	ReloadComponent = 1,
	IoChanged = 2,
	ParamValuesChanged = 4,
	LatencyChanged = 8,
	ParamTitlesChanged = 0x10,
	MidiCCAssignmentChanged = 0x20,
	NoteExpressionChanged = 0x40,
	IoTitlesChanged = 0x80,
	PrefetchableSupportChanged = 0x100,
	RoutingInfoChanged = 0x200,
	KeyswitchChanged = 0x400,
	ParamIDMappingChanged = 0x800
}
