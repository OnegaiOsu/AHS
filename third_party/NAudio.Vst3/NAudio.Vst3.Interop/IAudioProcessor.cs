using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace NAudio.Vst3.Interop;

/// <summary>
/// VST 3 audio processing interface (<c>Vst::IAudioProcessor</c>). Required on every audio module
/// class alongside <see cref="T:NAudio.Vst3.Interop.IComponent" />. Defined in
/// <c>pluginterfaces/vst/ivstaudioprocessor.h</c>.
/// </summary>
/// <remarks>
/// <para>
/// The interface is a peer of <see cref="T:NAudio.Vst3.Interop.IComponent" />, not a base — the same class implements
/// both, and the host queries for each via <c>queryInterface</c>.
/// </para>
/// <para>
/// <see cref="M:NAudio.Vst3.Interop.IAudioProcessor.Process(NAudio.Vst3.Interop.ProcessData@)" /> runs on the realtime audio thread; everything else runs on the host's
/// setup thread.
/// </para>
/// </remarks>
[GeneratedComInterface]
[Guid("42043F99-B7DA-453C-A569-E79D9AAEC33D")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal partial interface IAudioProcessor
{
	/// <summary>
	/// Try to set a wanted speaker arrangement for inputs and outputs.
	/// </summary>
	/// <param name="inputs">Pointer to an array of <c>SpeakerArrangement</c> (<c>uint64*</c>).</param>
	/// <param name="numIns">Number of entries in <paramref name="inputs" />.</param>
	/// <param name="outputs">Pointer to an array of <c>SpeakerArrangement</c>.</param>
	/// <param name="numOuts">Number of entries in <paramref name="outputs" />.</param>
	[PreserveSig]
	int SetBusArrangements(nint inputs, int numIns, nint outputs, int numOuts);

	/// <summary>Gets the bus arrangement for a given direction and index.</summary>
	[PreserveSig]
	int GetBusArrangement(BusDirection dir, int index, ref ulong arr);

	/// <summary>Asks whether a given <see cref="T:NAudio.Vst3.Interop.SymbolicSampleSize" /> is supported.</summary>
	[PreserveSig]
	int CanProcessSampleSize(int symbolicSampleSize);

	/// <summary>Returns the plug-in's group delay in samples.</summary>
	[PreserveSig]
	uint GetLatencySamples();

	[PreserveSig]
	int SetupProcessing(ref ProcessSetup setup);

	/// <summary>
	/// Toggles processing on/off. Called with <c>true</c> before any <see cref="M:NAudio.Vst3.Interop.IAudioProcessor.Process(NAudio.Vst3.Interop.ProcessData@)" /> calls
	/// and with <c>false</c> when processing stops. May be invoked on the UI or processing thread.
	/// </summary>
	[PreserveSig]
	int SetProcessing(byte state);

	/// <summary>The realtime process call. Audio thread only.</summary>
	[PreserveSig]
	int Process(ref ProcessData data);

	/// <summary>Tail length in samples (e.g. reverb decay). Used for offline rendering tails.</summary>
	[PreserveSig]
	uint GetTailSamples();
}
