using System.Buffers.Binary;

namespace HSAssist.Plugins;

/// <summary>
/// Whether two saved states of a plug-in are the same settings. Serum 2 writes some numbers back with another last digit each
/// time it saves (3.257135283448707, then ...706), and where its chorus's LFO happens to stand: with a window only opened, its
/// state was a new one, and an export rendered all the track's notes again.
/// </summary>
public static class PluginState
{
    /// <summary>The same bytes, or two Serum 2 states with every setting the same. What cannot be read to its end is not the same.</summary>
    /// <param name="a">Base64, as <see cref="ChainDevice.State"/>.</param>
    public static bool Same(string a, string b)
    {
        if (a == b) return true;
        if (a.Length == 0 || b.Length == 0) return false;
        try
        {
            var (one, two) = (Parts(Convert.FromBase64String(a)), Parts(Convert.FromBase64String(b)));
            return Same(one.Processor, two.Processor) && Same(one.Controller, two.Controller);
        }
        catch (Exception e) when (e is InvalidDataException or FormatException or ArgumentException or IndexOutOfRangeException or OverflowException) { return false; }
    }

    private static InvalidDataException Unknown() => new("Not a state that can be compared.");

    /// <summary>The host's bundle: the processor's state, then the controller's.</summary>
    private static (byte[] Processor, byte[] Controller) Parts(byte[] state)
    {
        if (!state.AsSpan().StartsWith("V3ST"u8) || Int(state, 4) != 1) throw Unknown();
        int first = Int(state, 8), second = Int(state, 12 + first);
        if (16 + first + second != state.Length) throw Unknown();
        return (state[12..(12 + first)], state[(16 + first)..]);
    }

    private static int Int(byte[] data, int at)
    {
        int value = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(at));
        return value >= 0 && value <= data.Length * 1000L ? value : throw Unknown();
    }

    private static bool Same(byte[] a, byte[] b)
    {
        if (a.AsSpan().SequenceEqual(b)) return true;
        var (one, two) = (Serum(a), Serum(b));
        if (one.Head != two.Head) return false;
        var pair = new Pair(one.Settings, two.Settings);
        return pair.SameValue("", 0) && pair.AtEnd;
    }

    /// <summary>One of Serum 2's halves: a line of JSON about it, with a hash of the rest left out here, and the settings (CBOR, packed).</summary>
    private static (string Head, byte[] Settings) Serum(byte[] data)
    {
        if (!data.AsSpan().StartsWith("XferJson\0"u8)) throw Unknown();
        int length = Int(data, 9), at = 17 + length;
        string head = System.Text.Encoding.UTF8.GetString(data, 17, length);
        const string hash = "\"hash\":\"";
        int from = head.IndexOf(hash, StringComparison.Ordinal);
        if (from < 0 || !head.Contains("\"product\":\"Serum2\"", StringComparison.Ordinal)) throw Unknown();
        int to = head.IndexOf('"', from + hash.Length);
        if (to < 0 || Int(data, 13) != 0 || Int(data, at + 4) != 2) throw Unknown();
        return (head[..from] + head[to..], ZstdReader.Unpack(data.AsSpan(at + 8), BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(at))));
    }

    /// <summary>Two CBOR values read side by side.</summary>
    private sealed class Pair(byte[] a, byte[] b)
    {
        private int _a, _b;
        public bool AtEnd => _a == a.Length && _b == b.Length;

        /// <param name="name">The name the values stand under.</param>
        public bool SameValue(string name, int depth)
        {
            if (depth > 64) throw Unknown();
            var (one, two) = (Next(a, ref _a), Next(b, ref _b));
            if (one.Number is { } x && two.Number is { } y)
                // Where the chorus's LFO stood as the state was saved: it goes on by itself, no knob sets it.
                return name == "lfophasor" || Close(x, y);
            if (one.Kind != two.Kind || one.Length != two.Length) return false;
            switch (one.Kind)
            {
                case 2 or 3:
                    bool same = a.AsSpan(_a, one.Length).SequenceEqual(b.AsSpan(_b, one.Length));
                    _a += one.Length;
                    _b += one.Length;
                    return same;
                case 4:
                    for (int i = 0; i < one.Length; i++) if (!SameValue(name, depth + 1)) return false;
                    return true;
                case 5:
                    for (int i = 0; i < one.Length; i++)
                    {
                        // The names come in the same order from the same version; in another one it counts as changed.
                        int from = _a;
                        if (a[from] >> 5 != 3 || !SameValue("", depth + 1)) return false;
                        var key = Next(a, ref from);
                        if (!SameValue(System.Text.Encoding.UTF8.GetString(a, from, key.Length), depth + 1)) return false;
                    }
                    return true;
                case 7: return true;            // true, false or null: which one is its length here
                default: throw Unknown();
            }
        }

        /// <summary>
        /// Equal but for the last digits, which only a calculation done twice can change: a knob's smallest step is a hundred
        /// thousand times larger. Nothing is close to 0 but 0.
        /// </summary>
        private static bool Close(double x, double y) => x.Equals(y) || Math.Abs(x - y) <= 1e-12 * Math.Min(Math.Abs(x), Math.Abs(y));

        private static (int Kind, int Length, double? Number) Next(byte[] data, ref int at)
        {
            int head = data[at++], kind = head >> 5, more = head & 31;
            if (kind == 7 && more is >= 25 and <= 27)
            {
                var from = data.AsSpan(at);
                double value = more switch
                {
                    25 => (double)BinaryPrimitives.ReadHalfBigEndian(from),
                    26 => BinaryPrimitives.ReadSingleBigEndian(from),
                    _ => BinaryPrimitives.ReadDoubleBigEndian(from),
                };
                at += 1 << more - 24;
                return (7, 0, value);
            }
            if (more > 27 || kind == 7 && more is < 20 or > 22) throw Unknown();
            ulong length = (ulong)more;
            if (more >= 24)
            {
                length = 0;
                for (int i = 0; i < 1 << more - 24; i++) length = length << 8 | data[at++];
            }
            if (kind == 7) return (7, more, null);
            if (kind < 2)
            {
                // Larger ones would lose digits here.
                if (length > 1ul << 52) throw Unknown();
                return (kind, 0, kind == 0 ? length : -1.0 - length);
            }
            if (kind == 6 || length > (ulong)data.Length) throw Unknown();
            return (kind, (int)length, null);
        }
    }
}
