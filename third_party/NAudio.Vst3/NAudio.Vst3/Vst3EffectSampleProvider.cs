using System;
using NAudio.Wave;

namespace NAudio.Vst3;

/// <summary>
/// Wraps a <see cref="T:NAudio.Vst3.Vst3Plugin" /> as an <see cref="T:NAudio.Wave.ISampleProvider" /> — pulls samples from a
/// source provider, feeds them through the plug-in, and returns the processed output to the
/// caller. By default also <i>renders the plug-in's tail</i> past source EOF, so reverbs, delays
/// and other effects with a release tail produce a full, untruncated render without the caller
/// having to know the tail length in advance.
/// </summary>
/// <remarks>
/// <para>
/// Block-size handling: callers may request any number of samples; the wrapper pulls from the
/// source in chunks no larger than <see cref="P:NAudio.Vst3.Vst3Plugin.MaxBlockSize" />, processes each chunk,
/// and writes it to the caller's buffer.
/// </para>
/// <para>
/// Tail rendering (<see cref="P:NAudio.Vst3.Vst3EffectSampleProvider.RenderTail" />, default <c>true</c>) takes over after the source
/// returns 0: the wrapper keeps feeding zero-input blocks to the plug-in and watches the output's
/// RMS. After <see cref="P:NAudio.Vst3.Vst3EffectSampleProvider.TailSilenceBlocks" /> consecutive blocks whose RMS is below
/// <see cref="P:NAudio.Vst3.Vst3EffectSampleProvider.TailSilenceThresholdDb" /> the wrapper declares the tail drained and returns 0.
/// <see cref="P:NAudio.Vst3.Vst3EffectSampleProvider.MaxTailDuration" /> caps the wait for plug-ins that never settle (granular freeze,
/// infinite feedback, etc.). Set <see cref="P:NAudio.Vst3.Vst3EffectSampleProvider.RenderTail" /> to <c>false</c> to recover the old
/// source-bound behaviour — useful when building a chain where downstream handles the tail.
/// </para>
/// <para>
/// Channel and sample-rate handling: the source must match the plug-in's negotiated
/// <see cref="P:NAudio.Vst3.Vst3Plugin.InputChannelCount" /> and <see cref="P:NAudio.Vst3.Vst3Plugin.SampleRate" />. Output is
/// at the plug-in's <see cref="P:NAudio.Vst3.Vst3Plugin.OutputChannelCount" /> (often the same as input, but
/// mono→stereo plug-ins do change channel count).
/// </para>
/// </remarks>
public sealed class Vst3EffectSampleProvider : ISampleProvider
{
	private readonly ISampleProvider _source;

	private readonly Vst3Plugin _plugin;

	private readonly float[] _scratchInput;

	private bool _sourceExhausted;

	private bool _tailDrained;

	private long _tailFramesEmitted;

	private int _consecutiveSilentBlocks;

	private int _framesToSkip = -1;

	private float[]? _skipScratch;

	/// <inheritdoc />
	public WaveFormat WaveFormat { get; }

	/// <summary>
	/// When <c>true</c> (the default), after the source returns 0 the wrapper keeps feeding the
	/// plug-in zero-input blocks until its output settles to silence, so reverb / delay tails are
	/// rendered in full. When <c>false</c>, the wrapper stops as soon as the source ends — the
	/// classic source-bound behaviour, suitable when the wrapper is one stage of a longer chain
	/// or when the caller is feeding an infinite (live) source.
	/// </summary>
	public bool RenderTail { get; init; } = true;

	/// <summary>
	/// Safety cap on the tail-rendering phase. Plug-ins that report <c>kInfiniteTail</c> or that
	/// genuinely never settle (granular freeze, infinite-feedback delay) hit this limit instead
	/// of hanging the render. Default: 30 seconds.
	/// </summary>
	public TimeSpan MaxTailDuration { get; init; } = TimeSpan.FromSeconds(30L);

