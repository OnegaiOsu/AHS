namespace NAudio.Vst3;

/// <summary>
/// The parsed contents of a <c>.vstpreset</c> file: the plug-in class id plus the state blobs.
/// Returned by <see cref="M:NAudio.Vst3.Vst3Preset.Read(System.IO.Stream)" />.
/// </summary>
public sealed class Vst3PresetContents
{
	/// <summary>
	/// The plug-in class id the preset belongs to, in raw-TUID hex (directly comparable with
	/// <see cref="P:NAudio.Vst3.Vst3ClassInfo.ClassId" />).
	/// </summary>
	public string ClassId { get; }

	/// <summary>The component (processor / DSP) state blob. Always present.</summary>
	public byte[] ComponentState { get; }

	/// <summary>The controller state blob, or null when the preset has no controller chunk.</summary>
	public byte[]? ControllerState { get; }

	/// <summary>The meta-info XML, or null when the preset has no meta-info chunk.</summary>
	public string? MetaInfoXml { get; }

	/// <summary>The preset format version declared in the header.</summary>
	public int FormatVersion { get; }

	internal Vst3PresetContents(string classId, byte[] componentState, byte[]? controllerState, string? metaInfoXml, int formatVersion)
	{
		ClassId = classId;
		ComponentState = componentState;
		ControllerState = controllerState;
		MetaInfoXml = metaInfoXml;
		FormatVersion = formatVersion;
	}
}
