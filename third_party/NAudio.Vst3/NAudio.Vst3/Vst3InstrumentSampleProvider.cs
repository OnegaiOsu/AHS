using System;
using NAudio.Wave;

namespace NAudio.Vst3;

/// <summary>
/// Exposes a VST 3® <b>instrument</b> (VSTi) as a continuous <see cref="T:NAudio.Wave.ISampleProvider" />: each
/// <see cref="M:NAudio.Vst3.Vst3InstrumentSampleProvider.Read(System.Span{System.Single})" /> pulls the synth's output by driving <see cref="M:NAudio.Vst3.Vst3Plugin.Process(System.ReadOnlySpan{System.Single},System.Span{System.Single},System.Int32)" />, with
/// notes supplied out-of-band via <see cref="M:NAudio.Vst3.Vst3Plugin.SendNoteOn(System.Int32,System.Single,System.Int32,System.Int64)" /> / <c>SendNoteOff</c> (e.g.
/// from a live MIDI input). Unlike <see cref="T:NAudio.Vst3.Vst3EffectSampleProvider" />, this source never ends —
/// it keeps producing audio (silence when no notes are sounding), which is what a realtime output
/// such as <c>WasapiPlayer</c> expects.
/// </summary>
/// <remarks>
/// <para>
/// Most instruments take no audio input; this provider feeds their (often present but ignored)
/// input bus silence. Instruments that genuinely consume audio — vocoders, or synths that mix an
/// incoming signal with their own output — can be driven by passing an <c>audioInput</c>
/// source to the constructor, whose format must match the plug-in's negotiated input.
/// </para>
/// <para>
/// All <see cref="M:NAudio.Vst3.Vst3InstrumentSampleProvider.Read(System.Span{System.Single})" /> calls happen on the audio render thread. Notes may be sent from any
/// thread — <see cref="T:NAudio.Vst3.Vst3Plugin" /> marshals them across via a lock-free queue.
/// </para>
/// </remarks>
public sealed class Vst3InstrumentSampleProvider : ISampleProvider
{
	private readonly Vst3Plugin _plugin;

	private readonly ISampleProvider? _audioInput;

	private readonly int _outputChannels;

	private readonly int _inputChannels;

	private readonly int _maxBlockSize;

	private readonly float[] _inputBlock;

	private readonly float[] _outputBlock;

	/// <inheritdoc />
	public WaveFormat WaveFormat { get; }

	/// <summary>
	/// Wraps an instrument plug-in as a continuous sample source.
	/// </summary>
	/// <param name="plugin">An instrument plug-in (see <see cref="P:NAudio.Vst3.Vst3Plugin.IsInstrument" />).</param>
	/// <param name="audioInput">
	/// Optional audio fed to the instrument's input bus (for vocoders / audio-consuming synths). When
	/// <c>null</c> the input bus, if present, receives silence. Must match the plug-in's negotiated
	/// input channel count and sample rate.
	/// </param>
	public Vst3InstrumentSampleProvider(Vst3Plugin plugin, ISampleProvider? audioInput = null)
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
		if (audioInput != null)
		{
			if (_inputChannels == 0)
			{
				throw new ArgumentException("Instrument has no audio input bus; cannot route an audio input to it.", "audioInput");
			}
			if (audioInput.WaveFormat.Channels != _inputChannels || audioInput.WaveFormat.SampleRate != plugin.SampleRate)
			{
				throw new ArgumentException($"Audio input must be {_inputChannels}ch @ {plugin.SampleRate} Hz to match the instrument.", "audioInput");
			}
			_audioInput = audioInput;
		}
	}

	/// <inheritdoc />
	/// <remarks>
	/// <paramref name="buffer" />'s length must be a whole number of frames (a multiple of
	/// <see cref="P:NAudio.Vst3.Vst3InstrumentSampleProvider.WaveFormat" />'s channel count). A non-frame-aligned length silently drops the
	/// trailing partial frame.
	/// </remarks>
	public int Read(Span<float> buffer)
	{
		int length = buffer.Length;
		int i;
		int num4;
		for (i = 0; i < length; i += num4)
		{
			int num = Math.Min(_maxBlockSize, (length - i) / _outputChannels);
			if (num == 0)
			{
				break;
			}
			ReadOnlySpan<float> interleavedInput;
			if (_inputChannels > 0)
			{
				int num2 = num * _inputChannels;
				if (_audioInput != null)
				{
					int num3 = _audioInput.Read(_inputBlock.AsSpan(0, num2));
					if (num3 < num2)
					{
						Array.Clear(_inputBlock, num3, num2 - num3);
					}
				}
				else
				{
					Array.Clear(_inputBlock, 0, num2);
				}
				interleavedInput = _inputBlock.AsSpan(0, num2);
			}
			else
			{
				interleavedInput = ReadOnlySpan<float>.Empty;
			}
			num4 = num * _outputChannels;
			Span<float> interleavedOutput = _outputBlock.AsSpan(0, num4);
			interleavedOutput.Clear();
			_plugin.Process(interleavedInput, interleavedOutput, num);
			interleavedOutput.CopyTo(buffer.Slice(i, num4));
		}
		return i;
	}
}
