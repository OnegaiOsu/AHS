using System;
using NAudio.Midi;
using NAudio.Sequencing;
using NAudio.Wave;

namespace NAudio.Vst3;

/// <summary>
/// Adapts a hosted VST 3® <b>instrument</b> (VSTi) to NAudio's <see cref="T:NAudio.Midi.IMidiInstrument" /> seam, so it
/// plugs into the shared MIDI playback hosts in <c>NAudio.Midi</c> — <see cref="T:NAudio.Midi.SequencedMidiPlayer" />
/// (timeline / <c>.mid</c>-file playback), <see cref="T:NAudio.Midi.OfflineMidiRenderer" /> (faster-than-real-time
/// render to WAV) and <see cref="T:NAudio.Midi.LiveMidiInstrument" /> (live input from another thread) — exactly as the
/// <c>NAudio.Sampler</c> engine does. Feed it a <see cref="T:NAudio.Midi.MidiFileSequence" /> through one of those hosts
/// and a VSTi renders or plays the file with sample-accurate event timing.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="T:NAudio.Midi.IMidiInstrument" /> is a <em>segment-render</em> contract: <see cref="M:NAudio.Vst3.Vst3MidiInstrument.ProcessMidiEvent(NAudio.Midi.MidiEvent)" />
/// applies an event, then the next <see cref="M:NAudio.Vst3.Vst3MidiInstrument.Read(System.Span{System.Single})" /> renders forward with it in effect. A host such as
/// <see cref="T:NAudio.Midi.SequencedMidiPlayer" /> splits each audio block at event boundaries, so every dispatched
/// event belongs at the start of the following (sub-)block. This adapter therefore translates each MIDI
/// event onto <see cref="T:NAudio.Vst3.Vst3Plugin" />'s offset-0 immediate-event path (<see cref="M:NAudio.Vst3.Vst3Plugin.EnqueueNoteOn(System.Int32,System.Single,System.Int32)" />
/// et al.) rather than the wall-clock <c>Send*</c> path, which keeps timing correct under offline
/// rendering where there is no real-time clock.
/// </para>
/// <para>
/// Single-threaded, like the rest of <see cref="T:NAudio.Midi.IMidiInstrument" />: call <see cref="M:NAudio.Vst3.Vst3MidiInstrument.ProcessMidiEvent(NAudio.Midi.MidiEvent)" />
/// and <see cref="M:NAudio.Vst3.Vst3MidiInstrument.Read(System.Span{System.Single})" /> from the same thread. Calling <see cref="M:NAudio.Vst3.Vst3MidiInstrument.ProcessMidiEvent(NAudio.Midi.MidiEvent)" /> directly from
/// another thread is not merely unsynchronised — an event racing <see cref="M:NAudio.Vst3.Vst3MidiInstrument.AllSoundOff" /> can leave a
/// note stuck on. To drive a VSTi from live MIDI input arriving on another thread, wrap this in a
/// <see cref="T:NAudio.Midi.LiveMidiInstrument" />, which marshals events onto the render thread for you.
/// </para>
/// <para>
/// Instruments take no audio input, so the plug-in's input bus (if present) receives silence. Vocoders
/// and other audio-consuming synths aren't covered here — use <see cref="T:NAudio.Vst3.Vst3InstrumentSampleProvider" />
/// for that.
/// </para>
/// <para>
/// Pass a tempo map (and optionally a <see cref="T:NAudio.Sequencing.TimeSignatureMap" /> and the driving
/// <see cref="T:NAudio.Sequencing.Transport" />) to feed the plug-in a populated <c>ProcessContext</c> — tempo, time
/// signature, musical position and playing state — so tempo-following plug-ins (arpeggiators, synced
/// delays) lock to the timeline. With a <see cref="T:NAudio.Sequencing.Transport" /> the playhead and playing state come from
/// it (so seek / stop / loop are handled for free); without one the adapter counts rendered frames
/// itself (the right model for a monotonic offline render via <see cref="T:NAudio.Midi.OfflineMidiRenderer" />). Omit
/// the tempo map entirely (the single-argument constructor) and the plug-in free-runs — the right choice
/// for live keyboard input with no timeline.
/// </para>
/// <para>
/// When you supply a <see cref="T:NAudio.Sequencing.Transport" />, this adapter only <em>reads</em> its position; it does not
/// move it. Whatever drives playback must advance the transport by the number of frames each
/// <see cref="M:NAudio.Vst3.Vst3MidiInstrument.Read(System.Span{System.Single})" /> consumes (e.g. a host such as <see cref="T:NAudio.Midi.SequencedMidiPlayer" /> does this), or the
/// playhead — and the <c>ProcessContext</c> position it feeds the plug-in — never progresses.
/// </para>
/// </remarks>
public sealed class Vst3MidiInstrument : IMidiInstrument, ISampleProvider
{
	private readonly Vst3Plugin _plugin;

	private readonly int _outputChannels;

	private readonly int _inputChannels;

	private readonly int _maxBlockSize;

	private readonly float[] _inputBlock;

