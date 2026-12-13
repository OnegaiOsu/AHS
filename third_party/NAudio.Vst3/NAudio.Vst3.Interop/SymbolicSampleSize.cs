namespace NAudio.Vst3.Interop;

/// <summary>
/// Symbolic sample size (<c>Vst::SymbolicSampleSizes</c>) — single- or double-precision processing.
/// </summary>
internal enum SymbolicSampleSize
{
	/// <summary>32-bit floating-point samples (<c>kSample32</c>).</summary>
	Sample32,
	/// <summary>64-bit floating-point samples (<c>kSample64</c>).</summary>
	Sample64
}
