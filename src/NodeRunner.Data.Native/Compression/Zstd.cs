using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using NodeRunner.Data.FileSystem;

namespace NodeRunner.Data.Native.Compression;

// Zstandard decompression (RFC 8878): frames and skippable frames, raw / RLE / compressed blocks, Huffman-coded
// literals, FSE-coded sequences, content checksum. Dictionaries are not supported.
public static class Zstd
{
    public const uint FrameMagic = 0xFD2FB528;
    private const uint SkippableMagic = 0x184D2A50;
    private const int MaxBlockSize = 128 * 1024;
    // Fast copies move 16 bytes at a time and may run up to 15 bytes past their end.
    private const int CopySlack = 16;

    public static bool IsFrame(ReadOnlySpan<byte> data) =>
        data.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(data) == FrameMagic;

    // Decompresses every frame of the input, one after the other. The size hint only sizes the first buffer.
    public static byte[] Decompress(ReadOnlySpan<byte> input, long max, string what, long sizeHint = 0)
    {
        var output = new Output(sizeHint, max, what);
        byte[] literals = ArrayPool<byte>.Shared.Rent(MaxBlockSize + CopySlack);
        try
        {
            Decode(input, output, literals);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(literals);
        }
        return output.ToArray();
    }

    private static void Decode(ReadOnlySpan<byte> input, Output output, byte[] literals)
    {
        int pos = 0;
        while (pos < input.Length)
        {
            if (input.Length - pos < 4)
            {
                if (input[pos..].ContainsAnyExcept((byte)0))
                    throw Bad("fin de flux");
                break;
            }
            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(input[pos..]);
            if ((magic & 0xFFFFFFF0) == SkippableMagic)
            {
                if (input.Length - pos < 8)
                    throw Bad("trame ignorée tronquée");
                long next = pos + 8L + BinaryPrimitives.ReadUInt32LittleEndian(input[(pos + 4)..]);
                if (next > input.Length)
                    throw Bad("trame ignorée tronquée");
                pos = (int)next;
                continue;
            }
            if (magic != FrameMagic)
            {
                // Padding after the last frame.
                if (pos > 0 && !input[pos..].ContainsAnyExcept((byte)0))
                    break;
                throw Bad("signature");
            }
            pos = new Frame(output, literals).Decode(input, pos + 4);
        }
    }

    internal static InvalidDataException Bad(string what) => new($"données zstd invalides ({what})");

    // Copies 16 bytes at a time: both sides must have CopySlack bytes of room after the copied length.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FastCopy(ref byte source, ref byte destination, int length)
    {
        nuint offset = 0;
        do
        {
            Vector128.LoadUnsafe(ref source, offset).StoreUnsafe(ref destination, offset);
            offset += 16;
        }
        while ((int)offset < length);
    }

    // Decompressed bytes so far; matches copy from them.
    private sealed class Output(long sizeHint, long max, string what)
    {
        private byte[] _data = GC.AllocateUninitializedArray<byte>((int)Math.Clamp(sizeHint, 0, Math.Min(max, Array.MaxLength)));
        public int Length;

        public byte[] Buffer => _data;

        public void Reserve(long size)
        {
            if (size > _data.Length - Length)
                Grow(size);
        }

        private void Grow(long size)
        {
            long needed = Length + size;
            if (needed > max)
                throw ReadLimits.TooLarge(what, max);
            long capacity = Math.Min(Math.Min(Math.Max(needed, (long)_data.Length * 2), max), Array.MaxLength);
            if (capacity < needed)
                throw ReadLimits.TooLarge(what, max);
            var data = GC.AllocateUninitializedArray<byte>((int)capacity);
            _data.AsSpan(0, Length).CopyTo(data);
            _data = data;
        }

        public void Append(ReadOnlySpan<byte> bytes)
        {
            Reserve(bytes.Length);
            bytes.CopyTo(_data.AsSpan(Length));
            Length += bytes.Length;
        }

        public void Fill(byte value, int count)
        {
            Reserve(count);
            _data.AsSpan(Length, count).Fill(value);
            Length += count;
        }

        // Copies a match; when the distance is shorter than the length the copied bytes repeat.
        public void Match(long distance, int length, int frameStart)
        {
            if (distance <= 0 || distance > Length - frameStart)
                throw Bad("distance");
            Reserve(length);
            int src = Length - (int)distance;
            while (length > 0)
            {
                int chunk = (int)Math.Min(length, distance);
                _data.AsSpan(src, chunk).CopyTo(_data.AsSpan(Length));
                Length += chunk;
                src += chunk;
                length -= chunk;
            }
        }

        public byte[] ToArray()
        {
            if (Length == _data.Length)
                return _data;
            Array.Resize(ref _data, Length);
            return _data;
        }
    }

