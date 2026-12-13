using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace NAudio.Vst3.Interop;

/// <summary>
/// Queue of automation/parameter-change points for a single parameter
/// (<c>Vst::IParamValueQueue</c>). Each point is a (sample-offset, normalised-value) pair; the
/// plug-in linearly interpolates between consecutive points across the process block.
/// </summary>
[GeneratedComInterface]
[Guid("01263A18-ED07-4F6F-98C9-D3564686F9BA")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal partial interface IParamValueQueue
{
	[PreserveSig]
	uint GetParameterId();

	[PreserveSig]
	int GetPointCount();

	[PreserveSig]
	int GetPoint(int index, out int sampleOffset, out double value);

	[PreserveSig]
	int AddPoint(int sampleOffset, double value, out int index);
}
