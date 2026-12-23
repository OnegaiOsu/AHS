using System.Collections.Generic;
using System.Runtime.InteropServices.Marshalling;
using NAudio.Vst3.Interop;

namespace NAudio.Vst3.Hosting;

/// <summary>
/// Host-side managed implementation of <see cref="T:NAudio.Vst3.Interop.IParamValueQueue" /> — a list of
/// <c>(sampleOffset, normalisedValue)</c> automation points for a single parameter id, supplied
/// to the plug-in through <see cref="T:NAudio.Vst3.Hosting.Vst3HostParameterChanges" /> on the next <c>process</c> call.
/// </summary>
/// <remarks>
/// Instances are pooled by the owning <see cref="T:NAudio.Vst3.Hosting.Vst3HostParameterChanges" /> and reused block by
/// block — <see cref="M:NAudio.Vst3.Hosting.Vst3HostParamValueQueue.Configure(System.UInt32)" /> resets the id and clears any stale points.
/// </remarks>
[GeneratedComClass]
internal sealed partial class Vst3HostParamValueQueue : IParamValueQueue
{
	private uint _parameterId;

	private readonly List<(int SampleOffset, double Value)> _points = new List<(int, double)>(8);

	/// <summary>Reuses this queue for a new parameter id, clearing any previous points.</summary>
	public void Configure(uint parameterId)
	{
		_parameterId = parameterId;
		_points.Clear();
	}

	/// <summary>Host-side population — appends a point. Order matters; offsets should be monotonic.</summary>
	internal void Append(int sampleOffset, double value)
	{
		// HSAssist: a later value at the same offset replaces the one before (a queue holds one point per offset).
		if (_points.Count > 0 && _points[^1].SampleOffset == sampleOffset)
		{
			_points[^1] = (sampleOffset, value);
			return;
		}
		_points.Add((sampleOffset, value));
	}

	public uint GetParameterId()
	{
		return _parameterId;
	}

	public int GetPointCount()
	{
		return _points.Count;
	}

	public int GetPoint(int index, out int sampleOffset, out double value)
	{
		if ((uint)index >= (uint)_points.Count)
		{
			sampleOffset = 0;
			value = 0.0;
			return -2147024809;
		}
		(sampleOffset, value) = _points[index];
		return 0;
	}

	public int AddPoint(int sampleOffset, double value, out int index)
	{
		_points.Add((sampleOffset, value));
		index = _points.Count - 1;
		return 0;
	}
}
