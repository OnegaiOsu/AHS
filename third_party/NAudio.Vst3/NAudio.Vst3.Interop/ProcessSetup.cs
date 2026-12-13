namespace NAudio.Vst3.Interop;

/// <summary>
/// Audio processing setup (<c>Vst::ProcessSetup</c>) passed to
/// <c>IAudioProcessor::setupProcessing</c>.
/// </summary>
internal struct ProcessSetup
{
	public int ProcessMode;

	public int SymbolicSampleSize;

	public int MaxSamplesPerBlock;

	public double SampleRate;
}
