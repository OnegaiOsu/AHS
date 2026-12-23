using System;
using System.Runtime.InteropServices.Marshalling;
using NAudio.Vst3.Interop;

namespace NAudio.Vst3.Hosting;

/// <summary>
/// Host-side <c>IComponentHandler</c> (+ <c>IComponentHandler2</c>) implementation passed to a
/// plug-in's <c>IEditController</c> via <c>setComponentHandler</c>. <c>PerformEdit</c> routes
/// editor-driven parameter changes back into the owning <see cref="T:NAudio.Vst3.Vst3Plugin" /> so the audio
/// thread sees them on the next <c>process()</c> call via <c>IParameterChanges</c>.
/// </summary>
/// <remarks>
/// JUCE-wrapped plug-ins (e.g. Tonex, ValhallaVintageVerb) pump their own UI→DSP edits through an
/// internal value tree, so they appear to work even when the host drops <c>PerformEdit</c>;
/// plug-ins built on the Steinberg SDK helpers (e.g. Arturia) genuinely depend on the host
/// forwarding the edit through <c>inputParameterChanges</c> for the DSP to receive it.
/// </remarks>
[GeneratedComClass]
internal sealed partial class Vst3ComponentHandler : IComponentHandler, IComponentHandler2
{
	private readonly Action<uint, double>? _onPerformEdit;

	private readonly Action<int>? _onRestart;

	/// <summary>HSAssist: the mouse took hold of a control (true) or let go of it (false).</summary>
	private readonly Action<uint, bool>? _onHold;

	public Vst3ComponentHandler(Action<uint, double>? onPerformEdit = null, Action<int>? onRestart = null, Action<uint, bool>? onHold = null)
	{
		_onPerformEdit = onPerformEdit;
		_onRestart = onRestart;
		_onHold = onHold;
	}

	public int BeginEdit(uint id)
	{
		_onHold?.Invoke(id, true);
		return 0;
	}

	public int PerformEdit(uint id, double valueNormalized)
	{
		_onPerformEdit?.Invoke(id, valueNormalized);
		return 0;
	}

	public int EndEdit(uint id)
	{
		_onHold?.Invoke(id, false);
		return 0;
	}

	public int RestartComponent(int flags)
	{
		_onRestart?.Invoke(flags);
		return 0;
	}

	public int SetDirty(byte state)
	{
		return 0;
	}

	public int RequestOpenEditor(nint name)
	{
		return -2147467263;
	}

	public int StartGroupEdit()
	{
		return 0;
	}

	public int FinishGroupEdit()
	{
		return 0;
	}
}