    private sealed class Frame(Output output, byte[] literals)
    {
        private readonly long[] _repeats = [1, 4, 8];
        private readonly HuffmanTable _huffmanTable = new();
        private readonly FseTable _scratch = new(512);
        private readonly SequenceTable _ownLiteralLengths = new(), _ownOffsets = new(), _ownMatchLengths = new();
        private bool _hasHuffman;
        private SequenceTable? _literalLengths, _offsets, _matchLengths;
        private int _start;
        private bool _knownSize;

        public int Decode(ReadOnlySpan<byte> input, int pos)
        {
            if (pos >= input.Length)
                throw Bad("en-tête de trame");
            int descriptor = input[pos++];
            int contentSizeFlag = descriptor >> 6;
            bool singleSegment = (descriptor & 0x20) != 0;
            bool checksum = (descriptor & 0x04) != 0;
            int dictionaryFlag = descriptor & 3;
            if ((descriptor & 0x08) != 0)
                throw Bad("bit réservé");
            if (!singleSegment)
                pos++; // window descriptor: the whole output stays available, so the window size is not needed
            int dictionarySize = dictionaryFlag == 3 ? 4 : dictionaryFlag;
            if (pos + dictionarySize > input.Length)
                throw Bad("en-tête de trame");
            for (int i = 0; i < dictionarySize; i++)
                if (input[pos + i] != 0)
                    throw new InvalidDataException("données zstd avec dictionnaire : non prises en charge");
            pos += dictionarySize;

            int sizeBytes = contentSizeFlag switch { 0 => singleSegment ? 1 : 0, 1 => 2, 2 => 4, _ => 8 };
            if (pos + sizeBytes > input.Length)
                throw Bad("en-tête de trame");
            long contentSize = -1;
            switch (sizeBytes)
            {
                case 1: contentSize = input[pos]; break;
                case 2: contentSize = BinaryPrimitives.ReadUInt16LittleEndian(input[pos..]) + 256; break;
                case 4: contentSize = BinaryPrimitives.ReadUInt32LittleEndian(input[pos..]); break;
                case 8:
                    ulong size = BinaryPrimitives.ReadUInt64LittleEndian(input[pos..]);
                    contentSize = size > long.MaxValue ? long.MaxValue : (long)size;
                    break;
            }
            pos += sizeBytes;

            _start = output.Length;
            _knownSize = contentSize >= 0;
            if (_knownSize)
                output.Reserve(contentSize);

            bool last;
            do
            {
                if (pos + 3 > input.Length)
                    throw Bad("en-tête de bloc");
                int header = input[pos] | input[pos + 1] << 8 | input[pos + 2] << 16;
                pos += 3;
                last = (header & 1) != 0;
                int type = (header >> 1) & 3;
                int size = header >> 3;
                switch (type)
                {
                    case 0:
                        if (size > MaxBlockSize || pos + size > input.Length)
                            throw Bad("bloc brut");
                        output.Append(input.Slice(pos, size));
                        pos += size;
                        break;
                    case 1:
                        if (size > MaxBlockSize || pos >= input.Length)
                            throw Bad("bloc répété");
                        output.Fill(input[pos], size);
                        pos++;
                        break;
                    case 2:
                        if (size > MaxBlockSize || pos + size > input.Length)
                            throw Bad("bloc compressé");
                        DecodeBlock(input.Slice(pos, size));
                        pos += size;
                        break;
                    default:
                        throw Bad("type de bloc");
                }
            }
            while (!last);

            if (_knownSize && output.Length - _start != contentSize)
                throw Bad("taille du contenu");
            if (checksum)
            {
                if (pos + 4 > input.Length)
                    throw Bad("somme de contrôle");
                uint expected = BinaryPrimitives.ReadUInt32LittleEndian(input[pos..]);
                if ((uint)XxHash64.Hash(output.Buffer.AsSpan(_start, output.Length - _start)) != expected)
                    throw Bad("somme de contrôle");
                pos += 4;
            }
            return pos;
        }