	private readonly float[] _outputBlock;

	private readonly ITempoMap? _tempoMap;

	private readonly TimeSignatureMap? _timeSignatureMap;

	private readonly Transport? _transport;

	private long _selfFrames;

	/// <summary>The wrapped plug-in.</summary>
	public Vst3Plugin Plugin => _plugin;

	/// <inheritdoc />
	public WaveFormat WaveFormat { get; }

	/// <summary>Wraps an instrument plug-in as an <see cref="T:NAudio.Midi.IMidiInstrument" /> with no musical context
	/// (the plug-in free-runs) — the right choice for live keyboard input.</summary>
	/// <param name="plugin">An instrument plug-in (see <see cref="P:NAudio.Vst3.Vst3Plugin.IsInstrument" />).</param>
	/// <exception cref="T:System.ArgumentException">The plug-in is not an instrument.</exception>
	public Vst3MidiInstrument(Vst3Plugin plugin)
		: this(plugin, null)
	{
	}

	/// <summary>
	/// Wraps an instrument plug-in as an <see cref="T:NAudio.Midi.IMidiInstrument" /> that feeds it a populated
	/// <c>ProcessContext</c> built from the sequencer timing types.
	/// </summary>
	/// <param name="plugin">An instrument plug-in (see <see cref="P:NAudio.Vst3.Vst3Plugin.IsInstrument" />).</param>
	/// <param name="tempoMap">Drives tempo and musical position. When <c>null</c> the plug-in free-runs.</param>
	/// <param name="timeSignatureMap">Optional; drives the time signature and bar position. Defaults to 4/4.</param>
	/// <param name="transport">
	/// Optional; when supplied, the playhead and playing state are read from it each block (so seek / stop /
	/// loop are honoured). When <c>null</c> the adapter counts rendered frames itself and is always playing —
	/// the correct model for a monotonic offline render.
	/// </param>
	/// <exception cref="T:System.ArgumentException">The plug-in is not an instrument.</exception>
	public Vst3MidiInstrument(Vst3Plugin plugin, ITempoMap? tempoMap, TimeSignatureMap? timeSignatureMap = null, Transport? transport = null)
	{
		ArgumentNullException.ThrowIfNull(plugin, "plugin");
		if (!plugin.IsInstrument)
		{
			throw new ArgumentException("Plug-in is not an instrument (no event input bus).", "plugin");
		}
		_plugin = plugin;
		_outputChannels = plugin.OutputChannelCount;
		_inputChannels = plugin.InputChannelCount;
		_maxBlockSize = plugin.MaxBlockSize;
		WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(plugin.SampleRate, _outputChannels);
		_outputBlock = new float[_maxBlockSize * _outputChannels];
		_inputBlock = new float[_maxBlockSize * Math.Max(1, _inputChannels)];
		_tempoMap = tempoMap ?? ((transport != null) ? transport.TempoMap : null);
		_timeSignatureMap = timeSignatureMap;
		_transport = transport;
	}

	/// <inheritdoc />
	public void ProcessMidiEvent(MidiEvent midiEvent)
	{
		//IL_0020: Unknown result type (might be due to invalid IL or missing references)
		//IL_0026: Expected Obj, but got Unknown
		//IL_00a6: Unknown result type (might be due to invalid IL or missing references)
		//IL_00ab: Unknown result type (might be due to invalid IL or missing references)
		//IL_00ad: Unknown result type (might be due to invalid IL or missing references)
		//IL_00b4: Invalid comparison between Unknown and I4
		//IL_00b6: Unknown result type (might be due to invalid IL or missing references)
		//IL_00bd: Invalid comparison between Unknown and I4
		//IL_00f4: Unknown result type (might be due to invalid IL or missing references)
		//IL_010f: Expected I4, but got Unknown
		NoteOnEvent val = (NoteOnEvent)(object)((midiEvent is NoteOnEvent) ? midiEvent : null);
		NoteEvent val2;
		if (val == null)
		{
			val2 = (NoteEvent)(object)((midiEvent is NoteEvent) ? midiEvent : null);
			if (val2 == null)
			{
				ControlChangeEvent val3 = (ControlChangeEvent)(object)((midiEvent is ControlChangeEvent) ? midiEvent : null);
				if (val3 == null)
				{
					PitchWheelChangeEvent val4 = (PitchWheelChangeEvent)(object)((midiEvent is PitchWheelChangeEvent) ? midiEvent : null);
					if (val4 == null)
					{
						ChannelAfterTouchEvent val5 = (ChannelAfterTouchEvent)(object)((midiEvent is ChannelAfterTouchEvent) ? midiEvent : null);
						if (val5 == null)
						{
							PatchChangeEvent val6 = (PatchChangeEvent)(object)((midiEvent is PatchChangeEvent) ? midiEvent : null);
							if (val6 == null)
							{
								SysexEvent val7 = (SysexEvent)(object)((midiEvent is SysexEvent) ? midiEvent : null);
								if (val7 != null)
								{
									_plugin.EnqueueSysEx(FrameSysEx(val7));
								}
							}
							else
							{
								_plugin.EnqueueProgramChange(val6.Patch);
							}
						}
						else
						{
							_plugin.EnqueueChannelPressure((double)val5.AfterTouchPressure / 127.0);
						}
					}
					else
					{
						_plugin.EnqueuePitchBend((double)val4.Pitch / 16383.0);
					}
				}
				else
				{
					_plugin.EnqueueControlChange((int)val3.Controller, (double)val3.ControllerValue / 127.0);
				}
				return;
			}
		}
		else
		{
			if (((NoteEvent)val).Velocity > 0)
			{
				_plugin.EnqueueNoteOn(((NoteEvent)val).NoteNumber, (float)((NoteEvent)val).Velocity / 127f, ((MidiEvent)val).Channel - 1);
				return;
			}
			val2 = (NoteEvent)midiEvent;
		}
		MidiCommandCode commandCode = ((MidiEvent)val2).CommandCode;
		if (((int)commandCode == 128 || (int)commandCode == 144) ? true : false)
		{
			_plugin.EnqueueNoteOff(val2.NoteNumber, 0f, ((MidiEvent)val2).Channel - 1);
		}
	}