	/// <summary>
	/// Per-block output RMS threshold (in dBFS) for declaring a block "silent". A block whose RMS
	/// is below this value counts toward the consecutive-silent-blocks gate. Default −80 dBFS —
	/// well below any practical hearing threshold for typical playback levels.
	/// </summary>
	public double TailSilenceThresholdDb { get; init; } = -80.0;

	/// <summary>
	/// Number of consecutive silent output blocks required before the tail is considered drained.
	/// Default 4 — enough to avoid stopping on a momentary dip without significantly extending
	/// the render. Each block is up to <see cref="P:NAudio.Vst3.Vst3Plugin.MaxBlockSize" /> samples.
	/// </summary>
	public int TailSilenceBlocks { get; init; } = 4;

	/// <summary>
	/// When <c>true</c> (the default), the plug-in's processing latency
	/// (<see cref="P:NAudio.Vst3.Vst3Plugin.LatencySamples" />) is compensated by discarding that many output frames
	/// from the front of the render, so the output is sample-aligned with the input. A no-op for the
	/// common zero-latency case. The dropped leading frames are the plug-in's pre-roll; the matching
	/// real samples at the end emerge during tail rendering (so keep <see cref="P:NAudio.Vst3.Vst3EffectSampleProvider.RenderTail" /> on for a
	/// full aligned render). Latency is snapshotted on the first <see cref="M:NAudio.Vst3.Vst3EffectSampleProvider.Read(System.Span{System.Single})" /> and is <b>not</b>
	/// re-applied if the plug-in changes its latency at runtime (e.g. a linear-phase toggle that raises
	/// <see cref="E:NAudio.Vst3.Vst3Plugin.LatencyChanged" />): a later change leaves a fixed alignment offset for the
	/// rest of the stream. Fine for an offline render; for live use, rebuild the chain to re-align.
	/// </summary>
	public bool CompensateLatency { get; init; } = true;

	/// <summary>
	/// Wires <paramref name="source" /> through <paramref name="plugin" />. The source's
	/// <see cref="P:NAudio.Vst3.Vst3EffectSampleProvider.WaveFormat" /> must match the plug-in's input channel count and sample rate.
	/// </summary>
	public Vst3EffectSampleProvider(ISampleProvider source, Vst3Plugin plugin)
	{
		ArgumentNullException.ThrowIfNull(source, "source");
		ArgumentNullException.ThrowIfNull(plugin, "plugin");
		if (source.WaveFormat.Channels != plugin.InputChannelCount)
		{
			throw new ArgumentException($"Source must be {plugin.InputChannelCount} channels; got {source.WaveFormat.Channels}.", "source");
		}
		if (source.WaveFormat.SampleRate != plugin.SampleRate)
		{
			throw new ArgumentException($"Source sample rate must match plug-in ({plugin.SampleRate} Hz); got {source.WaveFormat.SampleRate} Hz.", "source");
		}
		_source = source;
		_plugin = plugin;
		WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(plugin.SampleRate, plugin.OutputChannelCount);
		_scratchInput = new float[plugin.MaxBlockSize * Math.Max(1, plugin.InputChannelCount)];
	}

	/// <inheritdoc />
	/// <remarks>
	/// <paramref name="buffer" />'s length must be a whole number of frames (a multiple of
	/// <see cref="P:NAudio.Vst3.Vst3EffectSampleProvider.WaveFormat" />'s channel count). A non-frame-aligned length silently drops the
	/// trailing partial frame.
	/// </remarks>
	public int Read(Span<float> buffer)
	{
		if (_framesToSkip < 0)
		{
			_framesToSkip = (int)(CompensateLatency ? _plugin.LatencySamples : 0);
		}
		if (_framesToSkip > 0)
		{
			SkipLatencyFrames();
		}
		return ReadCore(buffer);
	}

