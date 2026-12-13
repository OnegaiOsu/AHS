namespace NAudio.Vst3;

/// <summary>
/// Coarse classification of a VST 3 audio plug-in, derived from its sub-categories — the same
/// instrument-vs-effect split DAWs use to offer curated, type-filtered plug-in pickers.
/// </summary>
public enum Vst3PlugKind
{
	/// <summary>Not an instantiable audio plug-in (e.g. a component-controller or service class).</summary>
	Other,
	/// <summary>An audio effect — processes an audio input to an audio output.</summary>
	Effect,
	/// <summary>An instrument (VSTi) — generates audio from note/MIDI events.</summary>
	Instrument
}
