using System;

namespace NAudio.Vst3.Interop;

/// <summary>Event flags (<c>Vst::Event::EventFlags</c>).</summary>
[Flags]
internal enum EventFlags : ushort
{
	None = 0,
	IsLive = 1,
	UserReserved1 = 0x4000,
	UserReserved2 = 0x8000
}
