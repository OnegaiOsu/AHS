namespace NAudio.Vst3.Interop;

/// <summary>
/// Audio processing block payload (<c>Vst::ProcessData</c>) — input/output buffers, parameter
/// changes, events, and context, all passed to <c>IAudioProcessor::process</c> each block.
/// </summary>
internal struct ProcessData
{
	public int ProcessMode;

	public int SymbolicSampleSize;

	public int NumSamples;

	public int NumInputs;

	public int NumOutputs;

	/// <summary>Pointer to an array of <see cref="T:NAudio.Vst3.Interop.AudioBusBuffers" />, one per input bus.</summary>
	public nint Inputs;

	/// <summary>Pointer to an array of <see cref="T:NAudio.Vst3.Interop.AudioBusBuffers" />, one per output bus.</summary>
	public nint Outputs;

	/// <summary>Native <c>IParameterChanges*</c> (in).</summary>
	public nint InputParameterChanges;

	/// <summary>Native <c>IParameterChanges*</c> (out, optional).</summary>
	public nint OutputParameterChanges;

	/// <summary>Native <c>IEventList*</c> (in, optional).</summary>
	public nint InputEvents;

	/// <summary>Native <c>IEventList*</c> (out, optional).</summary>
	public nint OutputEvents;

	/// <summary>Pointer to <see cref="F:NAudio.Vst3.Interop.ProcessData.ProcessContext" /> (optional, but most welcome).</summary>
	public nint ProcessContext;
}
