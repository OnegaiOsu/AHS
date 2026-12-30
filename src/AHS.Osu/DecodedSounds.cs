using System.Collections.Concurrent;
using HSAssist.Core.Audio;

namespace HSAssist.Osu;

/// <summary>
/// The sounds one export reads: decoded once, not once for every file they are in. Those used last are kept, up to so many bytes. What
/// it returns is shared: read it, never change it.
/// </summary>
internal sealed class DecodedSounds(long most = 256L << 20)
{
    private sealed class Sound(string path)
    {
        public string Path { get; } = path;
        public Lazy<AudioBuffer> Audio { get; } = new(() => AudioFile.Read(path));
        public long Bytes { get; set; }
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, LinkedListNode<Sound>> _kept = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<Sound> _used = new();
    private readonly ConcurrentDictionary<string, double> _peaks = new(StringComparer.OrdinalIgnoreCase);
    private long _bytes;

    /// <summary>How often a file was decoded, and what is kept now (the checks).</summary>
    internal (int Decoded, long Bytes) Work => (_decoded, _bytes);
    private int _decoded;

    public AudioBuffer Read(string path)
    {
        LinkedListNode<Sound>? node;
        lock (_gate)
        {
            if (_kept.TryGetValue(path, out node)) _used.Remove(node);
            else (_kept[path], _decoded) = (node = new(new Sound(path)), _decoded + 1);
            _used.AddFirst(node);
        }
        AudioBuffer audio;
        // Two that ask at once wait for the one decoding.
        try { audio = node.Value.Audio.Value; }
        catch { lock (_gate) Drop(node); throw; }
        lock (_gate)
        {
            if (node.List is null || node.Value.Bytes > 0) return audio;
            _bytes += node.Value.Bytes = Math.Max(1, (long)audio.Length * audio.ChannelCount * sizeof(float));
            while (_bytes > most && _used.Last is { } oldest && oldest != node) Drop(oldest);
        }
        return audio;
    }

    /// <summary>Its loudest sample (amplitude).</summary>
    public double PeakOf(string path) => _peaks.TryGetValue(path, out double known) ? known : _peaks[path] = PeakOf(Read(path));

    public static double PeakOf(AudioBuffer audio)
    {
        float peak = 0;
        foreach (float[] channel in audio.Channels)
            foreach (float x in channel) peak = Math.Max(peak, Math.Abs(x));
        return peak;
    }

    private void Drop(LinkedListNode<Sound> node)
    {
        if (node.List is null) return;
        _used.Remove(node);
        _kept.Remove(node.Value.Path);
        _bytes -= node.Value.Bytes;
    }
}
