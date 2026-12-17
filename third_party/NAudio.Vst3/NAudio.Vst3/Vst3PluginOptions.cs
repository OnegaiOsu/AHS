namespace NAudio.Vst3;

/// <summary>How the plug-in is told it is being run (<c>ProcessSetup::processMode</c>, <c>ProcessData::processMode</c>).</summary>
public enum Vst3ProcessMode
{
	/// <summary>kRealtime: the audio device is calling; plug-ins may load and stream in the background.</summary>
	Realtime = 0,
	/// <summary>kPrefetch: faster than real time, but not offline.</summary>
	Prefetch = 1,
	/// <summary>kOffline: a bounce. Some plug-ins stop streaming (or load samples) in this mode.</summary>
	Offline = 2
}

/// <summary>
/// HSAssist addition: how a <see cref="Vst3Plugin"/> presents itself to the plug-in. The defaults are
/// what 3.3.0 always did (kOffline, no note ids, kIsLive events, a stopped default context, no context
/// for effects, no output lists), so existing callers are unchanged; callers opt in.
/// </summary>
public sealed class Vst3PluginOptions
{
	/// <summary>The process mode of <c>setupProcessing</c> and of every process call. Use <see cref="Vst3ProcessMode.Realtime"/> for playback on a device.</summary>
	public Vst3ProcessMode ProcessMode { get; init; } = Vst3ProcessMode.Offline;

	/// <summary>Scheduled notes carry a unique <c>noteId</c> (the note-off carries the same one) instead of -1.</summary>
	public bool UniqueNoteIds { get; init; }

	/// <summary><c>Event::flags</c> of notes the host sends (1 = kIsLive).</summary>
	public ushort EventFlags { get; init; } = 1;

	/// <summary>The default (free-running) context an instrument sees says the transport is playing (kPlaying).</summary>
	public bool DefaultContextPlaying { get; init; }

	/// <summary>Effects get a <c>ProcessContext</c> too (the musical context, else the default one), so tempo-synced effects see a tempo.</summary>
	public bool EffectContext { get; init; }

	/// <summary>The plug-in gets an (empty, discarding) <c>outputEvents</c> list and <c>outputParameterChanges</c> instead of null pointers.</summary>
	public bool OutputLists { get; init; }

	/// <summary>Diagnostic only: the 3.3.0 scheduling, which sends every earlier scheduled event again whenever a new one is scheduled.</summary>
	public bool LegacyScheduleReplay { get; init; }

	/// <summary>Settings for a bounce or a render (kOffline), with the same host services as <see cref="Live"/>, so both sound the same.</summary>
	public static Vst3PluginOptions Offline => new() { ProcessMode = Vst3ProcessMode.Offline, UniqueNoteIds = true, DefaultContextPlaying = true, EffectContext = true, OutputLists = true };

	/// <summary>Settings for playback on a device (real time, with everything the host should offer).</summary>
	public static Vst3PluginOptions Live => new() { ProcessMode = Vst3ProcessMode.Realtime, UniqueNoteIds = true, DefaultContextPlaying = true, EffectContext = true, OutputLists = true };
}

/// <summary>One event as it went to the plug-in (diagnostics: see <see cref="Vst3Plugin.BlockObserver"/>).</summary>
public readonly record struct Vst3EventInfo(int Type, int SampleOffset, int Channel, int Pitch, int NoteId, float Velocity, int Flags);

/// <summary>One bus of a plug-in's component (diagnostics: see <see cref="Vst3Plugin.DescribeBuses"/>).</summary>
public sealed record Vst3BusDescription(string Media, string Direction, int Index, string Name, int Channels, bool Main, bool DefaultActive, bool HostActivated);
