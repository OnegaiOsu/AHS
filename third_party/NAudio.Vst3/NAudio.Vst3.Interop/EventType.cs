namespace NAudio.Vst3.Interop;

/// <summary>
/// Event type discriminator (<c>Vst::Event::EventTypes</c>).
/// </summary>
internal enum EventType : ushort
{
	NoteOn = 0,
	NoteOff = 1,
	Data = 2,
	PolyPressure = 3,
	NoteExpressionValue = 4,
	NoteExpressionText = 5,
	Chord = 6,
	Scale = 7,
	NoteExpressionIntValue = 8,
	LegacyMIDICCOut = ushort.MaxValue
}
