using System.Buffers.Binary;

namespace AHS.Plugins;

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
        // Very large ones have a name of their content, and are not unpacked to look for more.
        if (StateStore.IsKept(a) || StateStore.IsKept(b)) return false;
        try
        {
            var (one, two) = (Parts(Convert.FromBase64String(a)), Parts(Convert.FromBase64String(b)));
            return Same(one.Processor, two.Processor) && Same(one.Controller, two.Controller);
        }
        catch (Exception e) when (NotRead(e)) { return false; }
    }

    private static bool NotRead(Exception e) => e is InvalidDataException or FormatException or ArgumentException or IndexOutOfRangeException or OverflowException;

    /// <summary>More places than this say nothing about them.</summary>
    internal const int MostPlaces = 256;

    /// <summary>
    /// Where two states differ: the names of the values in Serum 2's, the numbers in one that is text, the bytes in any other's (none: the
    /// same settings). Null when they differ in more than values, or in too many places to say where (a state packed or locked anew each time).
    /// </summary>
    public static IReadOnlySet<string>? Places(string a, string b)
    {
        var places = new HashSet<string>(StringComparer.Ordinal);
        if (a == b) return places;
        if (a.Length == 0 || b.Length == 0 || StateStore.IsKept(a) || StateStore.IsKept(b)) return null;
        byte[] all, other;
        try { (all, other) = (Convert.FromBase64String(a), Convert.FromBase64String(b)); }
        catch (FormatException) { return null; }
        try
        {
            var (one, two) = (Parts(all), Parts(other));
            return Same(one.Processor, two.Processor, places) && Same(one.Controller, two.Controller, places) ? places : null;
        }
        catch (Exception e) when (NotRead(e)) { places.Clear(); }
        try
        {
            var (one, two) = (Parts(all), Parts(other));
            if (Numbers(one.Processor, two.Processor, "processor", places) && Numbers(one.Controller, two.Controller, "controller", places)) return places;
        }
        catch (Exception e) when (NotRead(e)) { }
        places.Clear();
        if (all.Length != other.Length) return null;
        for (int i = 0; i < all.Length; i++)
            if (all[i] != other[i] && places.Add($"byte {i}") && places.Count > MostPlaces) return null;
        return places;
    }

    /// <summary>Longer texts than this are not gone through for their numbers, and no number written longer than <see cref="LongestNumber"/> is one.</summary>
    internal const int LongestText = 256 << 10, LongestNumber = 25;

    /// <summary>
    /// Two texts that differ in their numbers only, however long those are written: which ones differ. Where each number has a label of its own
    /// (cutoff=0.5) that is its name, and one that only one of the texts has differs too: some plug-ins leave out what is on its default. Otherwise
    /// its name has in it what stands around the numbers, so that it is another one's name as soon as anything else changes. False: they differ in
    /// something else too, or it cannot be told.
    /// </summary>
    private static bool Numbers(byte[] a, byte[] b, string half, HashSet<string> places)
    {
        if (a.AsSpan().SequenceEqual(b)) return true;
        if (a.Length > LongestText || b.Length > LongestText || !IsText(a) || !IsText(b)) return false;
        ReadOnlySpan<byte> one = a, two = b;
        var around = new HashCode();
        var differ = new List<int>();
        for (int number = 0; ; number++)
        {
            int before = BeforeNumber(one);
            if (before != BeforeNumber(two) || !one[..before].SequenceEqual(two[..before])) return LeftOut(a, b, half, places);
            around.AddBytes(one[..before]);
            around.Add(before);
            one = one[before..];
            two = two[before..];
            if (one.IsEmpty || two.IsEmpty)
            {
                if (one.Length != two.Length) return LeftOut(a, b, half, places);
                break;
            }
            int first = NumberLength(one), second = NumberLength(two);
            if (!one[..first].SequenceEqual(two[..second]))
            {
                if (!IsNumber(one[..first]) || !IsNumber(two[..second]) || differ.Count == MostPlaces) return false;
                differ.Add(number);
            }
            one = one[first..];
            two = two[second..];
        }
        if (Labelled(a) is { } labelled)
        {
            foreach (int number in differ) places.Add($"{half} {labelled.Numbers[number].Label}");
            return places.Count <= MostPlaces;
        }
        string text = $"{half} {around.ToHashCode():x8} number";
        foreach (int number in differ) places.Add($"{text} {number}");
        return places.Count <= MostPlaces;
    }

    /// <summary>The same where one text has numbers that the other has not.</summary>
    private static bool LeftOut(byte[] a, byte[] b, string half, HashSet<string> places)
    {
        if (Labelled(a) is not { } one || Labelled(b) is not { } two || one.After != two.After) return false;
        HashSet<string> here = [.. one.Numbers.Select(n => n.Label)], there = [.. two.Numbers.Select(n => n.Label)];
        for (int i = 0, j = 0; i < one.Numbers.Count || j < two.Numbers.Count;)
        {
            var (x, y) = (i < one.Numbers.Count ? one.Numbers[i] : default, j < two.Numbers.Count ? two.Numbers[j] : default);
            if (x.Label is not null && x.Label == y.Label)
            {
                ReadOnlySpan<byte> from = a.AsSpan(x.At, x.Length), to = b.AsSpan(y.At, y.Length);
                if (!from.SequenceEqual(to) && (!IsNumber(from) || !IsNumber(to) || !places.Add($"{half} {x.Label}"))) return false;
                i++;
                j++;
            }
            else
            {
                // One in place of another is another text.
                bool only = x.Label is not null && !there.Contains(x.Label), other = y.Label is not null && !here.Contains(y.Label);
                if (only == other) return false;
                places.Add($"{half} {(only ? x.Label : y.Label)}");
                if (only) i++; else j++;
            }
            if (places.Count > MostPlaces) return false;
        }
        return true;
    }

    /// <summary>A text's numbers, each with what stands before it, and what stands after the last. Null if that is no name for each of them.</summary>
    private static (List<(string Label, int At, int Length)> Numbers, string After)? Labelled(byte[] text)
    {
        const int longest = 80;
        var numbers = new List<(string Label, int At, int Length)>();
        var labels = new HashSet<string>(StringComparer.Ordinal);
        for (int at = 0; ;)
        {
            int before = BeforeNumber(text.AsSpan(at));
            string label = System.Text.Encoding.Latin1.GetString(text, at, before).Trim();
            at += before;
            if (at == text.Length) return (numbers, label);
            if (!label.Any(char.IsAsciiLetter)) return null;
            if (label.Length > longest)
            {
                var all = new HashCode();
                all.AddBytes(System.Text.Encoding.Latin1.GetBytes(label));
                label = $"{all.ToHashCode():x8} {label[^longest..]}";
            }
            if (!labels.Add(label)) return null;
            int length = NumberLength(text.AsSpan(at));
            numbers.Add((label, at, length));
            at += length;
        }
    }

    private static bool IsText(byte[] data) => !data.AsSpan().ContainsAnyExcept(TextBytes);
    private static readonly System.Buffers.SearchValues<byte> TextBytes =
        System.Buffers.SearchValues.Create((byte[])[(byte)'\t', (byte)'\n', (byte)'\r', .. Enumerable.Range(0x20, 0xE0).Where(b => b != 0x7F).Select(b => (byte)b)]);

    /// <summary>How much stands before the next number, or all that is left.</summary>
    private static int BeforeNumber(ReadOnlySpan<byte> text)
    {
        int at = text.IndexOfAnyInRange((byte)'0', (byte)'9');
        return at < 0 ? text.Length : at > 0 && text[at - 1] == '-' ? at - 1 : at;
    }

    private static int Digits(ReadOnlySpan<byte> text)
    {
        int n = 0;
        while (n < text.Length && text[n] is >= (byte)'0' and <= (byte)'9') n++;
        return n;
    }

    /// <summary>How long the number is that is written here, as 12, -0.5 or 1E-05.</summary>
    private static int NumberLength(ReadOnlySpan<byte> text)
    {
        int at = text[0] == '-' ? 1 : 0;
        at += Digits(text[at..]);
        if (at < text.Length && text[at] == '.' && Digits(text[(at + 1)..]) is > 0 and var decimals) at += 1 + decimals;
        if (at + 1 < text.Length && text[at] is (byte)'e' or (byte)'E')
        {
            int sign = text[at + 1] is (byte)'-' or (byte)'+' ? 1 : 0;
            if (Digits(text[(at + 1 + sign)..]) is > 0 and var power) at += 1 + sign + power;
        }
        return at;
    }

    /// <summary>Not several written in one, as in 0102 or a long row of digits: which of those changed cannot be told.</summary>
    private static bool IsNumber(ReadOnlySpan<byte> text)
    {
        var digits = text[0] == '-' ? text[1..] : text;
        return text.Length <= LongestNumber && !(digits.Length > 1 && digits[0] == '0' && digits[1] is >= (byte)'0' and <= (byte)'9');
    }

    /// <summary>No settings: none were ever saved, or the plug-in did not hand its processor's over (then that half has nothing in it).</summary>
    /// <param name="whole">Only if there is nothing in the controller's half either.</param>
    public static bool IsEmpty(string state, bool whole = false)
    {
        if (state.Length == 0) return true;
        if (StateStore.IsKept(state)) return false;
        Span<byte> head = stackalloc byte[18];
        int length = Math.Min(state.Length, 24);
        return Convert.TryFromBase64Chars(state.AsSpan(0, length), head, out int read) && read >= 12 && head.StartsWith("V3ST"u8)
            && BinaryPrimitives.ReadInt32LittleEndian(head[8..]) == 0 && (!whole || read < 16 || BinaryPrimitives.ReadInt32LittleEndian(head[12..]) == 0);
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

    /// <param name="places">Takes the names of the values that differ (then they do not end it).</param>
    private static bool Same(byte[] a, byte[] b, HashSet<string>? places = null)
    {
        if (a.AsSpan().SequenceEqual(b)) return true;
        var (one, two) = (Serum(a), Serum(b));
        if (one.Head != two.Head) return false;
        var pair = new Pair(one.Settings, two.Settings, places);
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
    private sealed class Pair(byte[] a, byte[] b, HashSet<string>? places)
    {
        private int _a, _b;
        // Where the chorus's LFO stood as the state was saved, and the Hyper/Dimension's four: they go on by themselves, no knob sets them.
        private const string Phasor = "lfophasor";
        private static bool IsPhase(string name, string under) => name == "lfo" && under == "FXHyperD";
        private bool _phase;
        /// <summary>The names and numbers of what the value read now is in.</summary>
        private readonly Stack<object> _in = new();
        public bool AtEnd => _a == a.Length && _b == b.Length;

        /// <param name="name">The name the values stand under.</param>
        public bool SameValue(string name, int depth)
        {
            if (depth > 64) throw Unknown();
            var (one, two) = (Next(a, ref _a), Next(b, ref _b));
            if (one.Number is { } x && two.Number is { } y)
                return _phase || name == Phasor || Close(x, y) || Noted();
            if (one.Kind != two.Kind) return false;
            switch (one.Kind)
            {
                case 2 or 3:
                    bool same = Text(a, _a, one.Length).SequenceEqual(Text(b, _b, two.Length));
                    _a += one.Length;
                    _b += two.Length;
                    return same || Noted();
                case 4:
                    if (one.Length != two.Length) return false;
                    for (int i = 0; i < one.Length; i++) if (!Within(i, name, depth)) return false;
                    return true;
                case 5:
                    if (places is null && one.Length != two.Length) return false;
                    for (int i = 0; i < one.Length || i < two.Length; i++)
                    {
                        // The names come in the same order from the same version; in another one it counts as changed.
                        if (places is not null && (i == one.Length || i == two.Length || !SameName())) return LeftOut(one.Length - i, two.Length - i, name, depth);
                        var (key, other) = (Next(a, ref _a), Next(b, ref _b));
                        if (key.Kind != 3 || other.Kind != 3) return false;
                        var text = Text(a, _a, key.Length);
                        if (!text.SequenceEqual(Text(b, _b, other.Length))) return false;
                        _a += key.Length;
                        _b += other.Length;
                        string called = System.Text.Encoding.UTF8.GetString(text);
                        if (!Named(called, name, depth)) return false;
                    }
                    return true;
                case 7: return one.Length == two.Length || Noted();            // true, false or null: which one is its length here
                default: throw Unknown();
            }
        }

        private bool SameName()
        {
            var (x, y) = (_a, _b);
            return Name(a, ref x) == Name(b, ref y);
        }

        private static string Name(byte[] data, ref int at)
        {
            var (kind, length, _) = Next(data, ref at);
            if (kind != 3) throw Unknown();
            at += length;
            return System.Text.Encoding.UTF8.GetString(Text(data, at - length, length));
        }

        /// <summary>What is left of two lists of names and values: Serum leaves out a knob on its default, so a name that only one of them has differs.</summary>
        private bool LeftOut(int ones, int twos, string under, int depth)
        {
            var (first, second) = (Names(a, ref _a, ones), Names(b, ref _b, twos));
            var (endA, endB) = (_a, _b);
            foreach (var (name, at) in first)
            {
                _a = at;
                if (second.Remove(name, out int other)) { _b = other; if (!Named(name, under, depth)) return false; }
                else if (!IsPhase(name, under) && !Only(a, name, at, depth)) return false;
            }
            foreach (var (name, at) in second) if (!IsPhase(name, under) && !Only(b, name, at, depth)) return false;
            (_a, _b) = (endA, endB);
            return true;
        }

        private static Dictionary<string, int> Names(byte[] data, ref int at, int count)
        {
            var names = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < count; i++)
            {
                string name = Name(data, ref at);
                if (!names.TryAdd(name, at)) throw Unknown();
                Skip(data, ref at, 0);
            }
            return names;
        }

        private static void Skip(byte[] data, ref int at, int depth)
        {
            if (depth > 64) throw Unknown();
            var (kind, length, _) = Next(data, ref at);
            if (kind is 2 or 3) at += length;
            else if (kind is 4 or 5) for (int i = 0; i < (kind == 4 ? length : 2 * length); i++) Skip(data, ref at, depth + 1);
        }

        /// <summary>Every value under a name that only one of them has.</summary>
        private bool Only(byte[] data, string name, int at, int depth)
        {
            _in.Push(name);
            bool few = All(ref at, name, depth + 1);
            _in.Pop();
            return few;

            bool All(ref int from, string called, int deep)
            {
                if (deep > 64) throw Unknown();
                int start = from;
                var (kind, length, _) = Next(data, ref from);
                if (kind is not (4 or 5) || length == 0)
                {
                    from = start;
                    Skip(data, ref from, 0);
                    return called == Phasor || Noted();
                }
                for (int i = 0; i < length; i++)
                {
                    string inner = kind == 5 ? Name(data, ref from) : called;
                    if (kind == 5 && IsPhase(inner, called)) { Skip(data, ref from, 0); continue; }
                    _in.Push(kind == 5 ? inner : i);
                    bool fine = All(ref from, inner, deep + 1);
                    _in.Pop();
                    if (!fine) return false;
                }
                return true;
            }
        }

        /// <summary>The value under a name.</summary>
        private bool Named(string name, string under, int depth)
        {
            bool was = _phase;
            _phase |= IsPhase(name, under);
            bool same = Within(name, name, depth);
            _phase = was;
            return same;
        }

        private bool Within(object at, string name, int depth)
        {
            if (places is null) return SameValue(name, depth + 1);
            _in.Push(at);
            bool same = SameValue(name, depth + 1);
            _in.Pop();
            return same;
        }

        /// <summary>The value read last differs: its place is noted, or that ends it.</summary>
        private bool Noted()
        {
            if (places is null) return false;
            places.Add(string.Join('/', _in.Reverse()));
            return places.Count <= MostPlaces;
        }

        private static ReadOnlySpan<byte> Text(byte[] data, int at, int length) => data.AsSpan(at, length);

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