	private void SkipLatencyFrames()
	{
		int outputChannelCount = _plugin.OutputChannelCount;
		if (_skipScratch == null)
		{
			_skipScratch = new float[_plugin.MaxBlockSize * outputChannelCount];
		}
		while (_framesToSkip > 0)
		{
			int num = Math.Min(_framesToSkip, _plugin.MaxBlockSize);
			int num2 = ReadCore(_skipScratch.AsSpan(0, num * outputChannelCount));
			if (num2 == 0)
			{
				_framesToSkip = 0;
				break;
			}
			_framesToSkip -= num2 / outputChannelCount;
		}
	}

	private int ReadCore(Span<float> buffer)
	{
		if (!_sourceExhausted)
		{
			int num = ReadFromSource(buffer);
			if (num > 0)
			{
				return num;
			}
		}
		if (RenderTail && !_tailDrained)
		{
			return ReadTailUntilSilent(buffer);
		}
		return 0;
	}

	private int ReadFromSource(Span<float> buffer)
	{
		int maxBlockSize = _plugin.MaxBlockSize;
		int inputChannelCount = _plugin.InputChannelCount;
		int outputChannelCount = _plugin.OutputChannelCount;
		int num = buffer.Length / outputChannelCount;
		int num2 = 0;
		while (num2 < num)
		{
			int num3 = Math.Min(num - num2, maxBlockSize);
			int length = num3 * inputChannelCount;
			int num4 = _source.Read(_scratchInput.AsSpan(0, length));
			if (num4 == 0)
			{
				_sourceExhausted = true;
				break;
			}
			int num5 = num4 / inputChannelCount;
			Span<float> interleavedOutput = buffer.Slice(num2 * outputChannelCount, num5 * outputChannelCount);
			_plugin.Process(_scratchInput.AsSpan(0, num5 * inputChannelCount), interleavedOutput, num5);
			num2 += num5;
			if (num5 < num3)
			{
				_sourceExhausted = true;
				break;
			}
		}
		return num2 * outputChannelCount;
	}

	private int ReadTailUntilSilent(Span<float> buffer)
	{
		int maxBlockSize = _plugin.MaxBlockSize;
		int inputChannelCount = _plugin.InputChannelCount;
		int outputChannelCount = _plugin.OutputChannelCount;
		int num = buffer.Length / outputChannelCount;
		double num2 = Math.Pow(10.0, TailSilenceThresholdDb / 20.0);
		double thresholdSquared = num2 * num2;
		long num3 = (long)(MaxTailDuration.TotalSeconds * (double)_plugin.SampleRate);
		int num4 = 0;
		while (num4 < num)
		{
			int num5 = Math.Min(num - num4, maxBlockSize);
			int num6 = num5 * inputChannelCount;
			if (num6 > 0)
			{
				Array.Clear(_scratchInput, 0, num6);
			}
			Span<float> span = buffer.Slice(num4 * outputChannelCount, num5 * outputChannelCount);
			_plugin.Process(_scratchInput.AsSpan(0, num6), span, num5);
			num4 += num5;
			_tailFramesEmitted += num5;
			if (BlockBelowSilenceThreshold(span, thresholdSquared))
			{
				_consecutiveSilentBlocks++;
			}
			else
			{
				_consecutiveSilentBlocks = 0;
			}
			if (_consecutiveSilentBlocks >= TailSilenceBlocks || _tailFramesEmitted >= num3)
			{
				_tailDrained = true;
				break;
			}
		}
		return num4 * outputChannelCount;
	}

	private static bool BlockBelowSilenceThreshold(ReadOnlySpan<float> block, double thresholdSquared)
	{
		if (block.IsEmpty)
		{
			return true;
		}
		double num = 0.0;
		for (int i = 0; i < block.Length; i++)
		{
			double num2 = block[i];
			num += num2 * num2;
		}
		return num / (double)block.Length < thresholdSquared;
	}
}
