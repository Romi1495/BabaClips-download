using System.Buffers.Binary;
using System.Numerics;

namespace BabaClips;

/// <summary>
/// Unpacks Zstandard, the compression Siege uses for its replays. .NET 10 has none built in. Follows
/// RFC 8878, without dictionaries, and skips the checksum at the end because replays don't need it.
/// Damaged data throws <see cref="InvalidDataException"/>.
/// </summary>
internal sealed class Zstd
{
    public const uint Magic = 0xFD2FB528;
    private const int LongestBlock = 128 * 1024;

    private byte[] _out = new byte[1 << 20];
    private int _length, _frameStart;
    private readonly byte[] _literals = new byte[LongestBlock + 32];

    // These carry over between the blocks of a frame.
    private ushort[]? _huffman; // symbol << 8 | bits, indexed by the next _huffmanBits bits
    private int _huffmanBits;
    private Fse? _literalLengths, _offsets, _matchLengths;
    private readonly int[] _repeat = new int[3];

    public ReadOnlySpan<byte> Output => _out.AsSpan(0, _length);

    /// <summary>Unpacks the frame at the start of the data onto the end of <see cref="Output"/>, and returns how long the packed frame was.</summary>
    public int Append(ReadOnlySpan<byte> data)
    {
        try { return ReadFrame(data); }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException) { throw new InvalidDataException("The compressed data is damaged.", ex); }
    }

    private static void Check(bool ok)
    {
        if (!ok) throw new InvalidDataException("The compressed data is damaged.");
    }

    private int ReadFrame(ReadOnlySpan<byte> data)
    {
        Check(BinaryPrimitives.ReadUInt32LittleEndian(data) == Magic);
        var about = data[4];
        var single = (about & 0x20) != 0;
        Check((about & 0x08) == 0 && (about & 3) == 0); // reserved, dictionary
        var at = 5 + (single ? 0 : 1) + (about >> 6) switch { 0 => single ? 1 : 0, 1 => 2, 2 => 4, _ => 8 };

        _frameStart = _length;
        _huffman = null;
        _literalLengths = _offsets = _matchLengths = null;
        (_repeat[0], _repeat[1], _repeat[2]) = (1, 4, 8);

        for (var last = false; !last;)
        {
            var header = data[at] | data[at + 1] << 8 | data[at + 2] << 16;
            at += 3;
            last = (header & 1) != 0;
            var size = header >> 3;
            switch (header >> 1 & 3)
            {
                case 0: // as is
                    Room(size);
                    data.Slice(at, size).CopyTo(_out.AsSpan(_length));
                    _length += size;
                    at += size;
                    break;
                case 1: // one byte repeated
                    Room(size);
                    _out.AsSpan(_length, size).Fill(data[at++]);
                    _length += size;
                    break;
                case 2:
                    Check(size <= LongestBlock);
                    ReadBlock(data.Slice(at, size));
                    at += size;
                    break;
                default: throw new InvalidDataException("The compressed data is damaged.");
            }
        }
        if ((about & 4) != 0) at += 4; // checksum
        Check(at <= data.Length);
        return at;
    }

    private void Room(int size)
    {
        if (_out.Length - _length < size) Array.Resize(ref _out, checked((int)Math.Max(_length + (long)size, Math.Min(Array.MaxLength, _out.Length * 2L))));
    }

    private void ReadBlock(ReadOnlySpan<byte> block)
    {
        var literals = ReadLiterals(block, out var at);

        int count = block[at++];
        if (count >= 128)
        {
            if (count == 255) { count = BinaryPrimitives.ReadUInt16LittleEndian(block[at..]) + 0x7F00; at += 2; }
            else count = (count - 128 << 8) + block[at++];
        }
        Room(2 * LongestBlock);
        if (count == 0) { AddLiterals(literals); return; }

        var modes = block[at++];
        _literalLengths = ReadTable(modes >> 6, block, ref at, _literalLengths, DefaultLiteralLengths, 35, 9);
        _offsets = ReadTable(modes >> 4 & 3, block, ref at, _offsets, DefaultOffsets, 31, 8);
        _matchLengths = ReadTable(modes >> 2 & 3, block, ref at, _matchLengths, DefaultMatchLengths, 52, 9);
        Fse ll = _literalLengths, of = _offsets, ml = _matchLengths;

        var bits = new BackwardBits(block[at..]);
        int llState = bits.Read(ll.Bits), ofState = bits.Read(of.Bits), mlState = bits.Read(ml.Bits);
        var end = _length + LongestBlock;
        for (var i = 0; i < count; i++)
        {
            int offsetCode = of.Symbol[ofState], matchCode = ml.Symbol[mlState], literalCode = ll.Symbol[llState];
            var offsetValue = (1 << offsetCode) + bits.Read(offsetCode);
            var match = MatchBase[matchCode] + bits.Read(MatchExtra[matchCode]);
            var literal = LiteralBase[literalCode] + bits.Read(LiteralExtra[literalCode]);
            var offset = Offset(offsetValue, literal == 0);

            Check(literal <= literals.Length && _length + literal + match <= end);
            literals[..literal].CopyTo(_out.AsSpan(_length));
            literals = literals[literal..];
            _length += literal;
            Check(offset > 0 && offset <= _length - _frameStart);
            if (offset >= match) _out.AsSpan(_length - offset, match).CopyTo(_out.AsSpan(_length));
            else for (var k = 0; k < match; k++) _out[_length + k] = _out[_length + k - offset]; // overlaps itself, which repeats a pattern
            _length += match;

            if (i == count - 1) break;
            llState = ll.Next[llState] + bits.Read(ll.Take[llState]);
            mlState = ml.Next[mlState] + bits.Read(ml.Take[mlState]);
            ofState = of.Next[ofState] + bits.Read(of.Take[ofState]);
        }
        Check(bits.Left == 0 && _length + literals.Length <= end);
        AddLiterals(literals);
    }

    private void AddLiterals(ReadOnlySpan<byte> literals)
    {
        literals.CopyTo(_out.AsSpan(_length));
        _length += literals.Length;
    }

    /// <summary>Offsets 1 to 3 mean "one of the last three", counted one further when there are no literals.</summary>
    private int Offset(int value, bool noLiterals)
    {
        if (value > 3)
        {
            (_repeat[2], _repeat[1], _repeat[0]) = (_repeat[1], _repeat[0], value - 3);
            return _repeat[0];
        }
        var which = value - 1 + (noLiterals ? 1 : 0);
        if (which == 0) return _repeat[0];
        var offset = which == 3 ? _repeat[0] - 1 : _repeat[which];
        if (which != 1) _repeat[2] = _repeat[1];
        _repeat[1] = _repeat[0];
        return _repeat[0] = offset;
    }

    // ---- literals: the bytes that aren't copied from earlier output ----------

    private ReadOnlySpan<byte> ReadLiterals(ReadOnlySpan<byte> block, out int at)
    {
        int type = block[0] & 3, format = block[0] >> 2 & 3, size;
        if (type < 2)
        {
            (size, at) = format switch
            {
                1 => (BinaryPrimitives.ReadUInt16LittleEndian(block) >> 4, 2),
                3 => ((block[0] | block[1] << 8 | block[2] << 16) >> 4, 3),
                _ => (block[0] >> 3, 1),
            };
            Check(size <= LongestBlock);
            if (type == 0)
            {
                at += size;
                return block.Slice(at - size, size);
            }
            _literals.AsSpan(0, size).Fill(block[at++]);
            return _literals.AsSpan(0, size);
        }

        var width = format switch { 2 => 14, 3 => 18, _ => 10 };
        at = format switch { 2 => 4, 3 => 5, _ => 3 };
        ulong header = 0;
        for (var i = 0; i < at; i++) header |= (ulong)block[i] << 8 * i;
        size = (int)(header >> 4) & (1 << width) - 1;
        var packed = (int)(header >> 4 + width) & (1 << width) - 1;
        Check(size <= LongestBlock);
        var data = block.Slice(at, packed);
        at += packed;

        if (type == 2) data = data[ReadHuffman(data)..];
        Check(_huffman is not null);
        var target = _literals.AsSpan(0, size);
        if (format == 0) Unpack(data, target);
        else // four streams side by side
        {
            int a = BinaryPrimitives.ReadUInt16LittleEndian(data), b = BinaryPrimitives.ReadUInt16LittleEndian(data[2..]), c = BinaryPrimitives.ReadUInt16LittleEndian(data[4..]);
            var part = (size + 3) / 4;
            data = data[6..];
            Unpack(data[..a], target[..part]);
            Unpack(data.Slice(a, b), target.Slice(part, part));
            Unpack(data.Slice(a + b, c), target.Slice(2 * part, part));
            Unpack(data[(a + b + c)..], target[(3 * part)..]);
        }
        return target;
    }

    private void Unpack(ReadOnlySpan<byte> data, Span<byte> target)
    {
        var bits = new BackwardBits(data);
        var table = _huffman!;
        for (var i = 0; i < target.Length; i++)
        {
            var entry = table[bits.Peek(_huffmanBits)];
            target[i] = (byte)(entry >> 8);
            bits.Skip(entry & 0xFF);
        }
        Check(bits.Left == 0);
    }

    private int ReadHuffman(ReadOnlySpan<byte> data)
    {
        Span<byte> weights = stackalloc byte[256];
        int count = 0, used = 1 + data[0];
        if (data[0] >= 128) // four bits each
        {
            count = data[0] - 127;
            used = 1 + (count + 1) / 2;
            for (var i = 0; i < count; i++) weights[i] = (byte)(i % 2 == 0 ? data[1 + i / 2] >> 4 : data[1 + i / 2] & 15);
        }
        else
        {
            var at = 1;
            var table = ReadFse(data[..used], ref at, 255, 6);
            var bits = new BackwardBits(data[at..used]);
            int a = bits.Read(table.Bits), b = bits.Read(table.Bits);
            while (true) // two states take turns until the bits run out
            {
                weights[count++] = table.Symbol[a];
                if (table.Take[a] > bits.Left) { weights[count++] = table.Symbol[b]; break; }
                a = table.Next[a] + bits.Read(table.Take[a]);
                (a, b) = (b, a);
                Check(count < 254);
            }
        }

        // The last weight isn't stored: it's whatever fills the table up to a power of two.
        var sum = 0;
        for (var i = 0; i < count; i++) sum += weights[i] == 0 ? 0 : 1 << weights[i] - 1;
        Check(sum > 0);
        _huffmanBits = BitOperations.Log2((uint)sum) + 1;
        var rest = (1 << _huffmanBits) - sum;
        Check(_huffmanBits <= 11 && BitOperations.IsPow2(rest));
        weights[count++] = (byte)(BitOperations.Log2((uint)rest) + 1);

        _huffman = new ushort[1 << _huffmanBits];
        var position = 0;
        for (var weight = 1; weight <= _huffmanBits; weight++)
            for (var symbol = 0; symbol < count; symbol++)
                if (weights[symbol] == weight)
                {
                    _huffman.AsSpan(position, 1 << weight - 1).Fill((ushort)(symbol << 8 | _huffmanBits + 1 - weight));
                    position += 1 << weight - 1;
                }
        return used;
    }

    // ---- FSE tables ------------------------------------------------------------

    private sealed class Fse(int bits)
    {
        public readonly int Bits = bits;
        public readonly byte[] Symbol = new byte[1 << bits], Take = new byte[1 << bits];
        public readonly ushort[] Next = new ushort[1 << bits];
    }

    private static Fse ReadTable(int mode, ReadOnlySpan<byte> block, ref int at, Fse? previous, Fse standard, int highest, int mostBits)
    {
        switch (mode)
        {
            case 0: return standard;
            case 1: // a single symbol that takes no bits
                var one = new Fse(0);
                one.Symbol[0] = block[at++];
                Check(one.Symbol[0] <= highest);
                return one;
            case 2: return ReadFse(block, ref at, highest, mostBits);
            default:
                Check(previous is not null);
                return previous!;
        }
    }

    private static Fse ReadFse(ReadOnlySpan<byte> data, ref int at, int highest, int mostBits)
    {
        var position = at * 8;
        var bytes = data;
        int Peek(ReadOnlySpan<byte> from, int n)
        {
            var value = 0;
            for (var i = 0; i < n; i++) value |= (position + i >> 3 < from.Length ? from[position + i >> 3] >> (position + i & 7) & 1 : 0) << i;
            return value;
        }

        var bits = Peek(bytes, 4) + 5;
        position += 4;
        Check(bits <= mostBits);
        Span<short> counts = stackalloc short[256];
        int left = 1 << bits, symbol = 0;
        while (left > 0)
        {
            Check(symbol <= highest);
            var width = BitOperations.Log2((uint)left + 1) + 1;
            var value = Peek(bytes, width);
            var small = (1 << width) - 1 - (left + 1); // this many values fit in one bit less
            if ((value & (1 << width - 1) - 1) < small)
            {
                value &= (1 << width - 1) - 1;
                position += width - 1;
            }
            else
            {
                if (value >= 1 << width - 1) value -= small;
                position += width;
            }
            var count = value - 1;
            counts[symbol++] = (short)count;
            left -= Math.Abs(count);
            if (count != 0) continue;
            for (var repeat = 3; repeat == 3;) // runs of unused symbols
            {
                repeat = Peek(bytes, 2);
                position += 2;
                symbol += repeat;
            }
        }
        Check(left == 0 && symbol <= highest + 1);
        at = position + 7 >> 3;
        return Build(counts[..symbol], bits);
    }

    private static Fse Build(ReadOnlySpan<short> counts, int bits)
    {
        var table = new Fse(bits);
        int size = 1 << bits, high = size, position = 0;
        for (var s = 0; s < counts.Length; s++)
            if (counts[s] == -1) table.Symbol[--high] = (byte)s;
        for (var s = 0; s < counts.Length; s++)
            for (var i = 0; i < counts[s]; i++)
            {
                table.Symbol[position] = (byte)s;
                do position = position + (size >> 1) + (size >> 3) + 3 & size - 1;
                while (position >= high);
            }
        Check(position == 0);

        Span<int> next = stackalloc int[counts.Length];
        for (var s = 0; s < counts.Length; s++) next[s] = Math.Abs((int)counts[s]);
        for (var i = 0; i < size; i++)
        {
            var state = next[table.Symbol[i]]++;
            table.Take[i] = (byte)(bits - BitOperations.Log2((uint)state));
            table.Next[i] = (ushort)((state << table.Take[i]) - size);
        }
        return table;
    }

    private static readonly Fse DefaultLiteralLengths = Build([4, 3, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 1, 1, 1, 2, 2, 2, 2, 2, 2, 2, 2, 2, 3, 2, 1, 1, 1, 1, 1, -1, -1, -1, -1], 6);
    private static readonly Fse DefaultOffsets = Build([1, 1, 1, 1, 1, 1, 2, 2, 2, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, -1, -1, -1, -1, -1], 5);
    private static readonly Fse DefaultMatchLengths = Build([1, 4, 3, 2, 2, 2, 2, 2, 2, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, -1, -1, -1, -1, -1, -1, -1], 6);

    private static readonly byte[] LiteralExtra = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 3, 3, 4, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16];
    private static readonly byte[] MatchExtra = [.. new byte[32], 1, 1, 1, 1, 2, 2, 3, 3, 4, 4, 5, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16];
    private static readonly int[] LiteralBase = Bases(0, LiteralExtra), MatchBase = Bases(3, MatchExtra);

    /// <summary>Each code starts where the one before it ends.</summary>
    private static int[] Bases(int first, byte[] extra)
    {
        var bases = new int[extra.Length];
        bases[0] = first;
        for (var i = 1; i < extra.Length; i++) bases[i] = bases[i - 1] + (1 << extra[i - 1]);
        return bases;
    }

    /// <summary>Reads bits from the end of the data to its start. The highest set bit of the last byte marks the end.</summary>
    private ref struct BackwardBits
    {
        private readonly ReadOnlySpan<byte> _data;

        /// <summary>Bits not read yet. Negative once more were asked for than there are, which read as zeros.</summary>
        public int Left { get; private set; }

        public BackwardBits(ReadOnlySpan<byte> data)
        {
            Check(data.Length > 0 && data[^1] != 0);
            _data = data;
            Left = (data.Length - 1) * 8 + BitOperations.Log2(data[^1]);
        }

        public readonly int Peek(int count)
        {
            if (count == 0) return 0;
            var from = Left - count;
            if (from < 0) return Left <= 0 ? 0 : (int)(Load(0) & (1ul << Left) - 1) << -from;
            return (int)(Load(from >> 3) >> (from & 7) & (1ul << count) - 1);
        }

        private readonly ulong Load(int at)
        {
            if (at + 8 <= _data.Length) return BinaryPrimitives.ReadUInt64LittleEndian(_data[at..]);
            ulong value = 0;
            for (var i = _data.Length - 1; i >= at; i--) value = value << 8 | _data[i];
            return value;
        }

        public int Read(int count)
        {
            var value = Peek(count);
            Left -= count;
            return value;
        }

        public void Skip(int count) => Left -= count;
    }
}
