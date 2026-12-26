using System.Buffers.Binary;
using System.Numerics;

namespace HSAssist.Plugins;

/// <summary>
/// Unpacks one Zstandard frame (RFC 8878; .NET 10 has no reader for it), as Serum 2 packs its settings. No dictionaries. Throws
/// <see cref="InvalidDataException"/> for anything that is not a whole, sound frame.
/// </summary>
internal static class ZstdReader
{
    private const int MostBytes = 256 << 20;

    public static byte[] Unpack(ReadOnlySpan<byte> frame, int size)
    {
        if (size is < 0 or > MostBytes) throw Bad("its size");
        try { return new Frame(frame.ToArray(), size).Read(); }
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentException or OverflowException) { throw Bad("it ends early"); }
    }

    private static InvalidDataException Bad(string what) => new($"Not a Zstandard frame that can be read: {what}.");

    /// <summary>One entry of an FSE table: what it stands for, and how to get to the next one.</summary>
    private readonly record struct State(byte Symbol, byte Bits, ushort Base);

    private sealed record Table(State[] States, int Log);

    /// <summary>Bits read from the end of a part towards its start (the last byte's highest 1 marks where they begin).</summary>
    private struct Backwards
    {
        private readonly byte[] _data;
        private readonly int _from;
        /// <summary>Bits left; below 0 once more were asked for than there are (they read as 0).</summary>
        public long Left;

        public Backwards(byte[] data, int from, int length)
        {
            if (length <= 0 || data[from + length - 1] == 0) throw Bad("an empty bit stream");
            (_data, _from) = (data, from);
            Left = (length - 1) * 8L + BitOperations.Log2(data[from + length - 1]);
        }

        /// <summary>The next bits, at most 32 of them, without taking them.</summary>
        public readonly ulong Peek(int count)
        {
            long low = Left - count;
            // Past the start they are 0.
            if (low < 0) return Left <= 0 ? 0 : Bits(0, (int)Left) << (int)-low;
            return Bits(low, count);
        }

        private readonly ulong Bits(long low, int count)
        {
            int at = _from + (int)(low >> 3);
            ulong eight = 0;
            if (at + 8 <= _data.Length) eight = BinaryPrimitives.ReadUInt64LittleEndian(_data.AsSpan(at));
            else for (int i = 0; at + i < _data.Length; i++) eight |= (ulong)_data[at + i] << 8 * i;
            return eight >> (int)(low & 7) & (1ul << count) - 1;
        }

        public ulong Take(int count)
        {
            ulong value = Peek(count);
            Left -= count;
            return value;
        }
    }

    private sealed class Frame(byte[] data, int size)
    {
        private readonly byte[] _out = new byte[size];
        private int _at, _done;
        private readonly int[] _offsets = [1, 4, 8];
        private (byte Symbol, byte Bits)[]? _huffman;
        private int _huffmanLog;
        private Table? _literalLengths, _offsetCodes, _matchLengths;

        public byte[] Read()
        {
            if (Little(4) != 0xFD2FB528) throw Bad("its start");
            int head = data[_at++], sizeKind = head >> 6;
            bool single = (head & 0x20) != 0, checksum = (head & 4) != 0;
            if ((head & 8) != 0 || (head & 3) != 0) throw Bad("a dictionary");
            if (!single) _at++;
            int sizeBytes = sizeKind switch { 0 => single ? 1 : 0, 1 => 2, 2 => 4, _ => 8 };
            if (sizeBytes > 0)
            {
                ulong said = Little(sizeBytes) + (sizeBytes == 2 ? 256u : 0);
                if (said != (ulong)size) throw Bad("its size");
            }
            for (bool last = false; !last;)
            {
                int block = (int)Little(3), length = block >> 3;
                last = (block & 1) != 0;
                switch (block >> 1 & 3)
                {
                    case 0: data.AsSpan(_at, length).CopyTo(_out.AsSpan(_done)); _at += length; _done += length; break;
                    case 1: _out.AsSpan(_done, length).Fill(data[_at++]); _done += length; break;
                    case 2: Compressed(_at + length); break;
                    default: throw Bad("a block");
                }
            }
            if (checksum) _at += 4;
            if (_done != size || _at != data.Length) throw Bad("its length");
            return _out;
        }

        private ulong Little(int bytes)
        {
            ulong value = 0;
            for (int i = 0; i < bytes; i++) value |= (ulong)data[_at++] << 8 * i;
            return value;
        }

        private void Compressed(int end)
        {
            if (end > data.Length) throw Bad("a block's length");
            byte[] literals = Literals(end);
            int count = data[_at++];
            if (count >= 255) { count = data[_at] + (data[_at + 1] << 8) + 0x7F00; _at += 2; }
            else if (count >= 128) count = (count - 128 << 8) + data[_at++];
            int used = 0;
            if (count > 0)
            {
                int modes = data[_at++];
                if ((modes & 3) != 0) throw Bad("a block's tables");
                _literalLengths = TableOf(modes >> 6, _literalLengths, PlainLiteralLengths, 6, 9, 35, end);
                _offsetCodes = TableOf(modes >> 4 & 3, _offsetCodes, PlainOffsets, 5, 8, 31, end);
                _matchLengths = TableOf(modes >> 2 & 3, _matchLengths, PlainMatchLengths, 6, 9, 52, end);
                used = Sequences(count, literals, end);
            }
            literals.AsSpan(used).CopyTo(_out.AsSpan(_done));
            _done += literals.Length - used;
            if (count == 0 && _at != end) throw Bad("a block's end");
            _at = end;
        }

        // ---- Literals ------------------------------------------------------------------------------

        private byte[] Literals(int end)
        {
            int first = data[_at], kind = first & 3, format = first >> 2 & 3;
            if (kind < 2)
            {
                int bytes = format switch { 1 => 2, 3 => 3, _ => 1 };
                int length = (int)Little(bytes) >> (bytes == 1 ? 3 : 4);
                if (length > size) throw Bad("its literals");
                var plain = new byte[length];
                if (kind == 1) plain.AsSpan().Fill(data[_at++]);
                else { data.AsSpan(_at, length).CopyTo(plain); _at += length; }
                return plain;
            }
            int headBytes = format < 2 ? 3 : format + 2, bits = format < 2 ? 10 : format == 2 ? 14 : 18;
            ulong head = Little(headBytes);
            int made = (int)(head >> 4 & (1ul << bits) - 1), packed = (int)(head >> 4 + bits & (1ul << bits) - 1), stop = _at + packed;
            if (stop > end || made > size) throw Bad("its literals");
            if (kind == 2) ReadHuffman();
            else if (_huffman is null) throw Bad("a missing table");
            var literals = new byte[made];
            if (format == 0) Decode(_at, stop - _at, literals);
            else
            {
                int a = (int)Little(2), b = (int)Little(2), c = (int)Little(2), part = (made + 3) / 4, at = _at;
                Decode(at, a, literals.AsSpan(0, part));
                Decode(at + a, b, literals.AsSpan(part, part));
                Decode(at + a + b, c, literals.AsSpan(2 * part, part));
                Decode(at + a + b + c, stop - at - a - b - c, literals.AsSpan(3 * part));
            }
            _at = stop;
            return literals;
        }

        private void Decode(int from, int length, Span<byte> to)
        {
            var bits = new Backwards(data, from, length);
            for (int i = 0; i < to.Length; i++)
            {
                var (symbol, count) = _huffman![bits.Peek(_huffmanLog)];
                bits.Left -= count;
                to[i] = symbol;
            }
            if (bits.Left != 0) throw Bad("a literal stream");
        }

        private void ReadHuffman()
        {
            int head = data[_at++];
            var weights = new List<int>();
            if (head >= 128)
            {
                int count = head - 127;
                for (int i = 0; i < count; i++) weights.Add(i % 2 == 0 ? data[_at + i / 2] >> 4 : data[_at + i / 2] & 15);
                _at += (count + 1) / 2;
            }
            else
            {
                int end = _at + head;
                var table = ReadTable(6, 255, end);
                var bits = new Backwards(data, _at, end - _at);
                var one = table.States[bits.Take(table.Log)];
                var two = table.States[bits.Take(table.Log)];
                while (true)
                {
                    weights.Add(one.Symbol);
                    if (weights.Count > 255) throw Bad("its weights");
                    if (bits.Left < one.Bits) { weights.Add(two.Symbol); break; }
                    one = table.States[one.Base + (int)bits.Take(one.Bits)];
                    (one, two) = (two, one);
                }
                _at = end;
            }
            int sum = weights.Sum(w => w > 0 ? 1 << w - 1 : 0);
            if (sum == 0) throw Bad("its weights");
            int log = BitOperations.Log2((uint)sum) + 1, rest = (1 << log) - sum;
            if (log > 11 || !BitOperations.IsPow2(rest) || weights.Count > 255) throw Bad("its weights");
            weights.Add(BitOperations.Log2((uint)rest) + 1);
            var made = new (byte, byte)[1 << log];
            int at = 0;
            for (int weight = 1; weight <= log; weight++)
                for (int symbol = 0; symbol < weights.Count; symbol++)
                {
                    if (weights[symbol] != weight) continue;
                    made.AsSpan(at, 1 << weight - 1).Fill(((byte)symbol, (byte)(log + 1 - weight)));
                    at += 1 << weight - 1;
                }
            if (at != made.Length) throw Bad("its weights");
            (_huffman, _huffmanLog) = (made, log);
        }

        // ---- Tables --------------------------------------------------------------------------------

        private Table TableOf(int mode, Table? before, short[] plain, int plainLog, int mostLog, int mostSymbol, int end)
        {
            switch (mode)
            {
                case 0: return Build(plain, plainLog);
                case 1:
                    if (data[_at] > mostSymbol) throw Bad("a code");
                    return new([new(data[_at++], 0, 0)], 0);
                case 2: return ReadTable(mostLog, mostSymbol, end);
                default: return before ?? throw Bad("a missing table");
            }
        }

        private Table ReadTable(int mostLog, int mostSymbol, int end)
        {
            long bit = _at * 8L;
            int Bits(int count)
            {
                int value = 0;
                for (int i = 0; i < count; i++, bit++) value |= (data[(int)(bit >> 3)] >> (int)(bit & 7) & 1) << i;
                return value;
            }
            int log = Bits(4) + 5, left = 1 << log;
            if (log > mostLog) throw Bad("a table's size");
            var chances = new List<short>();
            while (left > 0)
            {
                int most = left + 1, width = BitOperations.Log2((uint)most) + 1, low = (1 << width) - 1 - most;
                int value = Bits(width - 1);
                if (value >= low)
                {
                    value |= Bits(1) << width - 1;
                    if (value >= 1 << width - 1) value -= low;
                }
                int chance = value - 1;
                chances.Add((short)chance);
                left -= Math.Abs(chance);
                if (chance == 0)
                    for (int more = 3; more == 3;)
                    {
                        more = Bits(2);
                        for (int i = 0; i < more; i++) chances.Add(0);
                    }
                if (chances.Count > mostSymbol + 1) throw Bad("a table");
            }
            _at = (int)((bit + 7) / 8);
            if (left != 0 || _at > end) throw Bad("a table");
            return Build([.. chances], log);
        }

        private static Table Build(short[] chances, int log)
        {
            int size = 1 << log, high = size - 1, step = (size >> 1) + (size >> 3) + 3, at = 0;
            var symbols = new byte[size];
            var next = new int[chances.Length];
            for (int s = 0; s < chances.Length; s++)
            {
                next[s] = Math.Abs((int)chances[s]);
                if (chances[s] == -1) symbols[high--] = (byte)s;
            }
            for (int s = 0; s < chances.Length; s++)
                for (int i = 0; i < chances[s]; i++)
                {
                    symbols[at] = (byte)s;
                    do at = at + step & size - 1; while (at > high);
                }
            if (at != 0) throw Bad("a table");
            var states = new State[size];
            for (int i = 0; i < size; i++)
            {
                int n = next[symbols[i]]++, bits = log - BitOperations.Log2((uint)n);
                states[i] = new(symbols[i], (byte)bits, (ushort)((n << bits) - size));
            }
            return new(states, log);
        }

        // ---- Sequences -----------------------------------------------------------------------------

        private int Sequences(int count, byte[] literals, int end)
        {
            var bits = new Backwards(data, _at, end - _at);
            Table ll = _literalLengths!, of = _offsetCodes!, ml = _matchLengths!;
            var l = ll.States[bits.Take(ll.Log)];
            var o = of.States[bits.Take(of.Log)];
            var m = ml.States[bits.Take(ml.Log)];
            int used = 0;
            for (int i = 0; i < count; i++)
            {
                long code = (1L << o.Symbol) + (long)bits.Take(o.Symbol);
                int match = MatchBase[m.Symbol] + (int)bits.Take(MatchBits[m.Symbol]), literal = LiteralBase[l.Symbol] + (int)bits.Take(LiteralBits[l.Symbol]);
                int offset = Offset(code, literal);
                if (used + literal > literals.Length || offset <= 0 || offset > _done + literal) throw Bad("a copy");
                literals.AsSpan(used, literal).CopyTo(_out.AsSpan(_done));
                used += literal;
                _done += literal;
                if (_done + match > size) throw Bad("a copy");
                // A copy that overlaps itself repeats: each round has twice as much to copy from.
                for (int left = match, from = _done - offset; left > 0;)
                {
                    int part = Math.Min(left, _done - from);
                    _out.AsSpan(from, part).CopyTo(_out.AsSpan(_done));
                    _done += part;
                    left -= part;
                }
                if (i == count - 1) break;
                l = ll.States[l.Base + (int)bits.Take(l.Bits)];
                m = ml.States[m.Base + (int)bits.Take(m.Bits)];
                o = of.States[o.Base + (int)bits.Take(o.Bits)];
            }
            if (bits.Left != 0) throw Bad("a sequence stream");
            return used;
        }

        /// <summary>The distance back: a new one, or one of the last three.</summary>
        private int Offset(long code, int literal)
        {
            if (code > 3)
            {
                (_offsets[2], _offsets[1], _offsets[0]) = (_offsets[1], _offsets[0], checked((int)(code - 3)));
                return _offsets[0];
            }
            int which = (int)code - 1 + (literal == 0 ? 1 : 0);
            if (which == 0) return _offsets[0];
            int offset = which == 3 ? _offsets[0] - 1 : _offsets[which];
            if (which > 1) _offsets[2] = _offsets[1];
            (_offsets[1], _offsets[0]) = (_offsets[0], offset);
            return offset;
        }
    }

    private static readonly short[] PlainLiteralLengths = [4, 3, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 1, 1, 1, 2, 2, 2, 2, 2, 2, 2, 2, 2, 3, 2, 1, 1, 1, 1, 1, -1, -1, -1, -1];
    private static readonly short[] PlainMatchLengths = [1, 4, 3, 2, 2, 2, 2, 2, 2, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, -1, -1, -1, -1, -1, -1, -1];
    private static readonly short[] PlainOffsets = [1, 1, 1, 1, 1, 1, 2, 2, 2, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, -1, -1, -1, -1, -1];
    private static readonly int[] LiteralBits = [.. new int[16], 1, 1, 1, 1, 2, 2, 3, 3, 4, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16];
    private static readonly int[] MatchBits = [.. new int[32], 1, 1, 1, 1, 2, 2, 3, 3, 4, 4, 5, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16];
    private static readonly int[] LiteralBase = Bases(LiteralBits, 0);
    private static readonly int[] MatchBase = Bases(MatchBits, 3);

    private static int[] Bases(int[] bits, int from)
    {
        var bases = new int[bits.Length];
        for (int i = 0; i < bits.Length; i++) { bases[i] = from; from += 1 << bits[i]; }
        return bases;
    }
}
