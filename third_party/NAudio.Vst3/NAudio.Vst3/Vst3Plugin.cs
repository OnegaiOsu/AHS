using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Threading;
using NAudio.Vst3.Hosting;
using NAudio.Vst3.Interop;

namespace NAudio.Vst3;

/// <summary>
/// An instantiated, activated, processing-ready VST 3® audio-effect plug-in.
/// </summary>
/// <remarks>
/// <para>
/// Phase 2 surface — stereo-in / stereo-out audio effects only. Plug-ins that cannot accept a
/// stereo bus arrangement, or that do not have at least one audio input and one audio output
/// bus, are rejected at construction with an <see cref="T:System.InvalidOperationException" />.
/// </para>
/// <para>
/// Lifecycle: instantiation runs the full SDK start-up dance — <c>createInstance</c> →
/// <c>queryInterface(IAudioProcessor)</c> → <c>initialize</c> → <c>setBusArrangements(stereo)</c>
/// → <c>setupProcessing</c> → <c>activateBus(in)</c> → <c>activateBus(out)</c> →
/// <c>setActive(true)</c> → <c>setProcessing(true)</c>. <see cref="M:NAudio.Vst3.Vst3Plugin.Dispose" /> tears down in
/// reverse. <see cref="M:NAudio.Vst3.Vst3Plugin.Process(System.ReadOnlySpan{System.Single},System.Span{System.Single},System.Int32)" /> may be called repeatedly between those two.
/// </para>
/// <para>
/// The owning <see cref="T:NAudio.Vst3.Vst3Module" /> must outlive every <see cref="T:NAudio.Vst3.Vst3Plugin" /> it creates.
/// </para>
/// <para>
/// <b>Threading and disposal.</b> <see cref="M:NAudio.Vst3.Vst3Plugin.Process(System.ReadOnlySpan{System.Single},System.Span{System.Single},System.Int32)" /> runs on the audio thread, while the
/// lifecycle, parameter and state calls run on the host's control thread. <see cref="M:NAudio.Vst3.Vst3Plugin.Dispose" />
/// is <b>not</b> synchronised against an in-flight <see cref="M:NAudio.Vst3.Vst3Plugin.Process(System.ReadOnlySpan{System.Single},System.Span{System.Single},System.Int32)" /> — disposing while the
/// audio thread is inside <see cref="M:NAudio.Vst3.Vst3Plugin.Process(System.ReadOnlySpan{System.Single},System.Span{System.Single},System.Int32)" /> releases the native objects underneath it. Stop the
/// plug-in and remove it from the audio graph (so no further <see cref="M:NAudio.Vst3.Vst3Plugin.Process(System.ReadOnlySpan{System.Single},System.Span{System.Single},System.Int32)" /> call can run)
/// before disposing it.
/// </para>
/// </remarks>
public sealed class Vst3Plugin : IDisposable
{
	/// <summary>An event scheduled against the plug-in's absolute sample timeline.</summary>
	private readonly struct ScheduledEvent(long sampleTime, Event nativeEvent, long sequence)
	{
		public long SampleTime { get; } = sampleTime;

		/// <summary>Order of scheduling: events at the same sample keep it (a note-off before a note-on of the same pitch).</summary>
		public long Sequence { get; } = sequence;

		public Event NativeEvent { get; } = nativeEvent;
	}

	private IComponent? _component;

	private IAudioProcessor? _processor;

	/// <summary>AHS: <see cref="_processor" />'s own interface pointer (the wrapper holds the reference) and its process function, for the audio thread.</summary>
	private nint _processorPtr;

	private unsafe delegate* unmanaged[Stdcall]<nint, ProcessData*, int> _processFunction;

	/// <summary>AHS: IAudioProcessor::process in the interface's table (three of FUnknown, then the seventh of its own).</summary>
	internal const int ProcessSlot = 9;

	private IEditController? _controller;

	private Vst3HostApplication? _hostApp;

	private nint _hostUnknown;

	private nint _componentHandlerUnknown;

	private nint _componentCpPtr;

	private nint _controllerCpPtr;

	private int _inputChannels;

	private int _outputChannels;

	private ulong _inputArrangement;

	private ulong _outputArrangement;

	private int _inputBusCount;

	private int _outputBusCount;

	private unsafe float** _inputBuffers;

	private unsafe float** _outputBuffers;

	private unsafe nint* _inputChannelPtrs;

	private unsafe nint* _outputChannelPtrs;

	private unsafe AudioBusBuffers* _inputBus;

	private unsafe AudioBusBuffers* _outputBus;

	/// <summary>AHS: each bus's negotiated arrangement (index 0 is the main bus), for the aux buses' channel counts.</summary>
	private ulong[] _inputArrangements = Array.Empty<ulong>();

	private ulong[] _outputArrangements = Array.Empty<ulong>();

	/// <summary>AHS: this instance's own aux-bus memory: silence for side-chain inputs, a sink for extra outputs.</summary>
	private unsafe float* _auxSilence;

	private unsafe float* _auxSink;

	private unsafe nint* _auxInputPtrs;

	private unsafe nint* _auxOutputPtrs;

	/// <summary>AHS: channel pointers each aux bus gets (a plug-in that ignores the channel count still finds memory).</summary>
	private const int AuxPointerSlots = 32;

	/// <summary>
	/// AHS: who is inside the processor. 0: nobody; 1: <see cref="Process" /> (the audio thread); 2: a state
	/// change (loading a state or preset, which stops processing around setState, or dispose) holds it. A state call waits for the block in flight to end; a block
	/// that comes while a state call holds the processor is skipped (silence) instead of running beside it.
	/// </summary>
	private int _gate;

	private int _holdOwner;

	private int _holdDepth;

	/// <summary>AHS: blocks skipped because a state call held the processor (diagnostics, tests).</summary>
	public long SkippedBlocks => Interlocked.Read(ref _skippedBlocks);

	private long _skippedBlocks;

	private Vst3HostParameterChanges? _inputChanges;

	private nint _inputChangesPtr;

	private ulong _lastOutputSilenceFlags;

	private readonly bool _isInstrument;

	private Vst3HostEventList? _inputEvents;

	private nint _inputEventsPtr;

	private bool _eventInputActive;

	private readonly List<ScheduledEvent> _scheduledEvents = new List<ScheduledEvent>();

	private int _scheduleCursor;

	private bool _scheduleSorted = true;

	private long _samplePosition;

	private long _scheduleSequence;

	private int _noteIdCounter;

	private readonly Dictionary<int, Queue<int>> _openNoteIds = new Dictionary<int, Queue<int>>();

	private Vst3HostEventList? _outputEvents;

	private nint _outputEventsPtr;

	private Vst3HostParameterChanges? _outputChanges;

	private nint _outputChangesPtr;

	private readonly ConcurrentQueue<(long TargetSample, Event Ev)> _liveEvents = new ConcurrentQueue<(long, Event)>();

	private readonly List<(long TargetSample, Event Ev)> _pendingLiveEvents = new List<(long, Event)>();

	private readonly ConcurrentDictionary<int, byte> _activeNotes = new ConcurrentDictionary<int, byte>();

	private readonly ConcurrentQueue<Event> _immediateEvents = new ConcurrentQueue<Event>();

	private readonly ConcurrentQueue<(uint Id, double Value)> _immediateParamChanges = new ConcurrentQueue<(uint, double)>();

	/// <summary>
	/// AHS: what the plug-in reported by itself in its blocks (a meter, a knob it moves), for its window. The places are made once, so
	/// the audio thread only writes a number and a mark; the UI thread shows them (<see cref="ShowReported" />).
	/// </summary>
	private Dictionary<uint, Reported> _reported = new Dictionary<uint, Reported>();

	private int _anyReported;

	/// <summary>AHS: the thread that is telling the controller what was reported (0: none). What the plug-in says to that is no edit.</summary>
	private int _showingOn;

	/// <summary>AHS: a value just set by hand or by the app is not shown over for this long, ms.</summary>
	private const int HandHolds = 500;

	/// <summary>AHS: how many values its window got by <see cref="ShowReported" />. On the UI thread.</summary>
	public int ReportsShown { get; private set; }

	private sealed class Reported
	{
		public double Value;
		/// <summary>1: a value the window was not told yet.</summary>
		public int New;
		/// <summary>A curve plays it, until a hand or the app sets it: its window follows the curve.</summary>
		public bool Curve;
		/// <summary>The mouse has it.</summary>
		public bool Held;
		/// <summary>Up to here it stays as it was set (<see cref="Environment.TickCount64" />).</summary>
		public long HoldsUntil;
	}

	private readonly List<nint> _sysexBuffersThisBlock = new List<nint>();

	private Vst3MusicalContext? _musicalContext;

	/// <summary>AHS: with <see cref="_musicalContext" />: the time no seek or loop turns back, and the loop in quarter notes (0, 0: none).</summary>
	private long _continuousSamples;

	private double _cycleStart;

	private double _cycleEnd;

	// AHS: a sequence counter instead of a lock (odd while the audio thread writes the two fields below), so a
	// parameter moved in the plug-in's window never makes the audio thread wait.
	private int _clockSequence;

	private long _blockStartSample;

	private long _blockStartTimestampTicks;

	private nint _midiMappingPtr;

	private readonly Dictionary<short, uint> _midiCcToParam = new Dictionary<short, uint>();

	private bool _hasProgramChange;

	private uint _programChangeParamId;

	private int _programChangeStepCount;

	private int _programChangeUnitId;

	private readonly ConcurrentQueue<(long TargetSample, uint Id, double Value)> _liveParamChanges = new ConcurrentQueue<(long, uint, double)>();

	private readonly List<(long TargetSample, uint Id, double Value)> _pendingLiveParamChanges = new List<(long, uint, double)>();

	private nint _unitInfoPtr;

	private bool _initialized;

	private bool _controllerInitialized;

	private bool _hasSeparateController;

	/// <summary>AHS: the halves that were connected to the other one, each by itself.</summary>
	private bool _componentConnected;

	private bool _controllerConnected;

	/// <summary>AHS: its owner let go of it.</summary>
	private bool _closed;

	/// <summary>AHS: plug-ins that were let go of inside a block they never ended: all of theirs stays until the process ends.</summary>
	private static readonly List<Vst3Plugin> LeftRunning = new List<Vst3Plugin>();

	private bool _active;

	private bool _processing;

	/// <summary>AHS: a window of it was made: something may have been turned in it.</summary>
	private bool _hadView;

	private int _latencySamples;

	/// <summary>Wire-format version for the bundle written by <see cref="M:NAudio.Vst3.Vst3Plugin.SaveState" />.</summary>
	private const int StateVersion = 1;

	/// <summary>The class descriptor this plug-in was instantiated from.</summary>
	public Vst3ClassInfo ClassInfo { get; }

	/// <summary>Sample rate configured at <c>setupProcessing</c> time.</summary>
	public int SampleRate { get; }

	/// <summary>Maximum samples per <see cref="M:NAudio.Vst3.Vst3Plugin.Process(System.ReadOnlySpan{System.Single},System.Span{System.Single},System.Int32)" /> block.</summary>
	public int MaxBlockSize { get; }

	/// <summary>
	/// Number of input channels negotiated with the plug-in via <c>setBusArrangements</c>. The host
	/// first tries stereo; if the plug-in refuses, we accept its declared default and use that
	/// arrangement instead. Mono (1) and stereo (2) are the only counts currently supported.
	/// </summary>
	public int InputChannelCount => _inputChannels;

	/// <summary>
	/// Number of output channels negotiated with the plug-in via <c>setBusArrangements</c>. See
	/// <see cref="P:NAudio.Vst3.Vst3Plugin.InputChannelCount" /> for the negotiation strategy.
	/// </summary>
	public int OutputChannelCount => _outputChannels;

	/// <summary>
	/// Reported by <c>IAudioProcessor::getLatencySamples</c> after activation. A plug-in may change
	/// its latency at runtime (e.g. switching an EQ to linear phase, or enabling oversampling); when
	/// it does it raises <c>restartComponent(kLatencyChanged)</c>, which re-queries this value and
	/// fires <see cref="E:NAudio.Vst3.Vst3Plugin.LatencyChanged" />. Reads are atomic (volatile).
	/// </summary>
	public uint LatencySamples => (uint)Volatile.Read(in _latencySamples);

	/// <summary>
	/// Reported by <c>IAudioProcessor::getTailSamples</c> after activation. <c>0</c> = no tail;
	/// <c>uint.MaxValue</c> = infinite (sustained reverb, feedback loops). Useful for offline
	/// rendering to know how much silence to feed after the input ends.
	/// </summary>
	public uint TailSamples { get; private set; }

	/// <summary>
	/// Every parameter the plug-in's edit controller advertises, in declaration order. The
	/// collection itself is built once at construction; individual <see cref="T:NAudio.Vst3.Vst3Parameter" />
	/// values are live and round-trip to the controller on each property access.
	/// </summary>
	public Vst3ParameterCollection Parameters { get; private set; }

	/// <summary>
	/// The plug-in's units (the <c>IUnitInfo</c> hierarchy), or an empty list when the plug-in does
	/// not implement <c>IUnitInfo</c>. The root unit (id 0) is present whenever any unit is.
	/// </summary>
	public IReadOnlyList<Vst3Unit> Units { get; private set; } = Array.Empty<Vst3Unit>();

	/// <summary>
	/// The plug-in's program lists (its factory presets, grouped), or an empty list when the plug-in
	/// does not implement <c>IUnitInfo</c>. Select a program with <see cref="M:NAudio.Vst3.Vst3Plugin.SendProgramChange(System.Int32,System.Int64)" /> /
	/// <see cref="M:NAudio.Vst3.Vst3Plugin.EnqueueProgramChange(System.Int32)" />; read the current one via <see cref="P:NAudio.Vst3.Vst3Plugin.CurrentProgram" />.
	/// </summary>
	public IReadOnlyList<Vst3ProgramList> ProgramLists { get; private set; } = Array.Empty<Vst3ProgramList>();

	/// <summary>
	/// The program list the program-change parameter selects from — resolved via that parameter's
	/// owning unit, or the sole list when there is exactly one. <c>null</c> when the plug-in exposes
	/// no program list (or no program-change parameter to tie one to).
	/// </summary>
	public Vst3ProgramList? ActiveProgramList { get; private set; }

	/// <summary>
	/// The currently-selected program index (the inverse of what <see cref="M:NAudio.Vst3.Vst3Plugin.SendProgramChange(System.Int32,System.Int64)" />
	/// writes), or <c>-1</c> when the plug-in has no program-change parameter. Read from the
	/// parameter's current normalised value, so it reflects program changes the plug-in's own UI made.
	/// </summary>
	public int CurrentProgram
	{
		get
		{
			if (!_hasProgramChange)
			{
				return -1;
			}
			int num = ((_programChangeStepCount > 0) ? _programChangeStepCount : 127);
			return (int)Math.Round(GetParameterNormalized(_programChangeParamId) * (double)num);
		}
	}

	/// <summary>
	/// <c>true</c> when the plug-in's <c>IEditController</c> is a separate object from its
	/// <c>IComponent</c> (the two-object model). Informational only — both shapes are handled
	/// transparently by the public API.
	/// </summary>
	public bool HasSeparateController => _hasSeparateController;

	/// <summary>
	/// Magic header for the byte-blob produced by <see cref="M:NAudio.Vst3.Vst3Plugin.SaveState" /> — <c>"V3ST"</c>
	/// followed by an <see cref="T:System.Int32" /> format version.
	/// </summary>
	private static ReadOnlySpan<byte> StateMagic => "V3ST"u8;

	/// <summary>
	/// <c>true</c> when this plug-in is an instrument (VSTi) — it has an event input bus and
	/// generates audio from scheduled notes rather than processing an audio input.
	/// </summary>
	public bool IsInstrument => _isInstrument;

	/// <summary>
	/// Bitfield of the most recent block's per-channel output-silence flags as set by the plug-in
	/// (bit <c>N</c> = output channel <c>N</c> is silent). VST 3 plug-ins write this on the output
	/// bus to let the host skip dead channels; the SDK helper does this consistently, plain
	/// <c>AudioEffect</c>-derived plug-ins sometimes do not. Exposed as a diagnostic only — the
	/// built-in tail detector in <see cref="T:NAudio.Vst3.Vst3EffectSampleProvider" /> does <b>not</b> consult it
	/// (it gates on output RMS, since some plug-ins never set the flag). Treat it as an optional hint
	/// if you implement your own tail logic.
	/// </summary>
	public ulong LastOutputSilenceFlags => _lastOutputSilenceFlags;