        private void DecodeBlock(ReadOnlySpan<byte> block)
        {
            int pos = DecodeLiterals(block, out int literalCount);
            if (pos >= block.Length)
                throw Bad("séquences");
            int first = block[pos++];
            int count;
            if (first < 128)
                count = first;
            else if (first < 255)
            {
                if (pos >= block.Length)
                    throw Bad("séquences");
                count = ((first - 128) << 8) + block[pos++];
            }
            else
            {
                if (pos + 2 > block.Length)
                    throw Bad("séquences");
                count = block[pos] + (block[pos + 1] << 8) + 0x7F00;
                pos += 2;
            }
            if (count == 0)
            {
                if (pos != block.Length)
                    throw Bad("séquences");
                output.Append(literals.AsSpan(0, literalCount));
                return;
            }

            if (pos >= block.Length)
                throw Bad("séquences");
            int modes = block[pos++];
            if ((modes & 3) != 0)
                throw Bad("modes des séquences");
            _literalLengths = ReadTable(block, ref pos, modes >> 6, _literalLengths, _ownLiteralLengths,
                SequenceKind.LiteralLength);
            _offsets = ReadTable(block, ref pos, (modes >> 4) & 3, _offsets, _ownOffsets, SequenceKind.Offset);
            _matchLengths = ReadTable(block, ref pos, (modes >> 2) & 3, _matchLengths, _ownMatchLengths,
                SequenceKind.MatchLength);
            // Without a known content size the buffer grows by whole blocks so that fast copies have room.
            if (!_knownSize)
                output.Reserve(MaxBlockSize + CopySlack);
            ExecuteSequences(block[pos..], count, literalCount);
        }

        private SequenceTable ReadTable(ReadOnlySpan<byte> block, ref int pos, int mode, SequenceTable? previous,
            SequenceTable own, SequenceKind kind)
        {
            switch (mode)
            {
                case 0:
                    return SequenceTable.Predefined(kind);
                case 1:
                    if (pos >= block.Length || block[pos] > SequenceTable.MaxSymbol(kind))
                        throw Bad("table répétée");
                    _scratch.SetSingle(block[pos++]);
                    return own.Fill(_scratch, kind);
                case 2:
                    pos += _scratch.Read(block[pos..], SequenceTable.MaxSymbol(kind), SequenceTable.MaxLog(kind));
                    return own.Fill(_scratch, kind);
                default:
                    return previous ?? throw Bad("table précédente absente");
            }
        }

        private void ExecuteSequences(ReadOnlySpan<byte> stream, int count, int literalCount)
        {
            // A state is always below its table size (Next plus its bits stays inside the table), so lookups go unchecked.
            ref var llTable = ref MemoryMarshal.GetArrayDataReference(_literalLengths!.Entries);
            ref var ofTable = ref MemoryMarshal.GetArrayDataReference(_offsets!.Entries);
            ref var mlTable = ref MemoryMarshal.GetArrayDataReference(_matchLengths!.Entries);
            var bits = new BackwardBits(stream);
            int llState = (int)bits.Read(_literalLengths.Log);
            int ofState = (int)bits.Read(_offsets.Log);
            bits.Reload();
            int mlState = (int)bits.Read(_matchLengths.Log);

            ref byte lits = ref MemoryMarshal.GetArrayDataReference(literals);
            byte[] data = output.Buffer;
            int length = output.Length;
            int literal = 0;
            long rep0 = _repeats[0], rep1 = _repeats[1], rep2 = _repeats[2];
            for (int i = 0; i < count; i++)
            {
                var of = Unsafe.Add(ref ofTable, ofState);
                var ll = Unsafe.Add(ref llTable, llState);
                var ml = Unsafe.Add(ref mlTable, mlState);

                bits.Reload();
                long offsetValue = of.Value + (long)bits.Read(of.Extra);
                bits.ReloadAbove(30);
                int matchLength = (int)(ml.Value + bits.Read(ml.Extra));
                int literalLength = (int)(ll.Value + bits.Read(ll.Extra));
                if (i != count - 1)
                {
                    bits.ReloadAbove(38);
                    llState = ll.Next + (int)bits.Read(ll.Bits);
                    mlState = ml.Next + (int)bits.Read(ml.Bits);
                    ofState = of.Next + (int)bits.Read(of.Bits);
                }

                long distance;
                if (offsetValue > 3)
                {
                    distance = offsetValue - 3;
                    rep2 = rep1;
                    rep1 = rep0;
                    rep0 = distance;
                }
                else
                {
                    int index = (int)offsetValue + (literalLength == 0 ? 1 : 0);
                    if (index == 1)
                        distance = rep0;
                    else
                    {
                        distance = index switch { 2 => rep1, 3 => rep2, _ => rep0 - 1 };
                        if (index != 2)
                            rep2 = rep1;
                        rep1 = rep0;
                        rep0 = distance;
                    }
                }

                if (literalLength > literalCount - literal)
                    throw Bad("littéraux");
                if (distance <= 0 || distance > length + literalLength - _start)
                    throw Bad("distance");
                if ((long)length + literalLength + matchLength + CopySlack <= data.Length)
                {
                    ref byte destination = ref MemoryMarshal.GetArrayDataReference(data);
                    if (literalLength > 0)
                        FastCopy(ref Unsafe.Add(ref lits, literal), ref Unsafe.Add(ref destination, length), literalLength);
                    literal += literalLength;
                    length += literalLength;
                    int d = (int)distance;
                    if (d >= 16)
                        FastCopy(ref Unsafe.Add(ref destination, length - d), ref Unsafe.Add(ref destination, length), matchLength);
                    else
                    {
                        // Short distance: the first 16 bytes one by one, then the pattern repeats every d2 >= 16 bytes.
                        int head = Math.Min(matchLength, 16);
                        for (int k = 0; k < head; k++)
                            data[length + k] = data[length - d + k];
                        if (matchLength > 16)
                        {
                            int d2 = d * ((16 + d - 1) / d);
                            FastCopy(ref Unsafe.Add(ref destination, length + 16 - d2), ref Unsafe.Add(ref destination, length + 16),
                                matchLength - 16);
                        }
                    }
                    length += matchLength;
                }
                else
                {
                    output.Length = length;
                    output.Append(literals.AsSpan(literal, literalLength));
                    literal += literalLength;
                    output.Match(distance, matchLength, _start);
                    data = output.Buffer;
                    length = output.Length;
                }
            }
            output.Length = length;
            _repeats[0] = rep0;
            _repeats[1] = rep1;
            _repeats[2] = rep2;
            bits.Reload();
            if (!bits.Finished)
                throw Bad("fin des séquences");
            output.Append(literals.AsSpan(literal, literalCount - literal));
        }

