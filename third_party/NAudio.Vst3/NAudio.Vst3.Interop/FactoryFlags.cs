using System;

namespace NAudio.Vst3.Interop;

/// <summary>
/// VST 3 factory flags (<c>PFactoryInfo::FactoryFlags</c>) — describes how the host should treat
/// the plug-in factory.
/// </summary>
[Flags]
internal enum FactoryFlags
{
	None = 0,
	/// <summary>The host must not cache class info — class list may change each load.</summary>
	ClassesDiscardable = 1,
	/// <summary>Deprecated — ignored from Cubase/Nuendo 12 onwards.</summary>
	LicenseCheck = 2,
	/// <summary>Component must not be unloaded until process exit.</summary>
	ComponentNonDiscardable = 8,
	/// <summary>All factory strings are unicode. Set for every VST 3 plug-in in practice.</summary>
	Unicode = 0x10
}