	/// <summary>
	/// <c>true</c> when the plug-in advertises MIDI-controller → parameter assignments (via
	/// <c>IMidiMapping</c>), i.e. <see cref="M:NAudio.Vst3.Vst3Plugin.SendControlChange(System.Int32,System.Double,System.Int64)" /> can route at least one controller.
	/// </summary>
	public bool SupportsMidiControllers => _midiCcToParam.Count > 0;

	/// <summary>
	/// <c>true</c> when the plug-in exposes a program-change parameter (one flagged
	/// <c>IsProgramChange</c>), i.e. <see cref="M:NAudio.Vst3.Vst3Plugin.SendProgramChange(System.Int32,System.Int64)" /> / <see cref="M:NAudio.Vst3.Vst3Plugin.EnqueueProgramChange(System.Int32)" />
	/// can select a program.
	/// </summary>
	public bool SupportsProgramChange => _hasProgramChange;

	/// <summary>
	/// Raised when the plug-in reports a latency change at runtime (via
	/// <c>restartComponent(kLatencyChanged)</c>) and <see cref="P:NAudio.Vst3.Vst3Plugin.LatencySamples" /> has been updated.
	/// A host wiring this for live playback should treat it as "rebuild the processing graph": the new
	/// latency only takes audible effect once downstream delay compensation is recomputed. Fired on the
	/// thread the plug-in calls <c>restartComponent</c> from (typically its UI/edit thread), so a
	/// handler that touches the audio graph must marshal as needed.
	/// </summary>
	public event EventHandler? LatencyChanged;

	/// <summary>AHS: how the plug-in is presented (process mode, note ids, contexts); see <see cref="Vst3PluginOptions"/>.</summary>
	public Vst3PluginOptions Options { get; }

	/// <summary>
	/// AHS diagnostics: when set, called on the processing thread for each block with the events given to the plug-in
	/// (block start sample, frames, events, count). Allocation-free once the buffer is big enough; leave null in production.
	/// </summary>
	public Action<long, int, Vst3EventInfo[], int>? BlockObserver { get; set; }

	private Vst3EventInfo[] _observed = new Vst3EventInfo[256];

	private int _observedCount;

	/// <summary>What <c>IProcessContextRequirements</c> the plug-in declared (0 if it does not implement it).</summary>
	public uint ProcessContextRequirements { get; private set; }

	/// <summary>The audio and event buses the component declares, and which of them the host activated.</summary>
	public IReadOnlyList<Vst3BusDescription> DescribeBuses()
	{
		List<Vst3BusDescription> list = new List<Vst3BusDescription>();
		IComponent component = _component ?? throw new ObjectDisposedException("Vst3Plugin");
		foreach (MediaType media in new MediaType[2] { MediaType.Audio, MediaType.Event })
		{
			foreach (BusDirection dir in new BusDirection[2] { BusDirection.Input, BusDirection.Output })
			{
				int count = component.GetBusCount(media, dir);
				for (int i = 0; i < count; i++)
				{
					if (component.GetBusInfo(media, dir, i, out var info) == 0)
					{
						string name = DescribeBusName(info);
						bool hostActive = media == MediaType.Audio ? (i == 0 && (dir == BusDirection.Output || _inputBusCount > 0)) : (dir == BusDirection.Input && i == 0 && _isInstrument && _eventInputActive);
						list.Add(new Vst3BusDescription(media.ToString(), dir.ToString(), i, name, info.ChannelCount, info.BusType == BusType.Main, (info.Flags & 1) != 0, hostActive));
					}
				}
			}
		}
		return list;
	}

	private unsafe static string DescribeBusName(BusInfo info)
	{
		return ReadFixedUtf16(info.Name, 128);
	}