	private static byte[] FrameSysEx(SysexEvent sysex)
	{
		byte[] data = sysex.Data;
		byte[] array = new byte[data.Length + 2];
		array[0] = 240;
		data.CopyTo(array, 1);
		array[^1] = 247;
		return array;
	}

	/// <inheritdoc />
	public void AllSoundOff()
	{
		_plugin.AllNotesOff();
	}

	/// <inheritdoc />
	/// <remarks>
	/// <paramref name="buffer" />'s length must be a whole number of frames (a multiple of
	/// <see cref="P:NAudio.Vst3.Vst3MidiInstrument.WaveFormat" />'s channel count). A non-frame-aligned length silently drops the
	/// trailing partial frame, which — because an instrument is a never-ending source — can make a
	/// caller that treats a short read as end-of-stream stop early.
	/// </remarks>
	public int Read(Span<float> buffer)
	{
		int length = buffer.Length;
		int i = 0;
		bool flag = _tempoMap != null;
		int num2;
		for (; i < length; i += num2)
		{
			int num = Math.Min(_maxBlockSize, (length - i) / _outputChannels);
			if (num == 0)
			{
				break;
			}
			if (flag)
			{
				Transport? transport = _transport;
				long frame = ((transport != null) ? transport.CurrentFrames : _selfFrames);
				Transport? transport2 = _transport;
				bool flag2 = transport2 == null || transport2.IsPlaying;
				_plugin.SetMusicalContext(BuildContext(frame, flag2));
				if ((_transport == null) & flag2)
				{
					_selfFrames += num;
				}
			}
			ReadOnlySpan<float> interleavedInput;
			if (_inputChannels > 0)
			{
				int length2 = num * _inputChannels;
				Array.Clear(_inputBlock, 0, length2);
				interleavedInput = _inputBlock.AsSpan(0, length2);
			}
			else
			{
				interleavedInput = ReadOnlySpan<float>.Empty;
			}
			num2 = num * _outputChannels;
			Span<float> interleavedOutput = _outputBlock.AsSpan(0, num2);
			interleavedOutput.Clear();
			_plugin.Process(interleavedInput, interleavedOutput, num);
			interleavedOutput.CopyTo(buffer.Slice(i, num2));
		}
		return i;
	}

	private Vst3MusicalContext BuildContext(long frame, bool playing)
	{
		//IL_0041: Unknown result type (might be due to invalid IL or missing references)
		//IL_0046: Unknown result type (might be due to invalid IL or missing references)
		//IL_0061: Unknown result type (might be due to invalid IL or missing references)
		//IL_0066: Unknown result type (might be due to invalid IL or missing references)
		//IL_0077: Unknown result type (might be due to invalid IL or missing references)
		ITempoMap? tempoMap = _tempoMap;
		double num = (double)frame / (double)WaveFormat.SampleRate;
		long num2 = tempoMap.TicksFromSeconds(num);
		double tempo = tempoMap.BpmAtTicks(num2);
		double projectTimeMusic = (double)num2 / 960.0;
		int timeSigNumerator;
		int timeSigDenominator;
		long num3;
		if (_timeSignatureMap != null)
		{
			TimeSignature val = _timeSignatureMap.SignatureAt(num2);
			timeSigNumerator = val.Numerator;
			timeSigDenominator = val.Denominator;
			BarBeatTick val2 = _timeSignatureMap.FromTicks(num2);
			num3 = _timeSignatureMap.ToTicks(new BarBeatTick(val2.Bar, 1, 0));
		}
		else
		{
			timeSigNumerator = 4;
			timeSigDenominator = 4;
			long num4 = 3840L;
			num3 = num2 / num4 * num4;
		}
		return new Vst3MusicalContext(playing, frame, projectTimeMusic, (double)num3 / 960.0, tempo, timeSigNumerator, timeSigDenominator);
	}
}
