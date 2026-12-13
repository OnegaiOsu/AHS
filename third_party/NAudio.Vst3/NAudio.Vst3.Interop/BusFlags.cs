using System;

namespace NAudio.Vst3.Interop;

/// <summary>
/// Bus flags (<c>BusInfo::BusFlags</c>).
/// </summary>
[Flags]
internal enum BusFlags : uint
{
	None = 0u,
	/// <summary>Bus should be activated by default after instantiation.</summary>
	DefaultActive = 1u,
	/// <summary>Bus carries control-voltage data instead of audio (VST 3.7.0+).</summary>
	IsControlVoltage = 2u
}
