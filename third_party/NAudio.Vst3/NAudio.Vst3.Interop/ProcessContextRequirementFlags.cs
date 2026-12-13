using System;

namespace NAudio.Vst3.Interop;

/// <summary>
/// Process-context requirement flags (<c>IProcessContextRequirements::Flags</c>) — bitmask
/// returned by VST 3.7+ plug-ins to declare which <see cref="T:NAudio.Vst3.Interop.ProcessContext" /> fields they read.
/// </summary>
[Flags]
internal enum ProcessContextRequirementFlags : uint
{
	NeedSystemTime = 1u,
	NeedContinousTimeSamples = 2u,
	NeedProjectTimeMusic = 4u,
	NeedBarPositionMusic = 8u,
	NeedCycleMusic = 0x10u,
	NeedSamplesToNextClock = 0x20u,
	NeedTempo = 0x40u,
	NeedTimeSignature = 0x80u,
	NeedChord = 0x100u,
	NeedFrameRate = 0x200u,
	NeedTransportState = 0x400u
}