        // Literals section: returns the bytes it takes in the block.
        private int DecodeLiterals(ReadOnlySpan<byte> block, out int count)
        {
            if (block.IsEmpty)
                throw Bad("littéraux");
            int b0 = block[0];
            int type = b0 & 3;
            int format = (b0 >> 2) & 3;
            if (type <= 1)
            {
                int header;
                if ((format & 1) == 0)
                {
                    count = b0 >> 3;
                    header = 1;
                }
                else if (format == 1)
                {
                    if (block.Length < 2)
                        throw Bad("littéraux");
                    count = (b0 >> 4) + (block[1] << 4);
                    header = 2;
                }
                else
                {
                    if (block.Length < 3)
                        throw Bad("littéraux");
                    count = (b0 >> 4) + (block[1] << 4) + (block[2] << 12);
                    header = 3;
                }
                if (count > MaxBlockSize)
                    throw Bad("littéraux");
                if (type == 0)
                {
                    if (header + count > block.Length)
                        throw Bad("littéraux");
                    block.Slice(header, count).CopyTo(literals);
                    return header + count;
                }
                if (header >= block.Length)
                    throw Bad("littéraux");
                literals.AsSpan(0, count).Fill(block[header]);
                return header + 1;
            }

            int size, compressed, headerSize;
            switch (format)
            {
                case 0:
                case 1:
                    if (block.Length < 3)
                        throw Bad("littéraux");
                    int h3 = block[0] | block[1] << 8 | block[2] << 16;
                    size = (h3 >> 4) & 0x3FF;
                    compressed = (h3 >> 14) & 0x3FF;
                    headerSize = 3;
                    break;
                case 2:
                    if (block.Length < 4)
                        throw Bad("littéraux");
                    uint h4 = BinaryPrimitives.ReadUInt32LittleEndian(block);
                    size = (int)((h4 >> 4) & 0x3FFF);
                    compressed = (int)((h4 >> 18) & 0x3FFF);
                    headerSize = 4;
                    break;
                default:
                    if (block.Length < 5)
                        throw Bad("littéraux");
                    ulong h5 = BinaryPrimitives.ReadUInt32LittleEndian(block) | (ulong)block[4] << 32;
                    size = (int)((h5 >> 4) & 0x3FFFF);
                    compressed = (int)((h5 >> 22) & 0x3FFFF);
                    headerSize = 5;
                    break;
            }
            if (size > MaxBlockSize || headerSize + compressed > block.Length)
                throw Bad("littéraux");
            var data = block.Slice(headerSize, compressed);
            if (type == 2)
            {
                data = data[_huffmanTable.Read(data, _scratch)..];
                _hasHuffman = true;
            }
            else if (!_hasHuffman)
                throw Bad("table de Huffman précédente absente");
            var huffman = _huffmanTable;
            var target = literals.AsSpan(0, size);
            if (format == 0)
                huffman.Decode(data, target);
            else
            {
                if (data.Length < 6)
                    throw Bad("littéraux");
                int s1 = BinaryPrimitives.ReadUInt16LittleEndian(data);
                int s2 = BinaryPrimitives.ReadUInt16LittleEndian(data[2..]);
                int s3 = BinaryPrimitives.ReadUInt16LittleEndian(data[4..]);
                int s4 = data.Length - 6 - s1 - s2 - s3;
                int part = (size + 3) / 4;
                if (s4 <= 0 || size < 3 * part)
                    throw Bad("littéraux");
                var streams = data[6..];
                huffman.DecodeFour(streams[..s1], streams.Slice(s1, s2), streams.Slice(s1 + s2, s3), streams[(s1 + s2 + s3)..],
                    target, part);
            }
            count = size;
            return headerSize + compressed;
        }
    }

