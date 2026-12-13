namespace NAudio.Vst3.Interop;

/// <summary>
/// VST 3 host-result code (the SDK's <c>tresult</c>; equivalent to a Windows COM <c>HRESULT</c>).
/// All plug-in entry points return this. Use <see cref="T:NAudio.Vst3.Interop.TResultCodes" /> for the well-known values.
/// </summary>
internal static class TResultCodes
{
	/// <summary>S_OK / kResultOk — operation succeeded.</summary>
	public const int Ok = 0;

	/// <summary>kResultTrue — alias for <see cref="F:NAudio.Vst3.Interop.TResultCodes.Ok" />.</summary>
	public const int True = 0;

	/// <summary>S_FALSE / kResultFalse — operation completed but the result is "false".</summary>
	public const int False = 1;

	/// <summary>E_NOINTERFACE / kNoInterface.</summary>
	public const int NoInterface = -2147467262;

	/// <summary>E_INVALIDARG / kInvalidArgument.</summary>
	public const int InvalidArgument = -2147024809;

	/// <summary>E_NOTIMPL / kNotImplemented.</summary>
	public const int NotImplemented = -2147467263;

	/// <summary>E_FAIL / kInternalError.</summary>
	public const int InternalError = -2147467259;

	/// <summary>E_UNEXPECTED / kNotInitialized.</summary>
	public const int NotInitialized = -2147418113;

	/// <summary>E_OUTOFMEMORY / kOutOfMemory.</summary>
	public const int OutOfMemory = -2147024882;
}
