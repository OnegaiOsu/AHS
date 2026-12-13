namespace NAudio.Vst3.Interop;

/// <summary>
/// Single VST 3 event (<c>Vst::Event</c>) — header followed by a 16-byte-aligned discriminated
/// union of variant payloads. The union slot is exposed as a 48-byte opaque buffer; typed
/// accessors land in Phase 5 alongside the MIDI plumbing.
/// </summary>
/// <remarks>
/// <para>
/// Layout matches the C++ <c>Event</c> struct under <c>pragma pack(push, 16)</c>: the header
/// fields (<c>busIndex</c>, <c>sampleOffset</c>, <c>ppqPosition</c>, <c>flags</c>, <c>type</c>)
/// occupy bytes 0–19, then 4 bytes of compiler padding land the union at offset 24 so that its
/// 8-byte-aligned members (e.g. <see cref="F:NAudio.Vst3.Interop.DataEvent.Bytes" />) sit correctly.
/// </para>
/// <para>
/// 48 bytes is a generous over-allocation for the union — the largest known variant
/// (<see cref="T:NAudio.Vst3.Interop.NoteOnEvent" />) needs 20 bytes, and the note-expression variants (defined in
/// <c>ivstnoteexpression.h</c>) are smaller still.
/// </para>
/// </remarks>
internal struct Event
{
	public int BusIndex;

	public int SampleOffset;

	/// <summary>Position in the project, in quarter notes (<c>TQuarterNotes</c> = <c>double</c>).</summary>
	public double PpqPosition;

	public ushort Flags;

	public ushort Type;

	/// <summary>
	/// Padding so the union below lands at offset 24 — matching natural 8-byte alignment of the
	/// largest union member.
	/// </summary>
	private readonly int _padding;

	/// <summary>
	/// Opaque storage for the variant payload. Reinterpret as <see cref="T:NAudio.Vst3.Interop.NoteOnEvent" />,
	/// <see cref="T:NAudio.Vst3.Interop.NoteOffEvent" />, <see cref="T:NAudio.Vst3.Interop.PolyPressureEvent" />, <see cref="T:NAudio.Vst3.Interop.DataEvent" />, etc.
	/// according to <see cref="F:NAudio.Vst3.Interop.Event.Type" />.
	/// </summary>
	public unsafe fixed byte UnionData[24];
}