    // Bit stream read backwards from its last byte, whose highest set bit only marks where the stream starts. Reading
    // past the beginning gives zeros (and sets Overflowed).
    internal ref struct BackwardBits
    {
        private readonly ReadOnlySpan<byte> _data;
        private readonly int _limit;
        private int _position;
        private ulong _bits;
        private int _consumed;

        public BackwardBits(ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty || data[^1] == 0)
                throw Bad("flux de bits");
            _data = data;
            if (data.Length >= 8)
            {
                _position = data.Length - 8;
                _bits = BinaryPrimitives.ReadUInt64LittleEndian(data[_position..]);
                _limit = 64;
            }
            else
            {
                ulong value = 0;
                for (int i = 0; i < data.Length; i++)
                    value |= (ulong)data[i] << (8 * i);
                int padding = 8 * (8 - data.Length);
                _bits = value << padding;
                _limit = 64 - padding;
            }
            _consumed = BitOperations.LeadingZeroCount((uint)data[^1]) - 24 + 1;
        }

        public readonly bool Overflowed => _position == 0 && _consumed > _limit;

        public readonly bool Finished => _position == 0 && _consumed == _limit;

        // At most 57 bits after a reload; a count of 0 gives 0. Past 64 consumed bits (a damaged stream, caught by
        // Finished or Overflowed) the value is meaningless but still holds in count bits.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly ulong Peek(int count) => ((_bits << _consumed) >> 1) >> (63 - count);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Skip(int count) => _consumed += count;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ulong Read(int count)
        {
            ulong value = Peek(count);
            _consumed += count;
            return value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ReloadAbove(int consumed)
        {
            if (_consumed > consumed)
                Reload();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Reload()
        {
            if (_position == 0 || _consumed < 8)
                return;
            int bytes = Math.Min(_consumed >> 3, _position);
            _position -= bytes;
            _consumed -= bytes * 8;
            _bits = BinaryPrimitives.ReadUInt64LittleEndian(_data[_position..]);
        }
    }

    // Finite State Entropy decoding table, refilled in place.
    internal sealed class FseTable(int capacity)
    {
        public int Log;
        public readonly byte[] Symbols = new byte[capacity];
        public readonly byte[] Bits = new byte[capacity];
        public readonly ushort[] Baselines = new ushort[capacity];

        public void SetSingle(byte symbol)
        {
            Log = 0;
            Symbols[0] = symbol;
            Bits[0] = 0;
            Baselines[0] = 0;
        }

        // Table description (normalized counts); returns the bytes it takes.
        public int Read(ReadOnlySpan<byte> data, int maxSymbol, int maxLog)
        {
            Span<short> counts = stackalloc short[256];
            int bit = 0;
            int log = (int)(Peek(data, bit) & 0xF) + 5;
            bit += 4;
            if (log > maxLog || 1 << log > Symbols.Length)
                throw Bad("précision de table");
            int remaining = (1 << log) + 1;
            int threshold = 1 << log;
            int bitCount = log + 1;
            int symbol = 0;
            bool previousZero = false;
            while (remaining > 1 && symbol <= maxSymbol)
            {
                if (previousZero)
                {
                    int end = symbol;
                    int repeat;
                    do
                    {
                        repeat = (int)(Peek(data, bit) & 3);
                        bit += 2;
                        end += repeat;
                    }
                    while (repeat == 3);
                    if (end > maxSymbol)
                        throw Bad("table");
                    while (symbol < end)
                        counts[symbol++] = 0;
                    if (bit > data.Length * 8)
                        throw Bad("table");
                }
                int max = 2 * threshold - 1 - remaining;
                ulong value = Peek(data, bit);
                int count;
                if ((int)(value & (uint)(threshold - 1)) < max)
                {
                    count = (int)(value & (uint)(threshold - 1));
                    bit += bitCount - 1;
                }
                else
                {
                    count = (int)(value & (uint)(2 * threshold - 1));
                    if (count >= threshold)
                        count -= max;
                    bit += bitCount;
                }
                count--;
                remaining -= Math.Abs(count);
                counts[symbol++] = (short)count;
                previousZero = count == 0;
                while (remaining < threshold)
                {
                    bitCount--;
                    threshold >>= 1;
                }
                if (bit > data.Length * 8)
                    throw Bad("table");
            }
            if (remaining != 1)
                throw Bad("table");
            Build(counts[..symbol], log);
            return (bit + 7) >> 3;
        }

        public void Build(ReadOnlySpan<short> counts, int log)
        {
            int size = 1 << log;
            if (size > Symbols.Length)
                throw Bad("table");
            Log = log;
            Span<ushort> next = stackalloc ushort[256];
            int high = size - 1;
            for (int s = 0; s < counts.Length; s++)
            {
                if (counts[s] == -1)
                {
                    if (high < 0)
                        throw Bad("table");
                    Symbols[high--] = (byte)s;
                    next[s] = 1;
                }
                else
                    next[s] = (ushort)Math.Max((short)0, counts[s]);
            }
            int position = 0;
            int step = (size >> 1) + (size >> 3) + 3;
            int mask = size - 1;
            for (int s = 0; s < counts.Length; s++)
                for (int i = 0; i < counts[s]; i++)
                {
                    Symbols[position] = (byte)s;
                    do
                        position = (position + step) & mask;
                    while (position > high);
                }
            if (position != 0)
                throw Bad("table");
            for (int u = 0; u < size; u++)
            {
                int state = next[Symbols[u]]++;
                int bits = log - (31 - BitOperations.LeadingZeroCount((uint)state));
                Bits[u] = (byte)bits;
                Baselines[u] = (ushort)((state << bits) - size);
            }
        }

        // Bits from a forward, least significant bit first stream; zeros past its end.
        private static ulong Peek(ReadOnlySpan<byte> data, int bit)
        {
            int index = bit >> 3;
            ulong value;
            if (index + 8 <= data.Length)
                value = BinaryPrimitives.ReadUInt64LittleEndian(data[index..]);
            else
            {
                value = 0;
                for (int i = 0; index + i < data.Length && i < 8; i++)
                    value |= (ulong)data[index + i] << (8 * i);
            }
            return value >> (bit & 7);
        }
    }

    private enum SequenceKind { LiteralLength, Offset, MatchLength }

    // FSE table of one sequence field with, for each state, the value it codes and its extra bits.
    private sealed class SequenceTable
    {
        public readonly record struct Entry(uint Value, ushort Next, byte Bits, byte Extra);

        public int Log;
        public readonly Entry[] Entries = new Entry[512];

        private static readonly uint[] LiteralLengthBase =
        [
            0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 18, 20, 22, 24, 28, 32, 40, 48, 64, 128, 256, 512,
            1024, 2048, 4096, 8192, 16384, 32768, 65536,
        ];

        private static readonly byte[] LiteralLengthBits =
            [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 3, 3, 4, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16];

        private static readonly uint[] MatchLengthBase =
        [
            3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32,
            33, 34, 35, 37, 39, 41, 43, 47, 51, 59, 67, 83, 99, 131, 259, 515, 1027, 2051, 4099, 8195, 16387, 32771, 65539,
        ];

        private static readonly byte[] MatchLengthBits =
        [
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2,
            3, 3, 4, 4, 5, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16,
        ];

        private static readonly Lazy<SequenceTable> LiteralLengths = new(() => Predefine(
        [
            4, 3, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 1, 1, 1, 2, 2, 2, 2, 2, 2, 2, 2, 2, 3, 2, 1, 1, 1, 1, 1, -1, -1, -1, -1,
        ], 6, SequenceKind.LiteralLength));

        private static readonly Lazy<SequenceTable> MatchLengths = new(() => Predefine(
        [
            1, 4, 3, 2, 2, 2, 2, 2, 2, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1,
            1, 1, 1, 1, 1, 1, 1, 1, -1, -1, -1, -1, -1, -1, -1,
        ], 6, SequenceKind.MatchLength));

        private static readonly Lazy<SequenceTable> Offsets = new(() => Predefine(
            [1, 1, 1, 1, 1, 1, 2, 2, 2, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, -1, -1, -1, -1, -1], 5,
            SequenceKind.Offset));

        public static int MaxSymbol(SequenceKind kind) => kind switch
        {
            SequenceKind.LiteralLength => 35,
            SequenceKind.MatchLength => 52,
            _ => 31,
        };

        public static int MaxLog(SequenceKind kind) => kind == SequenceKind.Offset ? 8 : 9;

        public static SequenceTable Predefined(SequenceKind kind) => kind switch
        {
            SequenceKind.LiteralLength => LiteralLengths.Value,
            SequenceKind.MatchLength => MatchLengths.Value,
            _ => Offsets.Value,
        };

        private static SequenceTable Predefine(short[] counts, int log, SequenceKind kind)
        {
            var fse = new FseTable(1 << log);
            fse.Build(counts, log);
            return new SequenceTable().Fill(fse, kind);
        }

        public SequenceTable Fill(FseTable fse, SequenceKind kind)
        {
            var entries = Entries;
            int size = 1 << fse.Log;
            for (int i = 0; i < size; i++)
            {
                int symbol = fse.Symbols[i];
                (uint value, byte extra) = kind switch
                {
                    SequenceKind.LiteralLength => (LiteralLengthBase[symbol], LiteralLengthBits[symbol]),
                    SequenceKind.MatchLength => (MatchLengthBase[symbol], MatchLengthBits[symbol]),
                    _ => (1u << symbol, (byte)symbol),
                };
                entries[i] = new Entry(value, fse.Baselines[i], fse.Bits[i], extra);
            }
            Log = fse.Log;
            return this;
        }
    }

    internal sealed class HuffmanTable
    {
        private const int MaxBits = 11;
        private int _bits;
        // Symbol in the low byte, code length in the high byte.
        private readonly ushort[] _entries = new ushort[1 << MaxBits];

        // Tree description; returns the bytes it takes.
        public int Read(ReadOnlySpan<byte> data, FseTable fse)
        {
            int used;
            if (data.IsEmpty)
                throw Bad("arbre de Huffman");
            Span<byte> weights = stackalloc byte[256];
            int count;
            int header = data[0];
            if (header < 128)
            {
                if (1 + header > data.Length)
                    throw Bad("arbre de Huffman");
                var compressed = data.Slice(1, header);
                int tableSize = fse.Read(compressed, 255, 6);
                if (tableSize >= compressed.Length)
                    throw Bad("arbre de Huffman");
                var bits = new BackwardBits(compressed[tableSize..]);
                int state1 = (int)bits.Read(fse.Log);
                int state2 = (int)bits.Read(fse.Log);
                bits.Reload();
                count = 0;
                while (true)
                {
                    if (count >= 254)
                        throw Bad("arbre de Huffman");
                    weights[count++] = fse.Symbols[state1];
                    state1 = fse.Baselines[state1] + (int)bits.Read(fse.Bits[state1]);
                    bits.Reload();
                    if (bits.Overflowed)
                    {
                        weights[count++] = fse.Symbols[state2];
                        break;
                    }
                    weights[count++] = fse.Symbols[state2];
                    state2 = fse.Baselines[state2] + (int)bits.Read(fse.Bits[state2]);
                    bits.Reload();
                    if (bits.Overflowed)
                    {
                        weights[count++] = fse.Symbols[state1];
                        break;
                    }
                }
                used = 1 + header;
            }
            else
            {
                count = header - 127;
                used = 1 + (count + 1) / 2;
                if (used > data.Length)
                    throw Bad("arbre de Huffman");
                for (int i = 0; i < count; i++)
                {
                    int b = data[1 + i / 2];
                    weights[i] = (byte)((i & 1) == 0 ? b >> 4 : b & 0xF);
                }
            }

            int total = 0;
            for (int i = 0; i < count; i++)
            {
                if (weights[i] > MaxBits)
                    throw Bad("arbre de Huffman");
                if (weights[i] > 0)
                    total += 1 << (weights[i] - 1);
            }
            if (total == 0)
                throw Bad("arbre de Huffman");
            int maxBits = 32 - BitOperations.LeadingZeroCount((uint)total);
            int rest = (1 << maxBits) - total;
            if (maxBits > MaxBits || !BitOperations.IsPow2(rest))
                throw Bad("arbre de Huffman");
            weights[count++] = (byte)(BitOperations.Log2((uint)rest) + 1);

            _bits = maxBits;
            Span<int> start = stackalloc int[MaxBits + 2];
            Span<int> perWeight = stackalloc int[MaxBits + 2];
            for (int i = 0; i < count; i++)
                perWeight[weights[i]]++;
            int next = 0;
            for (int w = 1; w <= maxBits; w++)
            {
                start[w] = next;
                next += perWeight[w] << (w - 1);
            }
            for (int s = 0; s < count; s++)
            {
                int w = weights[s];
                if (w == 0)
                    continue;
                int length = 1 << (w - 1);
                _entries.AsSpan(start[w], length).Fill((ushort)(s | (maxBits + 1 - w) << 8));
                start[w] += length;
            }
            return used;
        }

        public void Decode(ReadOnlySpan<byte> stream, Span<byte> output)
        {
            var bits = new BackwardBits(stream);
            DecodeRest(ref bits, output, 0);
        }

        // Four streams decoded side by side; the first three hold `part` symbols, the last one the rest.
        public void DecodeFour(ReadOnlySpan<byte> s1, ReadOnlySpan<byte> s2, ReadOnlySpan<byte> s3, ReadOnlySpan<byte> s4,
            Span<byte> output, int part)
        {
            var b1 = new BackwardBits(s1);
            var b2 = new BackwardBits(s2);
            var b3 = new BackwardBits(s3);
            var b4 = new BackwardBits(s4);
            var o1 = output[..part];
            var o2 = output.Slice(part, part);
            var o3 = output.Slice(2 * part, part);
            var o4 = output[(3 * part)..];
            ref ushort entries = ref MemoryMarshal.GetArrayDataReference(_entries);
            int bitCount = _bits;
            int i = 0;
            for (; i + 4 <= o4.Length; i += 4)
            {
                b1.Reload();
                b2.Reload();
                b3.Reload();
                b4.Reload();
                for (int k = 0; k < 4; k++)
                {
                    int e1 = Unsafe.Add(ref entries, (int)b1.Peek(bitCount));
                    int e2 = Unsafe.Add(ref entries, (int)b2.Peek(bitCount));
                    int e3 = Unsafe.Add(ref entries, (int)b3.Peek(bitCount));
                    int e4 = Unsafe.Add(ref entries, (int)b4.Peek(bitCount));
                    b1.Skip(e1 >> 8);
                    b2.Skip(e2 >> 8);
                    b3.Skip(e3 >> 8);
                    b4.Skip(e4 >> 8);
                    o1[i + k] = (byte)e1;
                    o2[i + k] = (byte)e2;
                    o3[i + k] = (byte)e3;
                    o4[i + k] = (byte)e4;
                }
            }
            DecodeRest(ref b1, o1, i);
            DecodeRest(ref b2, o2, i);
            DecodeRest(ref b3, o3, i);
            DecodeRest(ref b4, o4, i);
        }

        private void DecodeRest(ref BackwardBits bits, Span<byte> output, int i)
        {
            ref ushort entries = ref MemoryMarshal.GetArrayDataReference(_entries);
            int bitCount = _bits;
            // Four symbols of at most 11 bits fit between two reloads.
            for (; i + 4 <= output.Length; i += 4)
            {
                bits.Reload();
                for (int k = 0; k < 4; k++)
                {
                    int e = Unsafe.Add(ref entries, (int)bits.Peek(bitCount));
                    bits.Skip(e >> 8);
                    output[i + k] = (byte)e;
                }
            }
            bits.Reload();
            for (; i < output.Length; i++)
            {
                int e = Unsafe.Add(ref entries, (int)bits.Peek(bitCount));
                bits.Skip(e >> 8);
                output[i] = (byte)e;
            }
            bits.Reload();
            if (!bits.Finished)
                throw Bad("flux de Huffman");
        }
    }
}

// XXH64, used by the zstd content checksum.
internal static class XxHash64
{
    private const ulong P1 = 0x9E3779B185EBCA87;
    private const ulong P2 = 0xC2B2AE3D27D4EB4F;
    private const ulong P3 = 0x165667B19E3779F9;
    private const ulong P4 = 0x85EBCA77C2B2AE63;
    private const ulong P5 = 0x27D4EB2F165667C5;

