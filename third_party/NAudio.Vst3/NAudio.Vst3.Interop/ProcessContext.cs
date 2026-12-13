namespace NAudio.Vst3.Interop;

/// <summary>
/// Audio processing context (<c>Vst::ProcessContext</c>) — host transport / tempo / time
/// information passed each block via <see cref="F:NAudio.Vst3.Interop.ProcessData.ProcessContext" />.
/// </summary>
internal struct ProcessContext
{
	/// <summary>Combination of <c>StatesAndFlags</c> (playing / recording / *Valid bits).</summary>
	public uint State;

	public double SampleRate;

	/// <summary>Project time in samples (always valid).</summary>
	public long ProjectTimeSamples;

	/// <summary>System time in nanoseconds (optional).</summary>
	public long SystemTime;

	/// <summary>Project time without loop (optional).</summary>
	public long ContinousTimeSamples;

	/// <summary>Musical position in quarter notes (optional).</summary>
	public double ProjectTimeMusic;

	/// <summary>Last bar start position in quarter notes (optional).</summary>
	public double BarPositionMusic;

	public double CycleStartMusic;

	public double CycleEndMusic;

	/// <summary>Tempo in BPM (optional).</summary>
	public double Tempo;

	public int TimeSigNumerator;

	public int TimeSigDenominator;

	public Chord Chord;

	public int SmpteOffsetSubframes;

	public FrameRate FrameRate;

	public int SamplesToNextClock;
}