	internal Vst3Plugin(IPluginFactory factory, Vst3ClassInfo classInfo, int sampleRate, int maxBlockSize, Vst3PluginOptions? options = null)
	{
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate, "sampleRate");
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBlockSize, "maxBlockSize");
		Options = options ?? new Vst3PluginOptions();
		ClassInfo = classInfo;
		_isInstrument = classInfo.IsInstrument;
		SampleRate = sampleRate;
		MaxBlockSize = maxBlockSize;
		try
		{
			Initialise(factory);
		}
		catch
		{
			DisposeCore();
			throw;
		}
	}

	private unsafe void Initialise(IPluginFactory factory)
	{
		Span<byte> dest = stackalloc byte[16];
		Vst3Tuid.Parse(ClassInfo.ClassId, dest);
		byte[] array = Vst3StandardInterfaceIds.IComponent.ToByteArray(bigEndian: false);
		nint obj;
		fixed (byte* cid = dest)
		{
			fixed (byte* iid = array)
			{
				int num = factory.CreateInstance((nint)cid, (nint)iid, out obj);
				if (num != 0 || obj == IntPtr.Zero)
				{
					throw new InvalidOperationException($"factory.createInstance failed for class '{ClassInfo.Name}' (HRESULT 0x{num:X8}).");
				}
			}
		}
		Guid iid2 = Vst3StandardInterfaceIds.IAudioProcessor;
		int num2 = Marshal.QueryInterface(obj, in iid2, out var ppv);
		if (num2 != 0)
		{
			Marshal.Release(obj);
			throw new InvalidOperationException($"Class '{ClassInfo.Name}' does not implement IAudioProcessor (HRESULT 0x{num2:X8}).");
		}
		Guid iid3 = Vst3StandardInterfaceIds.IEditController;
		Marshal.QueryInterface(obj, in iid3, out var ppv2);
		if (ppv2 != IntPtr.Zero)
		{
			Guid iid4 = Vst3StandardInterfaceIds.IMidiMapping;
			Marshal.QueryInterface(ppv2, in iid4, out _midiMappingPtr);
			Guid iid5 = Vst3StandardInterfaceIds.IUnitInfo;
			Marshal.QueryInterface(ppv2, in iid5, out _unitInfoPtr);
		}
		Guid iid6 = Vst3StandardInterfaceIds.IConnectionPoint;
		Marshal.QueryInterface(obj, in iid6, out _componentCpPtr);
		_component = (IComponent)Vst3ComWrappers.Instance.GetOrCreateObjectForComInstance(obj, CreateObjectFlags.UniqueInstance);
		_processor = (IAudioProcessor)Vst3ComWrappers.Instance.GetOrCreateObjectForComInstance(ppv, CreateObjectFlags.UniqueInstance);
		_processorPtr = ppv;
		_processFunction = (delegate* unmanaged[Stdcall]<nint, ProcessData*, int>)(*(nint**)ppv)[ProcessSlot];
		if (ppv2 != IntPtr.Zero)
		{
			_controller = (IEditController)Vst3ComWrappers.Instance.GetOrCreateObjectForComInstance(ppv2, CreateObjectFlags.UniqueInstance);
			Marshal.Release(ppv2);
		}
		ReadProcessContextRequirements(ppv, obj);
		Marshal.Release(obj);
		Marshal.Release(ppv);
		_hostApp = new Vst3HostApplication();
		_hostUnknown = Vst3ComWrappers.Instance.GetOrCreateComInterfaceForObject(_hostApp, CreateComInterfaceFlags.None);
		int num3 = _component.Initialize(_hostUnknown);
		if (num3 != 0)
		{
			throw new InvalidOperationException($"IPluginBase::initialize failed for class '{ClassInfo.Name}' (HRESULT 0x{num3:X8}).");
		}
		_initialized = true;
		if (_controller == null)
		{
			ResolveSeparateController(factory);
		}
		if (_controller == null)
		{
			throw new InvalidOperationException("Class '" + ClassInfo.Name + "' did not expose an IEditController (neither same-object QI nor IComponent::getControllerClassId yielded one).");
		}
		Vst3ComponentHandler instance = new Vst3ComponentHandler((uint id, double value) =>
		{
			if (IsShowing)
			{
				return;
			}
			double item = ((value < 0.0) ? 0.0 : ((value > 1.0) ? 1.0 : value));
			SetByHand(id);
			_liveParamChanges.Enqueue((ComputeTargetSample(Stopwatch.GetTimestamp()), id, item));
			ControlMoved?.Invoke(id, item);
		}, OnRestartComponent, (uint id, bool held) =>
		{
			if (IsShowing)
			{
				return;
			}
			if (_reported.TryGetValue(id, out Reported? of))
			{
				Volatile.Write(ref of.Held, held);
			}
			ControlHeld?.Invoke(id, held);
		});
		nint orCreateComInterfaceForObject = Vst3ComWrappers.Instance.GetOrCreateComInterfaceForObject(instance, CreateComInterfaceFlags.None);
		try
		{
			Guid iid7 = Vst3StandardInterfaceIds.IComponentHandler;
			int num4 = Marshal.QueryInterface(orCreateComInterfaceForObject, in iid7, out _componentHandlerUnknown);
			if (num4 != 0 || _componentHandlerUnknown == IntPtr.Zero)
			{
				throw new InvalidOperationException($"Failed to QI host-side IComponentHandler (HRESULT 0x{num4:X8}).");
			}
		}
		finally
		{
			Marshal.Release(orCreateComInterfaceForObject);
		}
		_controller.SetComponentHandler(_componentHandlerUnknown);
		if (_hasSeparateController)
		{
			TryConnectComponentAndController();
		}
		SyncComponentStateToController();
		if (_component.GetBusCount(MediaType.Audio, BusDirection.Output) < 1)
		{
			throw new InvalidOperationException("Class '" + ClassInfo.Name + "' does not expose an audio output bus.");
		}
		if (!_isInstrument && _component.GetBusCount(MediaType.Audio, BusDirection.Input) < 1)
		{
			throw new InvalidOperationException("Effect class '" + ClassInfo.Name + "' does not expose an audio input bus.");
		}
		if (_isInstrument && _component.GetBusCount(MediaType.Event, BusDirection.Input) < 1)
		{
			throw new InvalidOperationException("Instrument class '" + ClassInfo.Name + "' does not expose an event input bus.");
		}
		NegotiateBusArrangement();
		ProcessSetup setup = new ProcessSetup
		{
			ProcessMode = (int)Options.ProcessMode,
			SymbolicSampleSize = 0,
			MaxSamplesPerBlock = MaxBlockSize,
			SampleRate = SampleRate
		};
		int num5 = _processor.SetupProcessing(ref setup);
		if (num5 != 0)
		{
			throw new InvalidOperationException($"IAudioProcessor::setupProcessing failed for class '{ClassInfo.Name}' (HRESULT 0x{num5:X8}).");
		}
		if (_inputBusCount > 0)
		{
			int num6 = _component.ActivateBus(MediaType.Audio, BusDirection.Input, 0, 1);
			if (num6 != 0)
			{
				throw new InvalidOperationException($"ActivateBus(input) failed for class '{ClassInfo.Name}' (HRESULT 0x{num6:X8}).");
			}
		}
		int num7 = _component.ActivateBus(MediaType.Audio, BusDirection.Output, 0, 1);
		if (num7 != 0)
		{
			throw new InvalidOperationException($"ActivateBus(output) failed for class '{ClassInfo.Name}' (HRESULT 0x{num7:X8}).");
		}
		for (int num8 = 1; num8 < _inputBusCount; num8++)
		{
			_component.ActivateBus(MediaType.Audio, BusDirection.Input, num8, 0);
		}
		for (int num9 = 1; num9 < _outputBusCount; num9++)
		{
			_component.ActivateBus(MediaType.Audio, BusDirection.Output, num9, 0);
		}
		if (_isInstrument)
		{
			int num10 = _component.ActivateBus(MediaType.Event, BusDirection.Input, 0, 1);
			_eventInputActive = num10 == 0;
		}
		AllocateNativeBuffers();
		int num11 = _component.SetActive(1);
		if (num11 != 0 && num11 != -2147467263)
		{
			throw new InvalidOperationException($"SetActive(true) failed for class '{ClassInfo.Name}' (HRESULT 0x{num11:X8}).");
		}
		_active = true;
		int num12 = _processor.SetProcessing(1);
		if (num12 != 0 && num12 != -2147467263)
		{
			throw new InvalidOperationException($"SetProcessing(true) failed for class '{ClassInfo.Name}' (HRESULT 0x{num12:X8}).");
		}
		_processing = true;
		_latencySamples = (int)_processor.GetLatencySamples();
		TailSamples = _processor.GetTailSamples();
		Parameters = BuildParameterCollection();
		_reported = Parameters.Select(p => p.Id).Distinct().ToDictionary(id => id, _ => new Reported());
		BuildMidiControllerMap();
		CacheProgramChangeParameter();
		BuildUnitModel();
		_inputChanges = new Vst3HostParameterChanges();
		_inputChanges.Reserve(32);
		ReserveForAudioThread();
		nint orCreateComInterfaceForObject2 = Vst3ComWrappers.Instance.GetOrCreateComInterfaceForObject(_inputChanges, CreateComInterfaceFlags.None);
		try
		{
			Guid iid8 = Vst3StandardInterfaceIds.IParameterChanges;
			int num13 = Marshal.QueryInterface(orCreateComInterfaceForObject2, in iid8, out _inputChangesPtr);
			if (num13 != 0 || _inputChangesPtr == IntPtr.Zero)
			{
				throw new InvalidOperationException($"Failed to QI host-side IParameterChanges (HRESULT 0x{num13:X8}).");
			}
		}
		finally
		{
			Marshal.Release(orCreateComInterfaceForObject2);
		}
		if (Options.OutputLists)
		{
			_outputChanges = new Vst3HostParameterChanges();
			_outputChanges.Reserve(32);
			_outputChangesPtr = QueryHostInterface(_outputChanges, Vst3StandardInterfaceIds.IParameterChanges);
			_outputEvents = new Vst3HostEventList();
			_outputEventsPtr = QueryHostInterface(_outputEvents, Vst3StandardInterfaceIds.IEventList);
		}
		if (!_isInstrument)
		{
			return;
		}
		_inputEvents = new Vst3HostEventList();
		nint orCreateComInterfaceForObject3 = Vst3ComWrappers.Instance.GetOrCreateComInterfaceForObject(_inputEvents, CreateComInterfaceFlags.None);
		try
		{
			Guid iid9 = Vst3StandardInterfaceIds.IEventList;
			int num14 = Marshal.QueryInterface(orCreateComInterfaceForObject3, in iid9, out _inputEventsPtr);
			if (num14 != 0 || _inputEventsPtr == IntPtr.Zero)
			{
				throw new InvalidOperationException($"Failed to QI host-side IEventList (HRESULT 0x{num14:X8}).");
			}
		}
		finally
		{
			Marshal.Release(orCreateComInterfaceForObject3);
		}
	}

	private static nint QueryHostInterface(object host, Guid iid)
	{
		nint orCreateComInterfaceForObject = Vst3ComWrappers.Instance.GetOrCreateComInterfaceForObject(host, CreateComInterfaceFlags.None);
		try
		{
			int num = Marshal.QueryInterface(orCreateComInterfaceForObject, in iid, out var ppv);
			if (num != 0 || ppv == IntPtr.Zero)
			{
				throw new InvalidOperationException($"Failed to QI a host-side object (HRESULT 0x{num:X8}).");
			}
			return ppv;
		}
		finally
		{
			Marshal.Release(orCreateComInterfaceForObject);
		}
	}

	private void ReadProcessContextRequirements(nint processor, nint component)
	{
		foreach (nint source in new nint[2] { processor, component })
		{
			Guid iid = Vst3StandardInterfaceIds.IProcessContextRequirements;
			if (Marshal.QueryInterface(source, in iid, out var ppv) != 0 || ppv == IntPtr.Zero)
			{
				continue;
			}
			try
			{
				IProcessContextRequirements requirements = (IProcessContextRequirements)Vst3ComWrappers.Instance.GetOrCreateObjectForComInstance(ppv, CreateObjectFlags.UniqueInstance);
				ProcessContextRequirements = requirements.GetProcessContextRequirements();
				((ComObject)(object)requirements).FinalRelease();
				return;
			}
			catch
			{
			}
			finally
			{
				Marshal.Release(ppv);
			}
		}
	}

	/// <summary>
	/// Negotiates the input/output speaker arrangement with the plug-in, following the SDK pattern:
	/// query every bus's declared default, then try to override bus 0 (the main bus) to stereo. If
	/// the plug-in rejects, fall back to the plug-in's full default arrangement. <c>numIns</c> and
	/// <c>numOuts</c> always match <c>IComponent::getBusCount</c> — some plug-ins (NI Supercharger
	/// GT, TAL-Dub-X) reject any <c>setBusArrangements</c> call where the bus count doesn't match.
	/// Only mono and stereo arrangements on bus 0 are supported in this phase.
	/// </summary>
	private unsafe void NegotiateBusArrangement()
	{
		int busCount = _component.GetBusCount(MediaType.Audio, BusDirection.Input);
		int busCount2 = _component.GetBusCount(MediaType.Audio, BusDirection.Output);
		ulong* ptr = stackalloc ulong[Math.Max(1, busCount)];
		ulong* ptr2 = stackalloc ulong[Math.Max(1, busCount2)];
		for (int i = 0; i < busCount; i++)
		{
			ulong arr = 0uL;
			_processor.GetBusArrangement(BusDirection.Input, i, ref arr);
			ptr[i] = arr;
		}
		for (int j = 0; j < busCount2; j++)
		{
			ulong arr2 = 0uL;
			_processor.GetBusArrangement(BusDirection.Output, j, ref arr2);
			ptr2[j] = arr2;
		}
		ulong num = ((busCount > 0) ? (*ptr) : 0);
		ulong num2 = ((busCount2 > 0) ? (*ptr2) : 0);
		if (busCount > 0)
		{
			*ptr = 3uL;
		}
		if (busCount2 > 0)
		{
			*ptr2 = 3uL;
		}
		int num3 = _processor.SetBusArrangements((nint)ptr, busCount, (nint)ptr2, busCount2);
		if (num3 != 0)
		{
			if (busCount > 0)
			{
				*ptr = num;
			}
			if (busCount2 > 0)
			{
				*ptr2 = num2;
			}
			int num4 = _processor.SetBusArrangements((nint)ptr, busCount, (nint)ptr2, busCount2);
			if (num4 != 0)
			{
				throw new InvalidOperationException($"Class '{ClassInfo.Name}' rejected stereo (HRESULT 0x{num3:X8}) and also rejected its own declared arrangement (bus0 in=0x{num:X16}, out=0x{num2:X16}, HRESULT 0x{num4:X8}, busCount {busCount}/{busCount2}).");
			}
		}
		ulong num5 = ((busCount > 0) ? (*ptr) : 0);
		ulong num6 = ((busCount2 > 0) ? (*ptr2) : 0);
		int num7 = ChannelCount(num5);
		int num8 = ChannelCount(num6);
		bool flag = (uint)num7 <= 2u;
		bool flag2 = !flag;
		if (!flag2)
		{
			bool flag3 = (uint)(num8 - 1) <= 1u;
			flag2 = !flag3;
		}
		if (flag2)
		{
			throw new InvalidOperationException($"Class '{ClassInfo.Name}' negotiated to an unsupported arrangement (in=0x{num5:X16}/{num7}ch, out=0x{num6:X16}/{num8}ch). Only mono and stereo on bus 0 are supported in this phase.");
		}
		_inputArrangement = num5;
		_outputArrangement = num6;
		_inputChannels = num7;
		_outputChannels = num8;
		_inputBusCount = busCount;
		_outputBusCount = busCount2;
		_inputArrangements = new ulong[busCount];
		_outputArrangements = new ulong[busCount2];
		for (int k = 0; k < busCount; k++)
		{
			_inputArrangements[k] = ptr[k];
		}
		for (int k = 0; k < busCount2; k++)
		{
			_outputArrangements[k] = ptr2[k];
		}
	}

	/// <summary>Number of set bits in a <c>SpeakerArrangement</c> mask = number of channels.</summary>
	private static int ChannelCount(ulong arrangement)
	{
		return BitOperations.PopCount(arrangement);
	}

	private unsafe void ResolveSeparateController(IPluginFactory factory)
	{
		Span<byte> span = stackalloc byte[16];
		fixed (byte* classId = span)
		{
			if (_component.GetControllerClassId((nint)classId) != 0)
			{
				return;
			}
		}
		bool flag = true;
		for (int i = 0; i < span.Length; i++)
		{
			if (span[i] != 0)
			{
				flag = false;
				break;
			}
		}
		if (flag)
		{
			return;
		}
		byte[] array = Vst3StandardInterfaceIds.IEditController.ToByteArray(bigEndian: false);
		nint obj;
		fixed (byte* cid = span)
		{
			fixed (byte* iid = array)
			{
				if (factory.CreateInstance((nint)cid, (nint)iid, out obj) != 0 || obj == IntPtr.Zero)
				{
					return;
				}
			}
		}
		Guid iid2 = Vst3StandardInterfaceIds.IConnectionPoint;
		Marshal.QueryInterface(obj, in iid2, out _controllerCpPtr);
		Guid iid3 = Vst3StandardInterfaceIds.IMidiMapping;
		Marshal.QueryInterface(obj, in iid3, out _midiMappingPtr);
		Guid iid4 = Vst3StandardInterfaceIds.IUnitInfo;
		Marshal.QueryInterface(obj, in iid4, out _unitInfoPtr);
		_controller = (IEditController)Vst3ComWrappers.Instance.GetOrCreateObjectForComInstance(obj, CreateObjectFlags.UniqueInstance);
		Marshal.Release(obj);
		_hasSeparateController = true;
		int num = _controller.Initialize(_hostUnknown);
		if (num != 0)
		{
			throw new InvalidOperationException($"IEditController::initialize failed for '{ClassInfo.Name}' (HRESULT 0x{num:X8}).");
		}
		_controllerInitialized = true;
	}

	private void SyncComponentStateToController()
	{
		if (!_hasSeparateController)
		{
			return;
		}
		using Vst3MemoryStream vst3MemoryStream = new Vst3MemoryStream();
		nint orCreateComInterfaceForObject = Vst3ComWrappers.Instance.GetOrCreateComInterfaceForObject(vst3MemoryStream, CreateComInterfaceFlags.None);
		try
		{
			Guid iid = Vst3StandardInterfaceIds.IBStream;
			if (Marshal.QueryInterface(orCreateComInterfaceForObject, in iid, out var ppv) != 0 || ppv == IntPtr.Zero)
			{
				return;
			}
			try
			{
				if (_component.GetState(ppv) == 0)
				{
					vst3MemoryStream.Seek(0L, StreamSeekMode.Set, IntPtr.Zero);
					_controller.SetComponentState(ppv);
				}
			}
			finally
			{
				Marshal.Release(ppv);
			}
		}
		finally
		{
			Marshal.Release(orCreateComInterfaceForObject);
		}
	}

	private unsafe void TryConnectComponentAndController()
	{
		if (_componentCpPtr != IntPtr.Zero && _controllerCpPtr != IntPtr.Zero)
		{
			nint componentCpPtr = *(nint*)_componentCpPtr;
			nint* controllerCpPtr = *(nint**)_controllerCpPtr;
			delegate* unmanaged[Stdcall]<nint, nint, int> obj = (delegate* unmanaged[Stdcall]<nint, nint, int>)(*(IntPtr*)(componentCpPtr + (nint)3 * (nint)sizeof(nint)));
			delegate* unmanaged[Stdcall]<nint, nint, int> obj2 = (delegate* unmanaged[Stdcall]<nint, nint, int>)controllerCpPtr[3];
			_componentConnected = obj(_componentCpPtr, _controllerCpPtr) == 0;
			_controllerConnected = obj2(_controllerCpPtr, _componentCpPtr) == 0;
		}
	}

	private unsafe Vst3ParameterCollection BuildParameterCollection()
	{
		int parameterCount = _controller.GetParameterCount();
		if (parameterCount <= 0)
		{
			return new Vst3ParameterCollection(Array.Empty<Vst3Parameter>());
		}
		List<Vst3Parameter> list = new List<Vst3Parameter>(parameterCount);
		for (int i = 0; i < parameterCount; i++)
		{
			if (_controller.GetParameterInfo(i, out var info) == 0)
			{
				string title = ReadFixedUtf16(info.Title, 128);
				string shortTitle = ReadFixedUtf16(info.ShortTitle, 128);
				string units = ReadFixedUtf16(info.Units, 128);
				list.Add(new Vst3Parameter(this, info.Id, title, shortTitle, units, info.StepCount, info.DefaultNormalizedValue, info.UnitId, (Vst3ParameterFlags)info.Flags));
			}
		}
		return new Vst3ParameterCollection(list);
	}

	private unsafe static string ReadFixedUtf16(char* buffer, int maxChars)
	{
		ReadOnlySpan<char> readOnlySpan = new ReadOnlySpan<char>(buffer, maxChars);
		int num = readOnlySpan.IndexOf('\0');
		if (num >= 0)
		{
			readOnlySpan = readOnlySpan.Slice(0, num);
		}
		return new string(readOnlySpan);
	}

	/// <summary>Reads the current normalised value for a parameter via the edit controller.</summary>
	internal double GetParameterNormalized(uint id)
	{
		return (_controller ?? throw new ObjectDisposedException("Vst3Plugin")).GetParamNormalized(id);
	}

	/// <summary>
	/// Queues a normalised-value write to be applied at sample offset 0 of the next
	/// <see cref="M:NAudio.Vst3.Vst3Plugin.Process(System.ReadOnlySpan{System.Single},System.Span{System.Single},System.Int32)" /> call via <c>IParameterChanges</c>. After the block, the new value
	/// is also mirrored into the controller so subsequent reads reflect it.
	/// </summary>
	internal void SetParameterNormalized(uint id, double value)
	{
		IEditController? editController = _controller ?? throw new ObjectDisposedException("Vst3Plugin");
		if (value < 0.0)
		{
			value = 0.0;
		}
		else if (value > 1.0)
		{
			value = 1.0;
		}
		SetByHand(id);
		_immediateParamChanges.Enqueue((id, value));
		editController.SetParamNormalized(id, value);
	}

	internal double NormalizedToPlain(uint id, double normalized)
	{
		return (_controller ?? throw new ObjectDisposedException("Vst3Plugin")).NormalizedParamToPlain(id, normalized);
	}

	internal double PlainToNormalized(uint id, double plain)
	{
		return (_controller ?? throw new ObjectDisposedException("Vst3Plugin")).PlainParamToNormalized(id, plain);
	}

	internal unsafe string FormatParameter(uint id, double normalized)
	{
		IEditController editController = _controller ?? throw new ObjectDisposedException("Vst3Plugin");
		Span<char> span = stackalloc char[128];
		span.Clear();
		fixed (char* stringOut = span)
		{
			if (editController.GetParamStringByValue(id, normalized, (nint)stringOut) != 0)
			{
				return string.Empty;
			}
			Span<char> span2 = span;
			int num = span2.IndexOf('\0');
			if (num >= 0)
			{
				span2 = span2.Slice(0, num);
			}
			return new string(span2);
		}
	}

	/// <summary>
	/// Creates the plug-in's editor view (its GUI), or returns <c>null</c> when the plug-in does
	/// not provide one (<c>IEditController::createView</c> returned a null pointer).
	/// </summary>
	/// <remarks>
	/// <para>
	/// Editor hosting is a Windows-only feature in this release; the returned
	/// <see cref="T:NAudio.Vst3.Vst3PluginView" /> is attached to an <c>HWND</c>. Call this on the host's UI
	/// (STA) thread — the view inherits that thread's affinity.
	/// </para>
	/// <para>
	/// The returned view must be disposed <b>before</b> this plug-in is disposed: the native view
	/// is owned by the controller, and releasing it after <c>terminate</c> is undefined.
	/// </para>
	/// </remarks>
	public unsafe Vst3PluginView? CreateView()
	{
		IEditController editController = _controller ?? throw new ObjectDisposedException("Vst3Plugin");
		nint num;
		fixed (byte* name = "editor\0"u8)
		{
			num = editController.CreateView((nint)name);
		}
		if (num != IntPtr.Zero)
		{
			_hadView = true;
			return new Vst3PluginView(num);
		}
		return null;
	}

	/// <summary>
	/// Captures the plug-in's full state — both the component (DSP) blob and the controller
	/// (UI / parameter mirror) blob — into a single self-describing byte array.
	/// </summary>
	/// <remarks>
	/// The component and controller emit their own opaque binary representations via
	/// <c>IComponent::getState</c> and <c>IEditController::getState</c>. Most plug-ins prefer
	/// these blobs round-trip together (changing parameters in one without the other can leave
	/// the two halves inconsistent); this method always saves both.
	/// </remarks>
	public byte[] SaveState()
	{
		// AHS: getState runs beside process() (the SDK allows it: no processing bracket), so it does not hold the processor.
		IEditController? editController = _controller ?? throw new ObjectDisposedException("Vst3Plugin");
		byte[] array = CaptureBlob((_component ?? throw new ObjectDisposedException("Vst3Plugin")).GetState);
		byte[] array2 = CaptureBlob(editController.GetState);
		byte[] array3 = new byte[StateMagic.Length + 4 + 4 + array.Length + 4 + array2.Length];
		Span<byte> span = array3.AsSpan();
		int num = 0;
		StateMagic.CopyTo(span.Slice(num));
		num += StateMagic.Length;
		BitConverter.TryWriteBytes(span.Slice(num), 1);
		num += 4;
		BitConverter.TryWriteBytes(span.Slice(num), array.Length);
		num += 4;
		array.AsSpan().CopyTo(span.Slice(num));
		num += array.Length;
		BitConverter.TryWriteBytes(span.Slice(num), array2.Length);
		num += 4;
		array2.AsSpan().CopyTo(span.Slice(num));
		return array3;
	}

	/// <summary>
	/// Restores a state blob previously produced by <see cref="M:NAudio.Vst3.Vst3Plugin.SaveState" />. The component blob
	/// is applied first (so the DSP picks up its cached values), then the controller blob (so
	/// the parameter mirror matches).
	/// </summary>
	/// <exception cref="T:System.ArgumentException">
	/// When the blob does not start with the <c>V3ST</c> magic, declares an unsupported version,
	/// or is truncated.
	/// </exception>
	public void LoadState(ReadOnlySpan<byte> stateBytes)
	{
		if (_controller == null || _component == null)
		{
			throw new ObjectDisposedException("Vst3Plugin");
		}
		int num = StateMagic.Length + 4 + 4;
		if (stateBytes.Length < num)
		{
			throw new ArgumentException("State blob is too short to contain a valid header.", "stateBytes");
		}
		if (!stateBytes.Slice(0, StateMagic.Length).SequenceEqual(StateMagic))
		{
			throw new ArgumentException("State blob is missing the 'V3ST' magic.", "stateBytes");
		}
		int length = StateMagic.Length;
		int num2 = BitConverter.ToInt32(stateBytes.Slice(length));
		length += 4;
		if (num2 != 1)
		{
			throw new ArgumentException($"State blob declares version {num2}; this build only supports v{1}.", "stateBytes");
		}
		int num3 = BitConverter.ToInt32(stateBytes.Slice(length));
		length += 4;
		if (num3 < 0 || length + num3 + 4 > stateBytes.Length)
		{
			throw new ArgumentException("State blob is truncated (component section).", "stateBytes");
		}
		byte[] componentBytes = stateBytes.Slice(length, num3).ToArray();
		length += num3;
		int num4 = BitConverter.ToInt32(stateBytes.Slice(length));
		length += 4;
		if (num4 < 0 || length + num4 > stateBytes.Length)
		{
			throw new ArgumentException("State blob is truncated (controller section).", "stateBytes");
		}
		byte[] controllerBytes = stateBytes.Slice(length, num4).ToArray();
		ApplyComponentAndControllerState(componentBytes, controllerBytes);
	}

	/// <summary>
	/// Applies a component (DSP) state blob and an optional controller state blob to the live
	/// plug-in, under the SDK-mandated "not processing" bracket. Shared by <see cref="M:NAudio.Vst3.Vst3Plugin.LoadState(System.ReadOnlySpan{System.Byte})" />
	/// and <see cref="M:NAudio.Vst3.Vst3Plugin.LoadPreset(System.IO.Stream)" />.
	/// </summary>
	/// <param name="componentBytes">The component state to apply via <c>IComponent::setState</c>.</param>
	/// <param name="controllerBytes">
	/// The controller state to apply via <c>IEditController::setState</c>, or null to skip it (a
	/// <c>.vstpreset</c> need not carry a controller chunk).
	/// </param>
	private void ApplyComponentAndControllerState(byte[] componentBytes, byte[]? controllerBytes)
	{
		WhileHeld(() => ApplyComponentAndControllerStateHeld(componentBytes, controllerBytes));
	}

	private void ApplyComponentAndControllerStateHeld(byte[] componentBytes, byte[]? controllerBytes)
	{
		IEditController editController = _controller ?? throw new ObjectDisposedException("Vst3Plugin");
		IComponent component = _component ?? throw new ObjectDisposedException("Vst3Plugin");
		bool flag = false;
		if (_processing && _processor != null)
		{
			FinishWhatWaitsHeld();
			_processor.SetProcessing(0);
			_processing = false;
			flag = true;
		}
		try
		{
			ApplyBlob(component.SetState, componentBytes);
			if (_hasSeparateController)
			{
				ApplyBlob(editController.SetComponentState, componentBytes);
			}
			if (controllerBytes != null)
			{
				ApplyBlob(editController.SetState, controllerBytes);
			}
			(uint, double) result;
			while (_immediateParamChanges.TryDequeue(out result))
			{
			}
			_settledSamples = 0L;
			// AHS: what it reported was said of the settings before.
			foreach (Reported of in _reported.Values)
			{
				Volatile.Write(ref of.New, 0);
			}
		}
		finally
		{
			if (flag && _processor != null)
			{
				int num = _processor.SetProcessing(1);
				if (num == 0 || num == -2147467263)
				{
					_processing = true;
				}
			}
		}
	}

	/// <summary>
	/// AHS: a little silence before a plug-in's settings are replaced, with the processor held, so that it is done with
	/// what was turned in its window a moment ago. Serum 2 hands such a turn to its processor as a pointer to one of its own
	/// parts. New settings do away with those parts, and its next block went through the pointer all the same and crashed.
	/// No note and no value goes in, and the clock stands still: what waits on the host's side is for the next real block.
	/// One that has not run yet and never had a window has nothing to finish.
	/// </summary>
	private unsafe void FinishWhatWaitsHeld()
	{
		if (_samplePosition == 0 && !_hadView)
		{
			return;
		}
		int numSamples = Math.Min(MaxBlockSize, 256);
		_settledSamples = 0L;
		for (int block = 0; block < 2; block++)
		{
			for (int i = 0; i < _inputChannels; i++)
			{
				new Span<float>(_inputBuffers[i], numSamples).Clear();
			}
			ClearOutputs(numSamples);
			_inputEvents?.Clear();
			CallProcessor(numSamples, IntPtr.Zero, _isInstrument ? _inputEventsPtr : IntPtr.Zero);
		}
	}

	/// <summary>
	/// Saves the plug-in's current state to a Steinberg <c>.vstpreset</c> file at
	/// <paramref name="filePath" /> (overwriting any existing file).
	/// </summary>
	/// <remarks>
	/// Captures both the component (DSP) and controller (parameter) state, the same pair persisted by
	/// <see cref="M:NAudio.Vst3.Vst3Plugin.SaveState" />, but in the portable <c>.vstpreset</c> container so the file can be
	/// loaded by other VST 3 hosts (and vice-versa via <see cref="M:NAudio.Vst3.Vst3Plugin.LoadPreset(System.String)" />).
	/// </remarks>
	public void SavePreset(string filePath)
	{
		ArgumentException.ThrowIfNullOrEmpty(filePath, "filePath");
		using FileStream stream = File.Create(filePath);
		SavePreset(stream);
	}

	/// <summary>Saves the plug-in's current state as a <c>.vstpreset</c> to the given seekable stream.</summary>
	public void SavePreset(Stream stream)
	{
		ArgumentNullException.ThrowIfNull(stream, "stream");
		IEditController? editController = _controller ?? throw new ObjectDisposedException("Vst3Plugin");
		byte[] array = CaptureBlob((_component ?? throw new ObjectDisposedException("Vst3Plugin")).GetState);
		byte[] array2 = CaptureBlob(editController.GetState);
		Vst3Preset.Write(stream, ClassInfo.ClassId, array, array2);
	}

	/// <summary>
	/// Loads a Steinberg <c>.vstpreset</c> file from <paramref name="filePath" /> and applies it.
	/// </summary>
	/// <exception cref="T:System.InvalidOperationException">
	/// The preset belongs to a different plug-in class than this one.
	/// </exception>
	/// <exception cref="T:System.IO.InvalidDataException">The file is not a well-formed <c>.vstpreset</c>.</exception>
	public void LoadPreset(string filePath)
	{
		ArgumentException.ThrowIfNullOrEmpty(filePath, "filePath");
		using FileStream stream = File.OpenRead(filePath);
		LoadPreset(stream);
	}

	/// <summary>Loads a <c>.vstpreset</c> from the given seekable stream and applies it.</summary>
	/// <exception cref="T:System.InvalidOperationException">
	/// The preset belongs to a different plug-in class than this one.
	/// </exception>
	/// <exception cref="T:System.IO.InvalidDataException">The stream is not a well-formed <c>.vstpreset</c>.</exception>
	public void LoadPreset(Stream stream)
	{
		ArgumentNullException.ThrowIfNull(stream, "stream");
		if (_controller == null || _component == null)
		{
			throw new ObjectDisposedException("Vst3Plugin");
		}
		Vst3PresetContents vst3PresetContents = Vst3Preset.Read(stream);
		if (!string.Equals(vst3PresetContents.ClassId, ClassInfo.ClassId, StringComparison.OrdinalIgnoreCase))
		{
			throw new InvalidOperationException($"Preset belongs to class {vst3PresetContents.ClassId}, but this plug-in is {ClassInfo.ClassId} ({ClassInfo.Name}).");
		}
		ApplyComponentAndControllerState(vst3PresetContents.ComponentState, vst3PresetContents.ControllerState);
	}

	private static byte[] CaptureBlob(Func<nint, int> writeTo)
	{
		using Vst3MemoryStream vst3MemoryStream = new Vst3MemoryStream();
		nint orCreateComInterfaceForObject = Vst3ComWrappers.Instance.GetOrCreateComInterfaceForObject(vst3MemoryStream, CreateComInterfaceFlags.None);
		try
		{
			Guid iid = Vst3StandardInterfaceIds.IBStream;
			if (Marshal.QueryInterface(orCreateComInterfaceForObject, in iid, out var ppv) != 0 || ppv == IntPtr.Zero)
			{
				return Array.Empty<byte>();
			}
			try
			{
				int num = writeTo(ppv);
				if (num != 0 && num != 1)
				{
					return Array.Empty<byte>();
				}
				return vst3MemoryStream.ToArray();
			}
			finally
			{
				Marshal.Release(ppv);
			}
		}
		finally
		{
			Marshal.Release(orCreateComInterfaceForObject);
		}
	}

	private static void ApplyBlob(Func<nint, int> readFrom, byte[] bytes)
	{
		using Vst3MemoryStream instance = new Vst3MemoryStream(bytes);
		nint orCreateComInterfaceForObject = Vst3ComWrappers.Instance.GetOrCreateComInterfaceForObject(instance, CreateComInterfaceFlags.None);
		try
		{
			Guid iid = Vst3StandardInterfaceIds.IBStream;
			if (Marshal.QueryInterface(orCreateComInterfaceForObject, in iid, out var ppv) != 0 || ppv == IntPtr.Zero)
			{
				return;
			}
			try
			{
				readFrom(ppv);
			}
			finally
			{
				Marshal.Release(ppv);
			}
		}
		finally
		{
			Marshal.Release(orCreateComInterfaceForObject);
		}
	}

	private unsafe void AllocateNativeBuffers()
	{
		nuint byteCount = (nuint)(MaxBlockSize * 4);
		_inputBuffers = (float**)NativeMemory.AllocZeroed((nuint)(_inputChannels * sizeof(float*)));
		_inputChannelPtrs = (nint*)NativeMemory.AllocZeroed((nuint)(_inputChannels * sizeof(nint)));
		for (int i = 0; i < _inputChannels; i++)
		{
			_inputBuffers[i] = (float*)NativeMemory.AllocZeroed(byteCount);
			_inputChannelPtrs[i] = (nint)_inputBuffers[i];
		}
		_outputBuffers = (float**)NativeMemory.AllocZeroed((nuint)(_outputChannels * sizeof(float*)));
		_outputChannelPtrs = (nint*)NativeMemory.AllocZeroed((nuint)(_outputChannels * sizeof(nint)));
		for (int j = 0; j < _outputChannels; j++)
		{
			_outputBuffers[j] = (float*)NativeMemory.AllocZeroed(byteCount);
			_outputChannelPtrs[j] = (nint)_outputBuffers[j];
		}
		_inputBus = (AudioBusBuffers*)NativeMemory.AllocZeroed((nuint)(Math.Max(1, _inputBusCount) * sizeof(AudioBusBuffers)));
		if (_inputBusCount > 0)
		{
			_inputBus->NumChannels = _inputChannels;
			_inputBus->SilenceFlags = 0uL;
			_inputBus->ChannelBuffers = (nint)_inputChannelPtrs;
		}
		_outputBus = (AudioBusBuffers*)NativeMemory.AllocZeroed((nuint)(_outputBusCount * sizeof(AudioBusBuffers)));
		_outputBus->NumChannels = _outputChannels;
		_outputBus->SilenceFlags = 0uL;
		_outputBus->ChannelBuffers = (nint)_outputChannelPtrs;
		AllocateAuxBuses(byteCount);
	}

	/// <summary>
	/// AHS: real buffers for the buses past the main one. Stock 3.3.0 tells the plug-in about every bus but
	/// fills in only bus 0, so an aux bus (a synth's extra outputs, an effect's side-chain) arrived with no
	/// channels and a null pointer, and plug-ins that use it without checking crashed in process() (Serum 2:
	/// 0xC0000005, VB-DANDY: 0xC0000409). Each aux bus gets its negotiated channel count and pointers into
	/// memory of this instance only, sized for <see cref="MaxBlockSize" />: inputs read silence (cleared before
	/// every block and flagged silent), outputs go to a sink nobody reads.
	/// </summary>
	private unsafe void AllocateAuxBuses(nuint byteCount)
	{
		bool auxIn = _inputBusCount > 1, auxOut = _outputBusCount > 1;
		if (!auxIn && !auxOut)
		{
			return;
		}
		if (auxIn)
		{
			_auxSilence = (float*)NativeMemory.AllocZeroed(byteCount);
			_auxInputPtrs = (nint*)NativeMemory.AllocZeroed((nuint)(AuxPointerSlots * sizeof(nint)));
			for (int i = 0; i < AuxPointerSlots; i++)
			{
				_auxInputPtrs[i] = (nint)_auxSilence;
			}
			for (int b = 1; b < _inputBusCount; b++)
			{
				int channels = AuxChannels(_inputArrangements, b);
				_inputBus[b].NumChannels = channels;
				_inputBus[b].ChannelBuffers = (nint)_auxInputPtrs;
			}
		}
		if (auxOut)
		{
			_auxSink = (float*)NativeMemory.AllocZeroed(byteCount);
			_auxOutputPtrs = (nint*)NativeMemory.AllocZeroed((nuint)(AuxPointerSlots * sizeof(nint)));
			for (int i = 0; i < AuxPointerSlots; i++)
			{
				_auxOutputPtrs[i] = (nint)_auxSink;
			}
			for (int b = 1; b < _outputBusCount; b++)
			{
				_outputBus[b].NumChannels = AuxChannels(_outputArrangements, b);
				_outputBus[b].ChannelBuffers = (nint)_auxOutputPtrs;
			}
		}
	}

	/// <summary>AHS: an aux bus's channel count from its arrangement (stereo when it reports none), at most the pointer slots.</summary>
	internal static int AuxChannels(ulong[] arrangements, int bus)
	{
		int channels = bus < arrangements.Length ? ChannelCount(arrangements[bus]) : 0;
		return Math.Clamp(channels == 0 ? 2 : channels, 1, AuxPointerSlots);
	}

	/// <summary>AHS: how many channels each aux bus was given (input, then output), for diagnostics and tests.</summary>
	public unsafe (int[] Inputs, int[] Outputs) AuxBusChannels()
	{
		int[] inputs = new int[Math.Max(0, _inputBusCount - 1)];
		int[] outputs = new int[Math.Max(0, _outputBusCount - 1)];
		for (int b = 1; b < _inputBusCount && _inputBus != null; b++)
		{
			inputs[b - 1] = _inputBus[b].ChannelBuffers != 0 ? _inputBus[b].NumChannels : 0;
		}
		for (int b = 1; b < _outputBusCount && _outputBus != null; b++)
		{
			outputs[b - 1] = _outputBus[b].ChannelBuffers != 0 ? _outputBus[b].NumChannels : 0;
		}
		return (inputs, outputs);
	}

	/// <summary>
	/// AHS: keeps the audio thread out of the processor while a state call runs (see <see cref="_gate" />).
	/// Waits for a block in flight (a few ms) and is re-entrant on its own thread.
	/// </summary>
	private void EnterHold()
	{
		int me = Environment.CurrentManagedThreadId;
		if (Volatile.Read(ref _gate) == 2 && Volatile.Read(ref _holdOwner) == me)
		{
			_holdDepth++;
			return;
		}
		SpinWait spin = default(SpinWait);
		long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5;
		while (Interlocked.CompareExchange(ref _gate, 2, 0) != 0)
		{
			if (Stopwatch.GetTimestamp() > deadline)
			{
				throw new TimeoutException("The plug-in's audio block did not finish within 5 s; its state was not changed.");
			}
			spin.SpinOnce(-1);
		}
		Volatile.Write(ref _holdOwner, me);
		_holdDepth = 1;
	}

	private void ExitHold()
	{
		if (--_holdDepth > 0)
		{
			return;
		}
		Volatile.Write(ref _holdOwner, 0);
		Volatile.Write(ref _gate, 0);
	}

	/// <summary>
	/// AHS: runs <paramref name="action" /> with the processor held: no <see cref="Process" /> call runs
	/// beside it (one that comes meanwhile is skipped). For calls a plug-in must not get during process().
	/// </summary>
	public T WhileHeld<T>(Func<T> action)
	{
		EnterHold();
		try
		{
			return action();
		}
		finally
		{
			ExitHold();
		}
	}

	/// <inheritdoc cref="WhileHeld{T}(Func{T})" />
	public void WhileHeld(Action action)
	{
		EnterHold();
		try
		{
			action();
		}
		finally
		{
			ExitHold();
		}
	}

	/// <summary>
	/// Processes one block of audio. Buffers are interleaved per the negotiated channel count
	/// (<see cref="P:NAudio.Vst3.Vst3Plugin.InputChannelCount" /> floats per input frame, <see cref="P:NAudio.Vst3.Vst3Plugin.OutputChannelCount" />
	/// floats per output frame).
	/// </summary>
	/// <param name="interleavedInput">Input audio, <c>numSamples * InputChannelCount</c> floats.</param>
	/// <param name="interleavedOutput">Output buffer, <c>numSamples * OutputChannelCount</c> floats.</param>
	/// <param name="numSamples">Number of audio frames to process. Must be ≤ <see cref="P:NAudio.Vst3.Vst3Plugin.MaxBlockSize" />.</param>
	/// <remarks>
	/// This is the audio-thread entry point and is normally called from a render callback. It
	/// <b>can throw</b> — both for an invalid request (see the exceptions below) and if the plug-in's
	/// <c>IAudioProcessor::process</c> returns a failure code, which indicates a broken plug-in.
	/// Because an exception escaping a render callback tears down the audio stream, a host that wants
	/// to keep playing through a misbehaving plug-in should catch around this call and substitute
	/// silence (the built-in <see cref="T:NAudio.Vst3.Vst3EffectSampleProvider" /> / <see cref="T:NAudio.Vst3.Vst3InstrumentSampleProvider" />
	/// wrappers do not — they let the failure propagate so it surfaces rather than hiding silently).
	/// </remarks>
	/// <exception cref="T:System.ObjectDisposedException">The plug-in has been disposed.</exception>
	/// <exception cref="T:System.ArgumentOutOfRangeException"><paramref name="numSamples" /> is negative or exceeds <see cref="P:NAudio.Vst3.Vst3Plugin.MaxBlockSize" />.</exception>
	/// <exception cref="T:System.ArgumentException">An input or output buffer is too small for the channel count.</exception>
	/// <exception cref="T:System.InvalidOperationException"><c>IAudioProcessor::process</c> returned a failure HRESULT.</exception>
	public void Process(ReadOnlySpan<float> interleavedInput, Span<float> interleavedOutput, int numSamples)
	{
		if (_processor == null || Volatile.Read(ref _closed))
		{
			throw new ObjectDisposedException("Vst3Plugin");
		}
		// AHS: never beside a state call (setState with setProcessing around it, a preset, dispose).
		if (Interlocked.CompareExchange(ref _gate, 1, 0) != 0)
		{
			SkipHeldBlock(numSamples);
			interleavedOutput.Slice(0, Math.Min(interleavedOutput.Length, Math.Clamp(numSamples, 0, MaxBlockSize) * Math.Max(1, _outputChannels))).Clear();
			return;
		}
		try
		{
			ProcessInterleaved(interleavedInput, interleavedOutput, numSamples);
		}
		finally
		{
			Volatile.Write(ref _gate, 0);
		}
	}

	/// <summary>
	/// AHS: one block of a stereo path, in place, straight between the caller's buffers and the plug-in's own (no
	/// interleaved copy on the way in or out). The first two input channels get left and right, a single one the middle of both
	/// (none when <paramref name="silentInput" />); the first two output channels come back (a mono output on both sides). Returns
	/// the plug-in's HRESULT instead of throwing: when it is not 0, or a state call held the processor, the block is silent.
	/// </summary>
	public unsafe int ProcessStereo(Span<float> left, Span<float> right, int numSamples, bool silentInput)
	{
		if (_processor == null || Volatile.Read(ref _closed))
		{
			throw new ObjectDisposedException("Vst3Plugin");
		}
		ArgumentOutOfRangeException.ThrowIfNegative(numSamples, "numSamples");
		ArgumentOutOfRangeException.ThrowIfGreaterThan(numSamples, MaxBlockSize, "numSamples");
		left = left.Slice(0, numSamples);
		right = right.Slice(0, numSamples);
		if (Interlocked.CompareExchange(ref _gate, 1, 0) != 0)
		{
			SkipHeldBlock(numSamples);
			left.Clear();
			right.Clear();
			return 0;
		}
		try
		{
			for (int i = 0; i < _inputChannels; i++)
			{
				Span<float> input = new Span<float>(_inputBuffers[i], numSamples);
				if (silentInput || i > 1)
				{
					input.Clear();
				}
				else if (_inputChannels == 1)
				{
					for (int j = 0; j < numSamples; j++)
					{
						input[j] = Middle(left[j], right[j]);
					}
				}
				else
				{
					(i == 0 ? left : right).CopyTo(input);
				}
			}
			int result = RunBlock(numSamples);
			if (result != 0 || _outputChannels == 0)
			{
				left.Clear();
				right.Clear();
				return result;
			}
			new ReadOnlySpan<float>(_outputBuffers[0], numSamples).CopyTo(left);
			new ReadOnlySpan<float>(_outputBuffers[_outputChannels > 1 ? 1 : 0], numSamples).CopyTo(right);
			return 0;
		}
		finally
		{
			Volatile.Write(ref _gate, 0);
		}
	}

	/// <summary>AHS: what a plug-in with one input gets of two sides. The same on both of them stays exactly as it is.</summary>
	public static float Middle(float left, float right) => (left + right) * 0.5f;

	/// <summary>AHS: a block that came while a state call held the processor: the clock moves on as if it ran (the caller's output is silence).</summary>
	private void SkipHeldBlock(int numSamples)
	{
		_samplePosition += Math.Clamp(numSamples, 0, MaxBlockSize);
		Interlocked.Increment(ref _skippedBlocks);
	}

	/// <summary>
	/// AHS: something waits for the next block: a note, an event or a parameter value. Ask on the thread that calls
	/// <see cref="Process" />.
	/// </summary>
	public bool HasQueued => _scheduledEvents.Count > (Options.LegacyScheduleReplay ? _scheduleCursor : 0) || HasQueuedValues
		|| !_immediateEvents.IsEmpty || !_liveEvents.IsEmpty || _pendingLiveEvents.Count > 0;

	/// <summary>AHS: a parameter value waits for the next block: the processor, and a state saved now, does not have it yet. Any thread.</summary>
	public bool HasQueuedValues => !_immediateParamChanges.IsEmpty || !_liveParamChanges.IsEmpty || _pendingLiveParamChanges.Count > 0;

	/// <summary>AHS: a window shows this instance, so it keeps running (its meters and analyser live on process calls).</summary>
	public bool Watched { get => Volatile.Read(ref _watched); set => Volatile.Write(ref _watched, value); }

	private bool _watched;

	/// <summary>AHS: a block the plug-in is not asked for (it is silent and nothing comes in): its clock moves on as if it ran.</summary>
	public void RestBlock(int numSamples)
	{
		Interlocked.Increment(ref _clockSequence);
		Volatile.Write(ref _blockStartSample, _samplePosition);
		Volatile.Write(ref _blockStartTimestampTicks, Stopwatch.GetTimestamp());
		Interlocked.Increment(ref _clockSequence);
		_samplePosition += numSamples;
	}

	/// <summary>AHS: room made off the audio thread for what it queues while playing (a note per hit, parameter values, note ids).</summary>
	private void ReserveForAudioThread()
	{
		_scheduledEvents.EnsureCapacity(1024);
		_pendingLiveParamChanges.EnsureCapacity(256);
		_pendingLiveEvents.EnsureCapacity(64);
		// A concurrent queue keeps the largest ring it grew to: grown here, it does not grow in a callback.
		for (int i = 0; i < 300; i++)
		{
			_immediateParamChanges.Enqueue((0u, 0.0));
		}
		while (_immediateParamChanges.TryDequeue(out _))
		{
		}
		if (_isInstrument && Options.UniqueNoteIds)
		{
			for (int pitch = 0; pitch < 128; pitch++)
			{
				_openNoteIds[pitch] = new Queue<int>(8);
			}
		}
		if (_isInstrument)
		{
			// Scheduling and stopping once: what .NET makes for their first run is made here.
			ScheduleNoteOff(1L, 0);
			ScheduleNoteOn(0L, 0, 0f);
			SortSchedule();
			StopScheduledNotes(0L);
			ResetEventSchedule();
			_noteIdCounter = 0;
			_scheduleSequence = 0L;
		}
	}

	/// <summary>AHS: puts the scheduled events in the order of their time, those of one time in the order they came.</summary>
	private void SortSchedule()
	{
		_scheduledEvents.Sort(static (ScheduledEvent a, ScheduledEvent b) =>
		{
			int c = a.SampleTime.CompareTo(b.SampleTime);
			return c != 0 ? c : a.Sequence.CompareTo(b.Sequence);
		});
		_scheduleSorted = true;
	}

	/// <summary>AHS: no note is open any more. The queues stay, each pitch's: the audio thread makes none.</summary>
	private void ForgetOpenNotes()
	{
		foreach (KeyValuePair<int, Queue<int>> open in _openNoteIds)
		{
			open.Value.Clear();
		}
	}

	private unsafe void ProcessInterleaved(ReadOnlySpan<float> interleavedInput, Span<float> interleavedOutput, int numSamples)
	{
		if (_processor == null)
		{
			throw new ObjectDisposedException("Vst3Plugin");
		}
		ArgumentOutOfRangeException.ThrowIfNegative(numSamples, "numSamples");
		ArgumentOutOfRangeException.ThrowIfGreaterThan(numSamples, MaxBlockSize, "numSamples");
		if (interleavedInput.Length < numSamples * _inputChannels)
		{
			throw new ArgumentException($"Input buffer too small for numSamples * {_inputChannels} floats.", "interleavedInput");
		}
		if (interleavedOutput.Length < numSamples * _outputChannels)
		{
			throw new ArgumentException($"Output buffer too small for numSamples * {_outputChannels} floats.", "interleavedOutput");
		}
		for (int i = 0; i < _inputChannels; i++)
		{
			Span<float> span = new Span<float>(_inputBuffers[i], numSamples);
			for (int j = 0; j < numSamples; j++)
			{
				span[j] = interleavedInput[j * _inputChannels + i];
			}
		}
		int num3 = RunBlock(numSamples);
		if (num3 != 0)
		{
			throw new InvalidOperationException($"IAudioProcessor::process failed (HRESULT 0x{num3:X8}).");
		}
		for (int num4 = 0; num4 < _outputChannels; num4++)
		{
			ReadOnlySpan<float> readOnlySpan = new ReadOnlySpan<float>(_outputBuffers[num4], numSamples);
			for (int num5 = 0; num5 < numSamples; num5++)
			{
				interleavedOutput[num5 * _outputChannels + num4] = readOnlySpan[num5];
			}
		}
	}

	/// <summary>
	/// AHS: one block from the plug-in's own input buffers into its own output buffers, with the events and
	/// parameter changes due in it. The clock moves on also when the plug-in refuses the block: notes are scheduled
	/// against it, and a clock that stood still made every later one late.
	/// </summary>
	private unsafe int RunBlock(int numSamples)
	{
		ClearOutputs(numSamples);
		Interlocked.Increment(ref _clockSequence);
		Volatile.Write(ref _blockStartSample, _samplePosition);
		Volatile.Write(ref _blockStartTimestampTicks, Stopwatch.GetTimestamp());
		Interlocked.Increment(ref _clockSequence);
		long num = _samplePosition + numSamples;
		nint inputParameterChanges = IntPtr.Zero;
		DrainLiveParamChangesIntoPending();
		if ((HasPendingParamChangesInBlock(num) || !_immediateParamChanges.IsEmpty) && _inputChanges != null)
		{
			_inputChanges.BeginBlock();
			(uint, double) result;
			while (_immediateParamChanges.TryDequeue(out result))
			{
				_inputChanges.AcquireQueue(result.Item1).Append(0, result.Item2);
				ForgetReported(result.Item1);
			}
			DispatchPendingParamChanges(num, numSamples);
			inputParameterChanges = _inputChangesPtr;
		}
		nint inputEvents = IntPtr.Zero;
		if (_isInstrument && _inputEvents != null)
		{
			_inputEvents.Clear();
			Event result2;
			while (_immediateEvents.TryDequeue(out result2))
			{
				result2.SampleOffset = 0;
				EmitInputEvent(result2);
			}
			// AHS: the list holds only what is still to come. 3.3.0 kept every event ever scheduled and, after
			// each new one, sorted the list and started again from its first entry, so every earlier note-on and
			// note-off was sent again at offset 0 of the next block (live playback schedules a note per hit).
			if (!_scheduleSorted)
			{
				SortSchedule();
				if (Options.LegacyScheduleReplay)
				{
					_scheduleCursor = 0;
				}
			}
			int emitted = (Options.LegacyScheduleReplay ? _scheduleCursor : 0);
			while (emitted < _scheduledEvents.Count && _scheduledEvents[emitted].SampleTime < num)
			{
				ScheduledEvent scheduledEvent = _scheduledEvents[emitted];
				Event nativeEvent = scheduledEvent.NativeEvent;
				long num2 = scheduledEvent.SampleTime - _samplePosition;
				nativeEvent.SampleOffset = (int)((num2 < 0) ? 0 : num2);
				EmitInputEvent(nativeEvent);
				emitted++;
			}
			if (Options.LegacyScheduleReplay)
			{
				_scheduleCursor = emitted;
			}
			else if (emitted > 0)
			{
				_scheduledEvents.RemoveRange(0, emitted);
			}
			DrainLiveEventsIntoPending();
			DispatchPendingLiveEvents(num, numSamples);
			inputEvents = _inputEventsPtr;
		}
		BlockObserver?.Invoke(_samplePosition, numSamples, _observed, _observedCount);
		_observedCount = 0;
		if (inputParameterChanges != IntPtr.Zero)
		{
			_settledSamples = 0L;
		}
		int num3 = CallProcessor(numSamples, inputParameterChanges, inputEvents);
		_settledSamples += numSamples;
		TakeReported();
		if (_sysexBuffersThisBlock.Count > 0)
		{
			FreeSysExBuffers();
		}
		_samplePosition += numSamples;
		if (num3 != 0)
		{
			return num3;
		}
		_lastOutputSilenceFlags = _outputBus->SilenceFlags;
		return 0;
	}

	/// <summary>AHS: silence in the output buffers, and in what the side-chain inputs get.</summary>
	private unsafe void ClearOutputs(int numSamples)
	{
		for (int k = 0; k < _outputChannels; k++)
		{
			new Span<float>(_outputBuffers[k], numSamples).Clear();
		}
		if (_auxSilence != null)
		{
			new Span<float>(_auxSilence, numSamples).Clear();
		}
	}

	/// <summary>
	/// AHS: so long a plug-in runs after it was made, or got settings or a value, before it is told of a silent input. Pro-Q 3 does
	/// nothing in a silent block, and glided its settings in over the first milliseconds of the next sound instead.
	/// </summary>
	private const double SettleSeconds = 0.2;

	/// <summary>AHS: samples it has run since then.</summary>
	private long _settledSamples;

	/// <summary>
	/// AHS: which channels are silent, said anew before every block (a plug-in writes into these too): the inputs as they are
	/// (<see cref="SettleSeconds" />), the side-chains always, and no output until the plug-in says so. 3.3.0 set them once, as the
	/// memory was made.
	/// </summary>
	private unsafe void SetSilenceFlags(int numSamples)
	{
		ulong silent = 0uL;
		for (int i = 0; i < _inputChannels && _settledSamples >= SettleSeconds * SampleRate; i++)
		{
			if (!new ReadOnlySpan<float>(_inputBuffers[i], numSamples).ContainsAnyExcept(0f))
			{
				silent |= 1uL << i;
			}
		}
		if (_inputBusCount > 0)
		{
			_inputBus->SilenceFlags = silent;
		}
		for (int b = 1; b < _inputBusCount; b++)
		{
			_inputBus[b].SilenceFlags = (1uL << _inputBus[b].NumChannels) - 1;
		}
		for (int b = 0; b < _outputBusCount; b++)
		{
			_outputBus[b].SilenceFlags = 0uL;
		}
	}

	/// <summary>AHS: the call into the plug-in, at the clock's place.</summary>
	private unsafe int CallProcessor(int numSamples, nint inputParameterChanges, nint inputEvents)
	{
		ProcessContext processContext = default;
		if (_isInstrument || Options.EffectContext)
		{
			processContext = BuildProcessContext(_samplePosition);
		}
		SetSilenceFlags(numSamples);
		_outputEvents?.Clear();
		_outputChanges?.BeginBlock();
		ProcessData data = new ProcessData
		{
			ProcessMode = (int)Options.ProcessMode,
			SymbolicSampleSize = 0,
			NumSamples = numSamples,
			NumInputs = _inputBusCount,
			NumOutputs = _outputBusCount,
			Inputs = (nint)_inputBus,
			Outputs = (nint)_outputBus,
			InputParameterChanges = inputParameterChanges,
			OutputParameterChanges = _outputChangesPtr,
			InputEvents = inputEvents,
			OutputEvents = _outputEventsPtr,
			ProcessContext = ((_isInstrument || Options.EffectContext) ? ((nint)(&processContext)) : IntPtr.Zero)
		};
		// AHS: straight through the interface's table. The generated wrapper looks the interface up on every call.
		return _processFunction(_processorPtr, &data);
	}

	/// <summary>
	/// Schedules a note-on at an absolute position on the plug-in's sample timeline (the clock
	/// <see cref="M:NAudio.Vst3.Vst3Plugin.Process(System.ReadOnlySpan{System.Single},System.Span{System.Single},System.Int32)" /> advances by <c>numSamples</c> each block). The event is delivered in
	/// the block whose range contains <paramref name="sampleTime" />.
	/// </summary>
	/// <param name="sampleTime">Absolute sample position at which the note starts.</param>
	/// <param name="pitch">MIDI note number (0–127).</param>
	/// <param name="velocity">Normalised velocity in [0, 1].</param>
	/// <param name="channel">Event-bus channel (0-based).</param>
	/// <exception cref="T:System.InvalidOperationException">The plug-in is not an instrument.</exception>
	public void ScheduleNoteOn(long sampleTime, int pitch, float velocity, int channel = 0)
	{
		ScheduleNote(sampleTime, EventType.NoteOn, channel, pitch, velocity);
	}

	/// <summary>Schedules a note-off at an absolute sample position. See <see cref="M:NAudio.Vst3.Vst3Plugin.ScheduleNoteOn(System.Int64,System.Int32,System.Single,System.Int32)" />.</summary>
	public void ScheduleNoteOff(long sampleTime, int pitch, float velocity = 0f, int channel = 0)
	{
		ScheduleNote(sampleTime, EventType.NoteOff, channel, pitch, velocity);
	}

	/// <summary>
	/// AHS addition: queues a parameter value for the processor at offset 0 of the next
	/// <see cref="M:NAudio.Vst3.Vst3Plugin.Process(System.ReadOnlySpan{System.Single},System.Span{System.Single},System.Int32)" />
	/// block, without touching the edit controller, so the audio thread can play automation.
	/// </summary>
	public void QueueProcessorParameter(uint id, double value)
	{
		if (_reported.TryGetValue(id, out Reported? of))
		{
			Volatile.Write(ref of.Curve, true);
		}
		_immediateParamChanges.Enqueue((id, value));
	}

	/// <summary>
	/// AHS: ends every scheduled note at <paramref name="atSample" /> (transport stop or a jump). A note
	/// still to start is dropped; a note already sounding gets its own scheduled note-off, with its own note
	/// id, moved to <paramref name="atSample" />. Before, Stop sent a new note-off with no id (-1), which a
	/// synth that tracks note ids ignores (the note hung), and the old note-off stayed queued and later cut
	/// a new note of the same pitch. Call on the thread that calls <see cref="Process" />.
	/// </summary>
	public void StopScheduledNotes(long atSample)
	{
		if (!_isInstrument)
		{
			return;
		}
		// Only what is still to be sent (the legacy replay keeps sent events before its cursor; they stay as they are).
		int start = Options.LegacyScheduleReplay ? Math.Min(_scheduleCursor, _scheduledEvents.Count) : 0;
		StopAt(_scheduledEvents, start, atSample, static e => e.NativeEvent.Type == (ushort)EventType.NoteOn,
			static e => e.NativeEvent.Type == (ushort)EventType.NoteOff, static e => e.SampleTime, static (e, at) => new ScheduledEvent(at, e.NativeEvent, e.Sequence));
		_scheduleSorted = false;
		ForgetOpenNotes();
	}

	/// <summary>AHS: leaves of the events from <paramref name="start" /> on what a stop at <paramref name="at" /> does: no note-on, every later note-off moved to it, the rest as they were. In the list itself: the audio thread makes no other.</summary>
	internal static void StopAt<T>(List<T> events, int start, long at, Func<T, bool> isOn, Func<T, bool> isOff, Func<T, long> time, Func<T, long, T> retime)
	{
		int kept = start;
		for (int i = start; i < events.Count; i++)
		{
			T e = events[i];
			if (isOn(e))
			{
				continue;
			}
			events[kept++] = isOff(e) && time(e) > at ? retime(e, at) : e;
		}
		events.RemoveRange(kept, events.Count - kept);
	}

	/// <summary>AHS: scheduled events not yet sent (tests): their sample, whether a note-on, and the note id.</summary>
	public unsafe IReadOnlyList<(long Sample, bool On, int NoteId)> PendingNotes()
	{
		List<(long, bool, int)> list = new List<(long, bool, int)>();
		foreach (ScheduledEvent e in _scheduledEvents)
		{
			Event ev = e.NativeEvent;
			bool on = ev.Type == (ushort)EventType.NoteOn;
			int id = on ? ((NoteOnEvent*)ev.UnionData)->NoteId : ((NoteOffEvent*)ev.UnionData)->NoteId;
			list.Add((e.SampleTime, on, id));
		}
		return list;
	}

	/// <summary>Clears all scheduled events and resets the sample clock to zero.</summary>
	public void ResetEventSchedule()
	{
		_scheduledEvents.Clear();
		_scheduleCursor = 0;
		_scheduleSorted = true;
		_samplePosition = 0L;
		ForgetOpenNotes();
	}

	/// <summary>
	/// Sends a note-on to be delivered at the start of the next <see cref="M:NAudio.Vst3.Vst3Plugin.Process(System.ReadOnlySpan{System.Single},System.Span{System.Single},System.Int32)" /> block. Safe to
	/// call from any thread (e.g. a MIDI input callback) — the event is queued and consumed on the
	/// audio thread. This is the realtime/live counterpart to <see cref="M:NAudio.Vst3.Vst3Plugin.ScheduleNoteOn(System.Int64,System.Int32,System.Single,System.Int32)" />.
	/// </summary>
	/// <param name="pitch">MIDI note number (0–127).</param>
	/// <param name="velocity">Normalised velocity in [0, 1].</param>
	/// <param name="channel">Event-bus channel (0-based).</param>
	/// <exception cref="T:System.InvalidOperationException">The plug-in is not an instrument.</exception>
	/// <param name="arrivalTicks">
	/// Optional <see cref="M:System.Diagnostics.Stopwatch.GetTimestamp" /> tick of when the MIDI event arrived. When
	/// supplied (or left at the default 0, in which case the current timestamp is captured
	/// inside), the event is dispatched at the matching sub-block sample offset on the next
	/// <see cref="M:NAudio.Vst3.Vst3Plugin.Process(System.ReadOnlySpan{System.Single},System.Span{System.Single},System.Int32)" /> call — sample-accurate timing rather than always firing at sample 0
	/// of the next block. Pass a non-zero value when you want to use a timestamp captured
	/// earlier than the call to <see cref="M:NAudio.Vst3.Vst3Plugin.SendNoteOn(System.Int32,System.Single,System.Int32,System.Int64)" /> (e.g. inside a MIDI callback that does
	/// other work first).
	/// </param>
	public void SendNoteOn(int pitch, float velocity, int channel = 0, long arrivalTicks = 0L)
	{
		EnsureInstrument();
		_activeNotes[(channel << 8) | (pitch & 0xFF)] = 1;
		long item = ComputeTargetSample((arrivalTicks == 0L) ? Stopwatch.GetTimestamp() : arrivalTicks);
		_liveEvents.Enqueue((item, BuildNoteEvent(EventType.NoteOn, channel, pitch, velocity)));
	}

	/// <summary>Sends a note-off for the next block from any thread. See <see cref="M:NAudio.Vst3.Vst3Plugin.SendNoteOn(System.Int32,System.Single,System.Int32,System.Int64)" />.</summary>
	public void SendNoteOff(int pitch, float velocity = 0f, int channel = 0, long arrivalTicks = 0L)
	{
		EnsureInstrument();
		_activeNotes.TryRemove((channel << 8) | (pitch & 0xFF), out var _);
		long item = ComputeTargetSample((arrivalTicks == 0L) ? Stopwatch.GetTimestamp() : arrivalTicks);
		_liveEvents.Enqueue((item, BuildNoteEvent(EventType.NoteOff, channel, pitch, velocity)));
	}

	/// <summary>
	/// Sends a note-off for every note currently sounding (a "panic"). Safe to call from any thread.
	/// Use on stop, or to clear a stuck voice when a note-off was missed. Panic notes fire at
	/// offset 0 of the next block — sample-accurate timing isn't relevant for an emergency stop.
	/// </summary>
	public void AllNotesOff()
	{
		EnsureInstrument();
		foreach (int key in _activeNotes.Keys)
		{
			_liveEvents.Enqueue((0L, BuildNoteEvent(EventType.NoteOff, key >> 8, key & 0xFF, 0f)));
		}
		_activeNotes.Clear();
	}

	/// <summary>
	/// Routes a MIDI control change (CC 0–127) to its assigned parameter and queues it for the next
	/// block. Safe to call from any thread. Returns <c>false</c> if the plug-in doesn't map that CC.
	/// </summary>
	/// <param name="controllerNumber">MIDI controller number (0–127), e.g. 1 = mod wheel, 64 = sustain.</param>
	/// <param name="normalizedValue">The value normalised to [0, 1] (e.g. raw CC value / 127).</param>
	/// <param name="arrivalTicks">Optional <see cref="M:System.Diagnostics.Stopwatch.GetTimestamp" /> tick of when the
	/// controller change arrived (e.g. inside a MIDI callback). When 0 / unspecified the current
	/// timestamp is captured inside. See <see cref="M:NAudio.Vst3.Vst3Plugin.SendNoteOn(System.Int32,System.Single,System.Int32,System.Int64)" /> for sample-accurate timing details.</param>
	public bool SendControlChange(int controllerNumber, double normalizedValue, long arrivalTicks = 0L)
	{
		return RouteController((short)controllerNumber, normalizedValue, arrivalTicks);
	}

	/// <summary>Routes pitch-bend (0 = full down, 0.5 = centre, 1 = full up). See <see cref="M:NAudio.Vst3.Vst3Plugin.SendControlChange(System.Int32,System.Double,System.Int64)" />.</summary>
	public bool SendPitchBend(double normalizedValue, long arrivalTicks = 0L)
	{
		return RouteController(129, normalizedValue, arrivalTicks);
	}

	/// <summary>Routes channel pressure / aftertouch. See <see cref="M:NAudio.Vst3.Vst3Plugin.SendControlChange(System.Int32,System.Double,System.Int64)" />.</summary>
	public bool SendChannelPressure(double normalizedValue, long arrivalTicks = 0L)
	{
		return RouteController(128, normalizedValue, arrivalTicks);
	}

	/// <summary>
	/// Selects a program by MIDI program number, queued for the next block. VST 3 has no program-change
	/// event — this drives the plug-in's program-list parameter (flagged <c>IsProgramChange</c>) to the
	/// matching normalised value. Safe to call from any thread. Returns <c>false</c> if the plug-in has no
	/// such parameter. See <see cref="M:NAudio.Vst3.Vst3Plugin.SendNoteOn(System.Int32,System.Single,System.Int32,System.Int64)" /> for the <paramref name="arrivalTicks" /> timing.
	/// </summary>
	/// <param name="program">MIDI program number (0–127).</param>
	/// <param name="arrivalTicks">Optional <see cref="M:System.Diagnostics.Stopwatch.GetTimestamp" /> arrival tick; 0 captures it inside.</param>
	public bool SendProgramChange(int program, long arrivalTicks = 0L)
	{
		if (!_hasProgramChange)
		{
			return false;
		}
		long item = ComputeTargetSample((arrivalTicks == 0L) ? Stopwatch.GetTimestamp() : arrivalTicks);
		_liveParamChanges.Enqueue((item, _programChangeParamId, NormalizedProgram(program)));
		return true;
	}

	/// <summary>
	/// Resolves a VST 3 controller number to its assigned parameter (via the cached
	/// <c>IMidiMapping</c> table) and queues a normalised change. In VST 3, CC / pitch-bend /
	/// aftertouch are parameter changes, not events.
	/// </summary>
	private bool RouteController(short controller, double normalizedValue, long arrivalTicks)
	{
		if (!_midiCcToParam.TryGetValue(controller, out var value))
		{
			return false;
		}
		double item;
		if (normalizedValue < 0.0)
		{
			item = 0.0;
		}
		else
		{
			item = ((normalizedValue > 1.0) ? 1.0 : normalizedValue);
		}
		long item2 = ComputeTargetSample((arrivalTicks == 0L) ? Stopwatch.GetTimestamp() : arrivalTicks);
		_liveParamChanges.Enqueue((item2, value, item));
		return true;
	}

	/// <summary>
	/// Queues a note-on to fire at sample offset 0 of the next <see cref="M:NAudio.Vst3.Vst3Plugin.Process(System.ReadOnlySpan{System.Single},System.Span{System.Single},System.Int32)" /> call, in arrival
	/// order. This is the counterpart to <see cref="M:NAudio.Vst3.Vst3Plugin.SendNoteOn(System.Int32,System.Single,System.Int32,System.Int64)" /> for <em>segment-driven</em> hosts —
	/// an offline renderer, or a <c>SequencedMidiPlayer</c> that has already split the audio block at
	/// each event's frame so every event belongs at the start of the next (sub-)block. Unlike
	/// <see cref="M:NAudio.Vst3.Vst3Plugin.SendNoteOn(System.Int32,System.Single,System.Int32,System.Int64)" /> it consults no wall clock, so it is correct under faster-than-real-time
	/// rendering. Call it on the same thread as <see cref="M:NAudio.Vst3.Vst3Plugin.Process(System.ReadOnlySpan{System.Single},System.Span{System.Single},System.Int32)" /> (the audio/render thread); for
	/// cross-thread live input use <see cref="M:NAudio.Vst3.Vst3Plugin.SendNoteOn(System.Int32,System.Single,System.Int32,System.Int64)" /> instead.
	/// </summary>
	/// <param name="pitch">MIDI note number (0–127).</param>
	/// <param name="velocity">Normalised velocity in [0, 1].</param>
	/// <param name="channel">Event-bus channel (0-based).</param>
	/// <exception cref="T:System.InvalidOperationException">The plug-in is not an instrument.</exception>
	public void EnqueueNoteOn(int pitch, float velocity, int channel = 0)
	{
		EnsureInstrument();
		_activeNotes[(channel << 8) | (pitch & 0xFF)] = 1;
		_immediateEvents.Enqueue(BuildNoteEvent(EventType.NoteOn, channel, pitch, velocity));
	}

	/// <summary>Queues a note-off to fire at offset 0 of the next block. See <see cref="M:NAudio.Vst3.Vst3Plugin.EnqueueNoteOn(System.Int32,System.Single,System.Int32)" />.</summary>
	public void EnqueueNoteOff(int pitch, float velocity = 0f, int channel = 0)
	{
		EnsureInstrument();
		_activeNotes.TryRemove((channel << 8) | (pitch & 0xFF), out var _);
		_immediateEvents.Enqueue(BuildNoteEvent(EventType.NoteOff, channel, pitch, velocity));
	}

	/// <summary>
	/// Routes a MIDI control change to its assigned parameter, to fire at offset 0 of the next block.
	/// The segment-driven counterpart to <see cref="M:NAudio.Vst3.Vst3Plugin.SendControlChange(System.Int32,System.Double,System.Int64)" />; returns <c>false</c> if the
	/// plug-in doesn't map that CC. See <see cref="M:NAudio.Vst3.Vst3Plugin.EnqueueNoteOn(System.Int32,System.Single,System.Int32)" />.
	/// </summary>
	public bool EnqueueControlChange(int controllerNumber, double normalizedValue)
	{
		return RouteControllerImmediate((short)controllerNumber, normalizedValue);
	}

	/// <summary>Routes pitch-bend at offset 0 of the next block. See <see cref="M:NAudio.Vst3.Vst3Plugin.EnqueueControlChange(System.Int32,System.Double)" />.</summary>
	public bool EnqueuePitchBend(double normalizedValue)
	{
		return RouteControllerImmediate(129, normalizedValue);
	}

	/// <summary>Routes channel pressure / aftertouch at offset 0 of the next block. See <see cref="M:NAudio.Vst3.Vst3Plugin.EnqueueControlChange(System.Int32,System.Double)" />.</summary>
	public bool EnqueueChannelPressure(double normalizedValue)
	{
		return RouteControllerImmediate(128, normalizedValue);
	}

	/// <summary>
	/// Selects a program by MIDI program number, to take effect at offset 0 of the next block — the
	/// segment-driven counterpart to <see cref="M:NAudio.Vst3.Vst3Plugin.SendProgramChange(System.Int32,System.Int64)" />. Returns <c>false</c> if the plug-in
	/// has no program-change parameter. See <see cref="M:NAudio.Vst3.Vst3Plugin.EnqueueNoteOn(System.Int32,System.Single,System.Int32)" />.
	/// </summary>
	public bool EnqueueProgramChange(int program)
	{
		if (!_hasProgramChange)
		{
			return false;
		}
		_immediateParamChanges.Enqueue((_programChangeParamId, NormalizedProgram(program)));
		return true;
	}

	/// <summary>
	/// Sends a System Exclusive message to the instrument as a VST 3 <c>DataEvent</c>, delivered live on
	/// the next block. Safe to call from any thread. <paramref name="data" /> is the raw MIDI SysEx
	/// message including the leading <c>F0</c> and trailing <c>F7</c>; it is copied, so the caller's
	/// buffer can be reused immediately. Empty messages are ignored. Most instruments ignore SysEx; this
	/// just delivers it. See <see cref="M:NAudio.Vst3.Vst3Plugin.SendNoteOn(System.Int32,System.Single,System.Int32,System.Int64)" /> for the <paramref name="arrivalTicks" /> timing.
	/// </summary>
	public void SendSysEx(ReadOnlySpan<byte> data, long arrivalTicks = 0L)
	{
		EnsureInstrument();
		if (data.Length != 0)
		{
			long item = ComputeTargetSample((arrivalTicks == 0L) ? Stopwatch.GetTimestamp() : arrivalTicks);
			_liveEvents.Enqueue((item, BuildDataEvent(data)));
		}
	}

	/// <summary>
	/// Queues a System Exclusive message to fire at offset 0 of the next block — the segment-driven
	/// counterpart to <see cref="M:NAudio.Vst3.Vst3Plugin.SendSysEx(System.ReadOnlySpan{System.Byte},System.Int64)" />. <paramref name="data" /> is the raw SysEx message
	/// (<c>F0</c>…<c>F7</c>), copied; empty messages are ignored. See <see cref="M:NAudio.Vst3.Vst3Plugin.EnqueueNoteOn(System.Int32,System.Single,System.Int32)" />.
	/// </summary>
	public void EnqueueSysEx(ReadOnlySpan<byte> data)
	{
		EnsureInstrument();
		if (data.Length != 0)
		{
			_immediateEvents.Enqueue(BuildDataEvent(data));
		}
	}

	private unsafe static Event BuildDataEvent(ReadOnlySpan<byte> data)
	{
		nint num = Marshal.AllocHGlobal(data.Length);
		data.CopyTo(new Span<byte>((void*)num, data.Length));
		Event result = new Event
		{
			BusIndex = 0,
			SampleOffset = 0,
			PpqPosition = 0.0,
			Flags = 1,
			Type = 2
		};
		*(DataEvent*)result.UnionData = new DataEvent
		{
			Size = (uint)data.Length,
			Type = 0u,
			Bytes = num
		};
		return result;
	}

	private unsafe void EmitInputEvent(Event ev)
	{
		_inputEvents.Add(in ev);
		if (BlockObserver != null)
		{
			if (_observedCount == _observed.Length)
			{
				Array.Resize(ref _observed, _observed.Length * 2);
			}
			int channel = -1, pitch = -1, noteId = -1;
			float velocity = 0f;
			if (ev.Type == 0)
			{
				NoteOnEvent on = *(NoteOnEvent*)ev.UnionData;
				channel = on.Channel; pitch = on.Pitch; noteId = on.NoteId; velocity = on.Velocity;
			}
			else if (ev.Type == 1)
			{
				NoteOffEvent off = *(NoteOffEvent*)ev.UnionData;
				channel = off.Channel; pitch = off.Pitch; noteId = off.NoteId; velocity = off.Velocity;
			}
			_observed[_observedCount++] = new Vst3EventInfo(ev.Type, ev.SampleOffset, channel, pitch, noteId, velocity, ev.Flags);
		}
		if (ev.Type == 2)
		{
			_sysexBuffersThisBlock.Add(((DataEvent*)ev.UnionData)->Bytes);
		}
	}

	private void FreeSysExBuffers()
	{
		for (int i = 0; i < _sysexBuffersThisBlock.Count; i++)
		{
			if (_sysexBuffersThisBlock[i] != IntPtr.Zero)
			{
				Marshal.FreeHGlobal(_sysexBuffersThisBlock[i]);
			}
		}
		_sysexBuffersThisBlock.Clear();
	}

	private unsafe void DrainQueuedSysExBuffers()
	{
		Event result;
		while (_immediateEvents.TryDequeue(out result))
		{
			if (result.Type == 2)
			{
				Marshal.FreeHGlobal(((DataEvent*)result.UnionData)->Bytes);
			}
		}
		(long, Event) result2;
		while (_liveEvents.TryDequeue(out result2))
		{
			Event item = result2.Item2;
			if (item.Type == 2)
			{
				Marshal.FreeHGlobal(((DataEvent*)item.UnionData)->Bytes);
			}
		}
		foreach (var pendingLiveEvent in _pendingLiveEvents)
		{
			Event item2 = pendingLiveEvent.Ev;
			if (item2.Type == 2)
			{
				Marshal.FreeHGlobal(((DataEvent*)item2.UnionData)->Bytes);
			}
		}
		_pendingLiveEvents.Clear();
	}

	/// <summary>Segment-driven counterpart to <see cref="M:NAudio.Vst3.Vst3Plugin.RouteController(System.Int16,System.Double,System.Int64)" /> — queues at offset 0, no wall clock.</summary>
	private bool RouteControllerImmediate(short controller, double normalizedValue)
	{
		if (!_midiCcToParam.TryGetValue(controller, out var value))
		{
			return false;
		}
		double item;
		if (normalizedValue < 0.0)
		{
			item = 0.0;
		}
		else
		{
			item = ((normalizedValue > 1.0) ? 1.0 : normalizedValue);
		}
		_immediateParamChanges.Enqueue((value, item));
		return true;
	}

	private double NormalizedProgram(int program)
	{
		int num = ((_programChangeStepCount > 0) ? _programChangeStepCount : 127);
		double num2 = (double)program / (double)num;
		if (!(num2 < 0.0))
		{
			if (!(num2 > 1.0))
			{
				return num2;
			}
			return 1.0;
		}
		return 0.0;
	}

	private void CacheProgramChangeParameter()
	{
		foreach (Vst3Parameter parameter in Parameters)
		{
			if (parameter.IsProgramChange)
			{
				_hasProgramChange = true;
				_programChangeParamId = parameter.Id;
				_programChangeStepCount = parameter.StepCount;
				_programChangeUnitId = parameter.UnitId;
				break;
			}
		}
	}

	/// <summary>
	/// Sets the musical/transport context (tempo, time signature, playhead, playing state) the host
	/// presents to the instrument's <c>ProcessContext</c> on subsequent <see cref="M:NAudio.Vst3.Vst3Plugin.Process(System.ReadOnlySpan{System.Single},System.Span{System.Single},System.Int32)" /> calls,
	/// so tempo-following plug-ins lock to the host timeline. Push a fresh snapshot per block (as
	/// <see cref="T:NAudio.Vst3.Vst3MidiInstrument" /> does from a sequencer <c>Transport</c>). Call it on the audio
	/// thread. Until set — or after <see cref="M:NAudio.Vst3.Vst3Plugin.ClearMusicalContext" /> — the instrument gets a
	/// free-running 120-BPM, 4/4, stopped context. No effect on effects (they receive no context).
	/// </summary>
	public void SetMusicalContext(in Vst3MusicalContext context)
	{
		SetMusicalContext(in context, context.ProjectTimeSamples, 0.0, 0.0);
	}

	/// <summary>
	/// AHS: the same for a song that can jump and loop. <paramref name="continuousSamples" /> only goes up, whatever the playhead does
	/// (<c>continousTimeSamples</c>); the loop goes from <paramref name="cycleStart" /> to <paramref name="cycleEnd" />, quarter notes on
	/// the playhead's own count. No longer than 0: there is none.
	/// </summary>
	public void SetMusicalContext(in Vst3MusicalContext context, long continuousSamples, double cycleStart, double cycleEnd)
	{
		_musicalContext = context;
		_continuousSamples = continuousSamples;
		_cycleStart = cycleStart;
		_cycleEnd = cycleEnd;
	}

	/// <summary>Reverts to the free-running default context. See <see cref="M:NAudio.Vst3.Vst3Plugin.SetMusicalContext(NAudio.Vst3.Vst3MusicalContext@)" />.</summary>
	public void ClearMusicalContext()
	{
		_musicalContext = null;
	}

	/// <summary>AHS: raised with the <c>RestartFlags</c> whenever the plug-in calls <c>IComponentHandler::restartComponent</c> (any thread).</summary>
	public event Action<Vst3Plugin, int>? RestartRequested;

	/// <summary>AHS: a control in the plug-in's own window took a new value (id, normalised). On the thread the plug-in calls from, usually the UI's.</summary>
	public event Action<uint, double>? ControlMoved;

	/// <summary>AHS: the mouse took hold of a control in the plug-in's own window (true) or let go of it (false).</summary>
	public event Action<uint, bool>? ControlHeld;

	/// <summary>
	/// AHS: the plug-in's own window shows this value; the processor is not told (it has it: automation reached it with
	/// <see cref="QueueProcessorParameter" />). On the UI thread, as every call to the edit controller.
	/// </summary>
	public void ShowParameter(uint id, double value) => _controller?.SetParamNormalized(id, Math.Clamp(value, 0, 1));

	private bool IsShowing => Volatile.Read(ref _showingOn) == Environment.CurrentManagedThreadId;

	/// <summary>AHS: a hand or the app set it: that is newer than what the plug-in reported of it.</summary>
	private void SetByHand(uint id)
	{
		if (_reported.TryGetValue(id, out Reported? of))
		{
			Volatile.Write(ref of.HoldsUntil, Environment.TickCount64 + HandHolds);
			Volatile.Write(ref of.Curve, false);
			Volatile.Write(ref of.New, 0);
		}
	}

	/// <summary>AHS: a value goes into the processor now: what it reported before that is old. On the audio thread.</summary>
	private void ForgetReported(uint id)
	{
		if (_reported.TryGetValue(id, out Reported? of))
		{
			Volatile.Write(ref of.New, 0);
		}
	}

	/// <summary>AHS: the last value of each parameter the plug-in reported in the block that just ran. On the audio thread: it neither allocates nor waits.</summary>
	private void TakeReported()
	{
		int count = _outputChanges?.GetParameterCount() ?? 0;
		for (int i = 0; i < count; i++)
		{
			if (_outputChanges!.TryGetLast(i, out uint id, out double value) && double.IsFinite(value) && _reported.TryGetValue(id, out Reported? of))
			{
				Volatile.Write(ref of.Value, value);
				Volatile.Write(ref of.New, 1);
				Volatile.Write(ref _anyReported, 1);
			}
		}
	}

	/// <summary>
	/// AHS: the window gets what the plug-in reported since the last time (IEditController::setParamNormalized, as VST 3 asks of the host).
	/// Nobody turned those: the processor is not told, and whatever the plug-in says back is no edit. A knob that a curve plays is
	/// left to it, and one just set stays for a moment. On the UI thread.
	/// </summary>
	public void ShowReported()
	{
		if (Volatile.Read(ref _anyReported) == 0 || _controller is not { } controller || _closed || _showingOn != 0 || HasQueuedValues)
		{
			return;
		}
		Volatile.Write(ref _anyReported, 0);
		bool later = false;
		Volatile.Write(ref _showingOn, Environment.CurrentManagedThreadId);
		try
		{
			foreach (var (id, of) in _reported)
			{
				if (Volatile.Read(ref of.New) == 0)
				{
					continue;
				}
				if (Volatile.Read(ref of.Held) || Environment.TickCount64 < Volatile.Read(ref of.HoldsUntil))
				{
					later = true;
					continue;
				}
				// The mark first: a value that comes from here on marks it again.
				Interlocked.Exchange(ref of.New, 0);
				double value = Math.Clamp(Volatile.Read(ref of.Value), 0, 1);
				if (!Volatile.Read(ref of.Curve) && controller.GetParamNormalized(id) != value)
				{
					ReportsShown++;
					controller.SetParamNormalized(id, value);
				}
			}
		}
		finally
		{
			Volatile.Write(ref _showingOn, 0);
			if (later)
			{
				Volatile.Write(ref _anyReported, 1);
			}
		}
	}

	private void OnRestartComponent(int flags)
	{
		if (IsShowing)
		{
			// Its values are others, it says: those it was just told.
			flags &= ~4;
			if (flags == 0)
			{
				return;
			}
		}
		RestartRequested?.Invoke(this, flags);
		if ((flags & 8) != 0 && _processor != null)
		{
			int latencySamples = (int)_processor.GetLatencySamples();
			if (Volatile.Read(in _latencySamples) != latencySamples)
			{
				Volatile.Write(ref _latencySamples, latencySamples);
				LatencyChanged?.Invoke(this, EventArgs.Empty);
			}
		}
	}

	/// <summary>
	/// Translates a producer-side arrival timestamp (in <see cref="M:System.Diagnostics.Stopwatch.GetTimestamp" />
	/// ticks) into a target absolute sample on this plug-in's audio clock, by interpolating
	/// from the block-start snapshot captured at the top of the most recent
	/// <see cref="M:NAudio.Vst3.Vst3Plugin.Process(System.ReadOnlySpan{System.Single},System.Span{System.Single},System.Int32)" /> call. Before the first Process call (clock not yet snapped),
	/// targets at sample 0 so events fire on the first block.
	/// </summary>
	private long ComputeTargetSample(long arrivalTicks)
	{
		long blockStartSample;
		long blockStartTimestampTicks;
		SpinWait spin = default;
		while (true)
		{
			int before = Volatile.Read(ref _clockSequence);
			blockStartSample = Volatile.Read(ref _blockStartSample);
			blockStartTimestampTicks = Volatile.Read(ref _blockStartTimestampTicks);
			if ((before & 1) == 0 && Interlocked.CompareExchange(ref _clockSequence, 0, 0) == before)
			{
				break;
			}
			spin.SpinOnce();
		}
		if (blockStartTimestampTicks == 0L)
		{
			return 0L;
		}
		long num = (long)((double)(arrivalTicks - blockStartTimestampTicks) * (double)SampleRate / (double)Stopwatch.Frequency);
		// AHS: no block for half a second means the plug-in is not being run (the output is let go, the device is off), and its
		// sample clock stands. 3.3.0 counted that time too: a knob turned a minute after the last block reached the sound a minute
		// after playback had started again. Then it is due with the next block.
		return num > SampleRate / 2 ? blockStartSample : blockStartSample + num;
	}

	/// <summary>Moves every queued live event off the producer-side concurrent queue and onto
	/// the audio-thread-owned <see cref="F:NAudio.Vst3.Vst3Plugin._pendingLiveEvents" /> list. Idempotent / cheap when
	/// the queue is empty.</summary>
	private void DrainLiveEventsIntoPending()
	{
		(long, Event) result;
		while (_liveEvents.TryDequeue(out result))
		{
			_pendingLiveEvents.Add(result);
		}
		if (_pendingLiveEvents.Count > 1)
		{
			_pendingLiveEvents.Sort(((long TargetSample, Event Ev) a, (long TargetSample, Event Ev) b) => a.TargetSample.CompareTo(b.TargetSample));
		}
	}

	/// <summary>Adds every pending live event whose target falls in the current block to the
	/// native event list with the right sample offset, and removes those entries. Entries
	/// scheduled past <paramref name="blockEnd" /> stay on the list for the next block.</summary>
	private void DispatchPendingLiveEvents(long blockEnd, int numSamples)
	{
		int num = 0;
		for (int i = 0; i < _pendingLiveEvents.Count; i++)
		{
			(long, Event) tuple = _pendingLiveEvents[i];
			if (tuple.Item1 >= blockEnd)
			{
				break;
			}
			long value = tuple.Item1 - _samplePosition;
			Event item = tuple.Item2;
			item.SampleOffset = (int)Math.Clamp(value, 0L, numSamples - 1);
			EmitInputEvent(item);
			num++;
		}
		if (num > 0)
		{
			_pendingLiveEvents.RemoveRange(0, num);
		}
	}

	/// <summary>See <see cref="M:NAudio.Vst3.Vst3Plugin.DrainLiveEventsIntoPending" /> — same shape for live CC / pitch-bend / aftertouch.</summary>
	private void DrainLiveParamChangesIntoPending()
	{
		(long, uint, double) result;
		while (_liveParamChanges.TryDequeue(out result))
		{
			_pendingLiveParamChanges.Add(result);
		}
		// AHS: values due at the same sample keep their order (List.Sort may turn them round, and a knob ended on an earlier value).
		for (int i = 1; i < _pendingLiveParamChanges.Count; i++)
		{
			(long TargetSample, uint Id, double Value) change = _pendingLiveParamChanges[i];
			int at = i;
			for (; at > 0 && _pendingLiveParamChanges[at - 1].TargetSample > change.TargetSample; at--)
			{
				_pendingLiveParamChanges[at] = _pendingLiveParamChanges[at - 1];
			}
			_pendingLiveParamChanges[at] = change;
		}
	}

	/// <summary>
	/// AHS: every parameter value that waits is due with the next block, in the order they came. For a plug-in that is not run in
	/// real time: its sample clock stands, so the moment a value came says nothing about the block it belongs in. Call on the thread
	/// that calls <see cref="Process" />.
	/// </summary>
	public void HurryValues()
	{
		DrainLiveParamChangesIntoPending();
		for (int i = 0; i < _pendingLiveParamChanges.Count; i++)
		{
			var (_, id, value) = _pendingLiveParamChanges[i];
			_pendingLiveParamChanges[i] = (_samplePosition, id, value);
		}
	}

	/// <summary>True if at least one pending live param change targets the current block.</summary>
	private bool HasPendingParamChangesInBlock(long blockEnd)
	{
		if (_pendingLiveParamChanges.Count > 0)
		{
			return _pendingLiveParamChanges[0].TargetSample < blockEnd;
		}
		return false;
	}

	/// <summary>Adds every pending live param change whose target falls in the current block to
	/// the host-side IParameterChanges with the right sample offset, and removes those entries.</summary>
	private void DispatchPendingParamChanges(long blockEnd, int numSamples)
	{
		int num = 0;
		for (int i = 0; i < _pendingLiveParamChanges.Count; i++)
		{
			(long, uint, double) tuple = _pendingLiveParamChanges[i];
			if (tuple.Item1 >= blockEnd)
			{
				break;
			}
			int sampleOffset = (int)Math.Clamp(tuple.Item1 - _samplePosition, 0L, numSamples - 1);
			_inputChanges.AcquireQueue(tuple.Item2).Append(sampleOffset, tuple.Item3);
			ForgetReported(tuple.Item2);
			num++;
		}
		if (num > 0)
		{
			_pendingLiveParamChanges.RemoveRange(0, num);
		}
	}

	private void BuildMidiControllerMap()
	{
		if (_midiMappingPtr == IntPtr.Zero)
		{
			return;
		}
		IMidiMapping midiMapping = null;
		try
		{
			midiMapping = (IMidiMapping)Vst3ComWrappers.Instance.GetOrCreateObjectForComInstance(_midiMappingPtr, CreateObjectFlags.UniqueInstance);
			for (short num = 0; num <= 129; num++)
			{
				if (midiMapping.GetMidiControllerAssignment(0, 0, num, out var id) == 0)
				{
					_midiCcToParam[num] = id;
				}
			}
		}
		catch
		{
		}
		finally
		{
			if (midiMapping != null)
			{
				((ComObject)(object)midiMapping).FinalRelease();
			}
			Marshal.Release(_midiMappingPtr);
			_midiMappingPtr = IntPtr.Zero;
		}
	}

	private unsafe void BuildUnitModel()
	{
		if (_unitInfoPtr == IntPtr.Zero)
		{
			return;
		}
		IUnitInfo unitInfo = null;
		try
		{
			unitInfo = (IUnitInfo)Vst3ComWrappers.Instance.GetOrCreateObjectForComInstance(_unitInfoPtr, CreateObjectFlags.UniqueInstance);
			int programListCount = unitInfo.GetProgramListCount();
			if (programListCount > 0)
			{
				List<Vst3ProgramList> list = new List<Vst3ProgramList>(programListCount);
				for (int i = 0; i < programListCount; i++)
				{
					if (unitInfo.GetProgramListInfo(i, out var info) == 0)
					{
						string name = ReadFixedUtf16(info.Name, 128);
						List<string> programs = ReadProgramNames(unitInfo, info.Id, info.ProgramCount);
						list.Add(new Vst3ProgramList(info.Id, name, programs));
					}
				}
				if (list.Count > 0)
				{
					ProgramLists = list;
				}
			}
			int unitCount = unitInfo.GetUnitCount();
			if (unitCount > 0)
			{
				List<Vst3Unit> list2 = new List<Vst3Unit>(unitCount);
				for (int j = 0; j < unitCount; j++)
				{
					if (unitInfo.GetUnitInfo(j, out var info2) == 0)
					{
						string name2 = ReadFixedUtf16(info2.Name, 128);
						list2.Add(new Vst3Unit(info2.Id, info2.ParentUnitId, name2, info2.ProgramListId));
					}
				}
				if (list2.Count > 0)
				{
					Units = list2;
				}
			}
			ActiveProgramList = ResolveActiveProgramList();
		}
		catch
		{
		}
		finally
		{
			if (unitInfo != null)
			{
				((ComObject)(object)unitInfo).FinalRelease();
			}
			Marshal.Release(_unitInfoPtr);
			_unitInfoPtr = IntPtr.Zero;
		}
	}

	private unsafe static List<string> ReadProgramNames(IUnitInfo unitInfo, int listId, int programCount)
	{
		List<string> list = new List<string>(Math.Max(0, programCount));
		Span<char> span = stackalloc char[128];
		for (int i = 0; i < programCount; i++)
		{
			span.Clear();
			string item = string.Empty;
			fixed (char* name = span)
			{
				if (unitInfo.GetProgramName(listId, i, (nint)name) == 0)
				{
					Span<char> span2 = span;
					int num = span2.IndexOf('\0');
					if (num >= 0)
					{
						span2 = span2.Slice(0, num);
					}
					item = new string(span2);
				}
			}
			list.Add(item);
		}
		return list;
	}

	private Vst3ProgramList? ResolveActiveProgramList()
	{
		if (ProgramLists.Count == 0)
		{
			return null;
		}
		if (_hasProgramChange)
		{
			foreach (Vst3Unit unit in Units)
			{
				if (unit.Id == _programChangeUnitId && unit.ProgramListId != -1)
				{
					Vst3ProgramList vst3ProgramList = FindProgramList(unit.ProgramListId);
					if (vst3ProgramList != null)
					{
						return vst3ProgramList;
					}
				}
			}
		}
		if (ProgramLists.Count != 1)
		{
			return null;
		}
		return ProgramLists[0];
	}

	private Vst3ProgramList? FindProgramList(int id)
	{
		foreach (Vst3ProgramList programList in ProgramLists)
		{
			if (programList.Id == id)
			{
				return programList;
			}
		}
		return null;
	}

	private void ScheduleNote(long sampleTime, EventType type, int channel, int pitch, float velocity)
	{
		EnsureInstrument();
		ArgumentOutOfRangeException.ThrowIfNegative(sampleTime, "sampleTime");
		int noteId = -1;
		if (Options.UniqueNoteIds)
		{
			int key = (channel << 8) | (pitch & 0xFF);
			if (type == EventType.NoteOn)
			{
				noteId = ++_noteIdCounter;
				if (!_openNoteIds.TryGetValue(key, out var open))
				{
					_openNoteIds[key] = open = new Queue<int>();
				}
				open.Enqueue(noteId);
			}
			else if (_openNoteIds.TryGetValue(key, out var open2) && open2.Count > 0)
			{
				noteId = open2.Dequeue();
			}
		}
		_scheduledEvents.Add(new ScheduledEvent(sampleTime, BuildNoteEvent(type, channel, pitch, velocity, noteId), ++_scheduleSequence));
		_scheduleSorted = false;
	}

	private void EnsureInstrument()
	{
		if (!_isInstrument)
		{
			throw new InvalidOperationException("'" + ClassInfo.Name + "' is not an instrument; note input is unavailable.");
		}
	}

	private unsafe Event BuildNoteEvent(EventType type, int channel, int pitch, float velocity, int noteId = -1)
	{
		Event result = new Event
		{
			BusIndex = 0,
			SampleOffset = 0,
			PpqPosition = 0.0,
			Flags = Options.EventFlags,
			Type = (ushort)type
		};
		if (type == EventType.NoteOn)
		{
			NoteOnEvent noteOnEvent = new NoteOnEvent
			{
				Channel = (short)channel,
				Pitch = (short)pitch,
				Tuning = 0f,
				Velocity = velocity,
				Length = 0,
				NoteId = noteId
			};
			*(NoteOnEvent*)result.UnionData = noteOnEvent;
		}
		else
		{
			NoteOffEvent noteOffEvent = new NoteOffEvent
			{
				Channel = (short)channel,
				Pitch = (short)pitch,
				Velocity = velocity,
				NoteId = noteId,
				Tuning = 0f
			};
			*(NoteOffEvent*)result.UnionData = noteOffEvent;
		}
		return result;
	}

	private ProcessContext BuildProcessContext(long sampleTime)
	{
		Vst3MusicalContext? musicalContext = _musicalContext;
		if (musicalContext.HasValue)
		{
			Vst3MusicalContext valueOrDefault = musicalContext.GetValueOrDefault();
			uint num = 142848u;
			if (valueOrDefault.IsPlaying)
			{
				num |= 2;
			}
			// AHS: kCycleActive and kCycleValid.
			bool loops = _cycleEnd > _cycleStart;
			if (loops)
			{
				num |= 4100u;
			}
			return new ProcessContext
			{
				State = num,
				SampleRate = SampleRate,
				ProjectTimeSamples = valueOrDefault.ProjectTimeSamples,
				ContinousTimeSamples = _continuousSamples,
				ProjectTimeMusic = valueOrDefault.ProjectTimeMusic,
				BarPositionMusic = valueOrDefault.BarPositionMusic,
				CycleStartMusic = loops ? _cycleStart : 0.0,
				CycleEndMusic = loops ? _cycleEnd : 0.0,
				Tempo = valueOrDefault.Tempo,
				TimeSigNumerator = valueOrDefault.TimeSigNumerator,
				TimeSigDenominator = valueOrDefault.TimeSigDenominator
			};
		}
		double projectTimeMusic = ((SampleRate > 0) ? ((double)sampleTime / (double)SampleRate * 2.0) : 0.0);
		return new ProcessContext
		{
			State = Options.DefaultContextPlaying ? 140802u : 140800u,
			SampleRate = SampleRate,
			ProjectTimeSamples = sampleTime,
			ContinousTimeSamples = sampleTime,
			ProjectTimeMusic = projectTimeMusic,
			Tempo = 120.0,
			TimeSigNumerator = 4,
			TimeSigDenominator = 4
		};
	}

	/// <summary>
	/// AHS: it was disposed while it was in a block that did not end. Nothing of it was freed, and its file has to stay loaded.
	/// </summary>
	public bool StillRunning { get; private set; }

	/// <inheritdoc />
	public void Dispose()
	{
		if (_closed)
		{
			return;
		}
		Volatile.Write(ref _closed, true);
		LatencyChanged = null;
		RestartRequested = null;
		ControlMoved = null;
		ControlHeld = null;
		// AHS: a block in flight ends first, and none starts while the plug-in is torn down.
		try
		{
			EnterHold();
		}
		catch (TimeoutException)
		{
			// It is still in there, with this instance's memory in hand: nothing is taken from it.
			lock (LeftRunning)
			{
				LeftRunning.Add(this);
			}
			StillRunning = true;
			return;
		}
		try
		{
			DisposeCore();
		}
		finally
		{
			ExitHold();
		}
	}

	/// <summary>AHS: IConnectionPoint::disconnect, with the half it was connected to.</summary>
	private static unsafe void Disconnect(nint from, nint other)
	{
		try
		{
			((delegate* unmanaged[Stdcall]<nint, nint, int>)(*(nint**)from)[4])(from, other);
		}
		catch
		{
		}
	}

	private unsafe void DisposeCore()
	{
		FreeSysExBuffers();
		DrainQueuedSysExBuffers();
		if (_processing && _processor != null)
		{
			_processor.SetProcessing(0);
			_processing = false;
		}
		if (_active && _component != null)
		{
			_component.SetActive(0);
			_active = false;
		}
		// AHS: nobody listens to it any more, and its halves let go of each other, before either of them ends. 3.3.0 left the
		// handler where it was and disconnected both from a null pointer, which a plug-in that compares it with its peer refuses.
		if (_componentHandlerUnknown != IntPtr.Zero && _controller != null)
		{
			try
			{
				_controller.SetComponentHandler(IntPtr.Zero);
			}
			catch
			{
			}
		}
		if (_componentConnected)
		{
			Disconnect(_componentCpPtr, _controllerCpPtr);
			_componentConnected = false;
		}
		if (_controllerConnected)
		{
			Disconnect(_controllerCpPtr, _componentCpPtr);
			_controllerConnected = false;
		}
		if (_componentCpPtr != IntPtr.Zero)
		{
			Marshal.Release(_componentCpPtr);
			_componentCpPtr = IntPtr.Zero;
		}
		if (_controllerCpPtr != IntPtr.Zero)
		{
			Marshal.Release(_controllerCpPtr);
			_controllerCpPtr = IntPtr.Zero;
		}
		if (_controllerInitialized && _controller != null)
		{
			try
			{
				_controller.Terminate();
			}
			catch
			{
			}
			_controllerInitialized = false;
		}
		if (_initialized && _component != null)
		{
			_component.Terminate();
			_initialized = false;
		}
		FreeIfNonNull(ref _inputBus);
		FreeIfNonNull(ref _outputBus);
		FreeIfNonNull(ref _auxSilence);
		FreeIfNonNull(ref _auxSink);
		FreeIfNonNull<nint>(ref _auxInputPtrs);
		FreeIfNonNull<nint>(ref _auxOutputPtrs);
		FreeIfNonNull<nint>(ref _inputChannelPtrs);
		FreeIfNonNull<nint>(ref _outputChannelPtrs);
		FreePerChannelBuffers(ref _inputBuffers, _inputChannels);
		FreePerChannelBuffers(ref _outputBuffers, _outputChannels);
		if (_inputChangesPtr != IntPtr.Zero)
		{
			Marshal.Release(_inputChangesPtr);
			_inputChangesPtr = IntPtr.Zero;
		}
		_inputChanges?.Dispose();
		_inputChanges = null;
		if (_inputEventsPtr != IntPtr.Zero)
		{
			Marshal.Release(_inputEventsPtr);
			_inputEventsPtr = IntPtr.Zero;
		}
		if (_outputEventsPtr != IntPtr.Zero)
		{
			Marshal.Release(_outputEventsPtr);
			_outputEventsPtr = IntPtr.Zero;
		}
		if (_outputChangesPtr != IntPtr.Zero)
		{
			Marshal.Release(_outputChangesPtr);
			_outputChangesPtr = IntPtr.Zero;
		}
		_outputChanges?.Dispose();
		_outputChanges = null;
		_outputEvents = null;
		_inputEvents = null;
		if (_midiMappingPtr != IntPtr.Zero)
		{
			Marshal.Release(_midiMappingPtr);
			_midiMappingPtr = IntPtr.Zero;
		}
		if (_unitInfoPtr != IntPtr.Zero)
		{
			Marshal.Release(_unitInfoPtr);
			_unitInfoPtr = IntPtr.Zero;
		}
		if (_processor != null)
		{
			_processorPtr = IntPtr.Zero;
			_processFunction = null;
			((ComObject)(object)_processor).FinalRelease();
			_processor = null;
		}
		if (_controller != null)
		{
			((ComObject)(object)_controller).FinalRelease();
			_controller = null;
		}
		if (_component != null)
		{
			((ComObject)(object)_component).FinalRelease();
			_component = null;
		}
		if (_componentHandlerUnknown != IntPtr.Zero)
		{
			Marshal.Release(_componentHandlerUnknown);
			_componentHandlerUnknown = IntPtr.Zero;
		}
		if (_hostUnknown != IntPtr.Zero)
		{
			Marshal.Release(_hostUnknown);
			_hostUnknown = IntPtr.Zero;
		}
		_hostApp = null;
	}

	private unsafe static void FreeIfNonNull<T>(ref T* p) where T : unmanaged
	{
		if (p != null)
		{
			NativeMemory.Free(p);
			p = null;
		}
	}

	private unsafe static void FreePerChannelBuffers(ref float** buffers, int channelCount)
	{
		if (buffers == null)
		{
			return;
		}
		for (int i = 0; i < channelCount; i++)
		{
			if (buffers[i] != null)
			{
				NativeMemory.Free(buffers[i]);
				buffers[i] = null;
			}
		}
		NativeMemory.Free(buffers);
		buffers = null;
	}
}