    public static ulong Hash(ReadOnlySpan<byte> data, ulong seed = 0)
    {
        int length = data.Length;
        ulong h;
        if (data.Length >= 32)
        {
            ulong v1 = seed + P1 + P2, v2 = seed + P2, v3 = seed, v4 = seed - P1;
            while (data.Length >= 32)
            {
                v1 = Round(v1, BinaryPrimitives.ReadUInt64LittleEndian(data));
                v2 = Round(v2, BinaryPrimitives.ReadUInt64LittleEndian(data[8..]));
                v3 = Round(v3, BinaryPrimitives.ReadUInt64LittleEndian(data[16..]));
                v4 = Round(v4, BinaryPrimitives.ReadUInt64LittleEndian(data[24..]));
                data = data[32..];
            }
            h = BitOperations.RotateLeft(v1, 1) + BitOperations.RotateLeft(v2, 7) + BitOperations.RotateLeft(v3, 12) +
                BitOperations.RotateLeft(v4, 18);
            h = Merge(h, v1);
            h = Merge(h, v2);
            h = Merge(h, v3);
            h = Merge(h, v4);
        }
        else
            h = seed + P5;
        h += (ulong)length;
        while (data.Length >= 8)
        {
            h ^= Round(0, BinaryPrimitives.ReadUInt64LittleEndian(data));
            h = BitOperations.RotateLeft(h, 27) * P1 + P4;
            data = data[8..];
        }
        if (data.Length >= 4)
        {
            h ^= BinaryPrimitives.ReadUInt32LittleEndian(data) * P1;
            h = BitOperations.RotateLeft(h, 23) * P2 + P3;
            data = data[4..];
        }
        foreach (byte b in data)
        {
            h ^= b * P5;
            h = BitOperations.RotateLeft(h, 11) * P1;
        }
        h ^= h >> 33;
        h *= P2;
        h ^= h >> 29;
        h *= P3;
        h ^= h >> 32;
        return h;
    }

    private static ulong Round(ulong acc, ulong input) => BitOperations.RotateLeft(acc + input * P2, 31) * P1;

    private static ulong Merge(ulong acc, ulong value) => (acc ^ Round(0, value)) * P1 + P4;
}
