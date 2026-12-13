namespace NAudio.Vst3.Interop;

/// <summary>
/// Parameter descriptor (<c>Vst::ParameterInfo</c>). Returned by
/// <c>IEditController::getParameterInfo</c>.
/// </summary>
internal struct ParameterInfo
{
	/// <summary>Unique parameter identifier (<c>ParamID</c> = <c>uint32</c>).</summary>
	public uint Id;

	/// <summary>UTF-16 title (<c>String128</c>).</summary>
	public unsafe fixed char Title[128];

	/// <summary>UTF-16 short title.</summary>
	public unsafe fixed char ShortTitle[128];

	/// <summary>UTF-16 unit string (e.g. <c>"dB"</c>).</summary>
	public unsafe fixed char Units[128];

	/// <summary>0 = continuous; 1 = toggle; &gt;1 = discrete step count.</summary>
	public int StepCount;

	/// <summary>Default normalised value, range [0, 1].</summary>
	public double DefaultNormalizedValue;

	/// <summary>Owning unit id (<c>UnitID</c> = <c>int32</c>).</summary>
	public int UnitId;

	/// <summary>Combination of <see cref="T:NAudio.Vst3.Interop.ParameterFlags" />.</summary>
	public int Flags;
}
