namespace Vault.Core;

/// <summary>
/// A DEFLATE (RFC 1951) decoder that takes its input in pieces, as the response arrives. libcurl uses zlib for
/// this; the rules for what is a valid stream are zlib's. Decoded bytes go to the sink in pieces of at most
/// 16384 bytes, the size of libcurl's decoding buffer. Invalid data is CURLE_BAD_CONTENT_ENCODING.
/// </summary>
internal sealed class TransportInflater : IDisposable
{
    private const int WindowSize = 32768;
    private const int OutputSize = 16384;

    private static readonly short[] LengthBase =
        [3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258];
    private static readonly short[] LengthExtra =
        [0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0];
    private static readonly short[] DistanceBase =
        [1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193, 257, 385, 513, 769, 1025, 1537, 2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577];
    private static readonly short[] DistanceExtra =
        [0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13];
    private static readonly byte[] CodeLengthOrder = [16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15];
    private static readonly Huffman FixedLiterals = BuildFixedLiterals();
    private static readonly Huffman FixedDistances = BuildFixedDistances();

    /// <summary>A canonical Huffman code: the number of codes of each length, and the symbols in code order.</summary>
    private sealed class Huffman(int symbols)
    {
        public readonly short[] Count = new short[16];
        public readonly short[] Symbol = new short[symbols];

        /// <summary>
        /// Returns 0 for a complete code, a negative number for an over-subscribed one and a positive number
        /// for an incomplete one.
        /// </summary>
        public int Construct(ReadOnlySpan<short> lengths)
        {
            Array.Clear(Count);
            foreach (var length in lengths) Count[length]++;
            if (Count[0] == lengths.Length) return 0; // No codes at all: complete, and every use of it fails.
            var left = 1;
            for (var length = 1; length <= 15; length++)
            {
                left <<= 1;
                left -= Count[length];
                if (left < 0) return left;
            }
            Span<short> offsets = stackalloc short[16];
            offsets[1] = 0;
            for (var length = 1; length < 15; length++) offsets[length + 1] = (short)(offsets[length] + Count[length]);
            for (var symbol = 0; symbol < lengths.Length; symbol++)
            {
                if (lengths[symbol] != 0) Symbol[offsets[lengths[symbol]]++] = (short)symbol;
            }
            return left;
        }
    }

    private static Huffman BuildFixedLiterals()
    {
        Span<short> lengths = stackalloc short[288];
        for (var symbol = 0; symbol < 288; symbol++) lengths[symbol] = (short)(symbol < 144 ? 8 : symbol < 256 ? 9 : symbol < 280 ? 7 : 8);
        var code = new Huffman(288);
        _ = code.Construct(lengths);
        return code;
    }

    private static Huffman BuildFixedDistances()
    {
        Span<short> lengths = stackalloc short[30];
        lengths.Fill(5);
        var code = new Huffman(30);
        _ = code.Construct(lengths);
        return code;
    }

    /// <summary>Where reading stands: bits taken from bytes before <see cref="Position"/> and not yet used.</summary>
    private struct BitReader
    {
        public uint Buffer;
        public int Count;
        public int Position;

        /// <summary>Takes <paramref name="count"/> (0 to 16) bits. False when the input ends first.</summary>
        public bool TryTake(ReadOnlySpan<byte> data, int count, out int value)
        {
            while (Count < count)
            {
                if (Position >= data.Length)
                {
                    value = 0;
                    return false;
                }
                Buffer |= (uint)data[Position++] << Count;
                Count += 8;
            }
            value = (int)(Buffer & ((1u << count) - 1));
            Buffer >>= count;
            Count -= count;
            return true;
        }
    }

    private enum Mode { BlockHeader, Stored, Codes, Finished }

    private readonly byte[] window = TransportSecret.Allocate(WindowSize);
    private readonly byte[] output = TransportSecret.Allocate(OutputSize);
    private byte[] carry = [];
    private int carryLength;
    private int windowPosition;
    private int outputLength;
    private long total;
    private BitReader reader;
    private Mode mode = Mode.BlockHeader;
    private bool lastBlock;
    private int storedRemaining;
    private Huffman literals = FixedLiterals;
    private Huffman distances = FixedDistances;
    private readonly Huffman dynamicLiterals = new(286);
    private readonly Huffman dynamicDistances = new(30);
    private readonly Huffman codeLengths = new(19);

    /// <summary>True once the final block has ended. Input after that is not this decoder's.</summary>
    public bool Finished => mode == Mode.Finished;

    /// <summary>
    /// Decodes <paramref name="input"/> and returns how many of its bytes belonged to the stream: all of them
    /// unless the stream ended inside it.
    /// </summary>
    public int Inflate(ReadOnlySpan<byte> input, ITransportSink sink)
    {
        if (mode == Mode.Finished) return 0;
        // The part of a unit (a block header, a symbol with its extra bits) that the previous piece ended in is
        // decoded again from its first byte, in front of the new piece.
        var carried = carryLength;
        byte[]? joined = null;
        var data = input;
        if (carried > 0)
        {
            joined = TransportSecret.Allocate(carried + input.Length);
            carry.AsSpan(0, carried).CopyTo(joined);
            input.CopyTo(joined.AsSpan(carried));
            data = joined;
        }
        try
        {
            reader.Position = 0;
            Run(data, sink);
            Flush(sink);
            var used = reader.Position;
            if (mode == Mode.Finished)
            {
                carryLength = 0;
                return used - carried;
            }
            var rest = data[used..];
            if (carry.Length < rest.Length)
            {
                TransportSecret.Erase(carry);
                carry = TransportSecret.Allocate(Math.Max(rest.Length, 1024));
            }
            rest.CopyTo(carry);
            carryLength = rest.Length;
            return input.Length;
        }
        finally
        {
            TransportSecret.Erase(joined);
        }
    }

    private void Run(ReadOnlySpan<byte> data, ITransportSink sink)
    {
        while (true)
        {
            // Each pass decodes one unit completely or, when the input ends inside it, leaves the reader where
            // the unit began.
            var start = reader;
            bool complete;
            switch (mode)
            {
                case Mode.BlockHeader:
                    complete = ReadBlockHeader(data);
                    break;
                case Mode.Stored:
                    complete = CopyStored(data, sink);
                    break;
                case Mode.Codes:
                    complete = DecodeSymbol(data, sink);
                    break;
                default:
                    return;
            }
            if (!complete)
            {
                reader = start;
                return;
            }
        }
    }

    private static TransportException Invalid() => new(TransportCode.BadContentEncoding);

    private bool ReadBlockHeader(ReadOnlySpan<byte> data)
    {
        if (!reader.TryTake(data, 1, out var last) || !reader.TryTake(data, 2, out var type)) return false;
        switch (type)
        {
            case 0:
                // A stored block starts at the next byte boundary with LEN and its one's complement.
                reader.Buffer = 0;
                reader.Count = 0;
                if (data.Length - reader.Position < 4) return false;
                var length = data[reader.Position] | (data[reader.Position + 1] << 8);
                var complement = data[reader.Position + 2] | (data[reader.Position + 3] << 8);
                if (length != (~complement & 0xFFFF)) throw Invalid();
                reader.Position += 4;
                storedRemaining = length;
                mode = Mode.Stored;
                break;
            case 1:
                literals = FixedLiterals;
                distances = FixedDistances;
                mode = Mode.Codes;
                break;
            case 2:
                if (!ReadDynamicTables(data)) return false;
                literals = dynamicLiterals;
                distances = dynamicDistances;
                mode = Mode.Codes;
                break;
            default:
                throw Invalid();
        }
        lastBlock = last != 0;
        return true;
    }

    private bool ReadDynamicTables(ReadOnlySpan<byte> data)
    {
        if (!reader.TryTake(data, 5, out var literalCount) || !reader.TryTake(data, 5, out var distanceCount) ||
            !reader.TryTake(data, 4, out var codeCount)) return false;
        literalCount += 257;
        distanceCount += 1;
        codeCount += 4;
        if (literalCount > 286 || distanceCount > 30) throw Invalid();
        Span<short> lengths = stackalloc short[316];
        lengths.Clear();
        for (var index = 0; index < codeCount; index++)
        {
            if (!reader.TryTake(data, 3, out var length)) return false;
            lengths[CodeLengthOrder[index]] = (short)length;
        }
        // The code for the code lengths must be complete.
        if (codeLengths.Construct(lengths[..19]) != 0) throw Invalid();
        lengths[..19].Clear();
        var filled = 0;
        while (filled < literalCount + distanceCount)
        {
            var symbol = Decode(data, codeLengths);
            if (symbol < 0) return false;
            if (symbol < 16)
            {
                lengths[filled++] = (short)symbol;
                continue;
            }
            short repeated = 0;
            int repeat;
            if (symbol == 16)
            {
                if (filled == 0) throw Invalid(); // No previous length to repeat.
                repeated = lengths[filled - 1];
                if (!reader.TryTake(data, 2, out repeat)) return false;
                repeat += 3;
            }
            else if (symbol == 17)
            {
                if (!reader.TryTake(data, 3, out repeat)) return false;
                repeat += 3;
            }
            else
            {
                if (!reader.TryTake(data, 7, out repeat)) return false;
                repeat += 11;
            }
            if (filled + repeat > literalCount + distanceCount) throw Invalid();
            while (repeat-- > 0) lengths[filled++] = repeated;
        }
        // A block without an end-of-block code could never end.
        if (lengths[256] == 0) throw Invalid();
        // An incomplete code is accepted only when it is a single code of one bit, as zlib accepts it.
        var result = dynamicLiterals.Construct(lengths[..literalCount]);
        if (result != 0 && (result < 0 || literalCount != dynamicLiterals.Count[0] + dynamicLiterals.Count[1])) throw Invalid();
        result = dynamicDistances.Construct(lengths.Slice(literalCount, distanceCount));
        if (result != 0 && (result < 0 || distanceCount != dynamicDistances.Count[0] + dynamicDistances.Count[1])) throw Invalid();
        return true;
    }

    /// <summary>The next symbol of <paramref name="code"/>, or -1 when the input ends inside it.</summary>
    private int Decode(ReadOnlySpan<byte> data, Huffman code)
    {
        int value = 0, first = 0, index = 0;
        for (var length = 1; length <= 15; length++)
        {
            if (!reader.TryTake(data, 1, out var bit)) return -1;
            value |= bit;
            int count = code.Count[length];
            if (value - count < first) return code.Symbol[index + (value - first)];
            index += count;
            first += count;
            first <<= 1;
            value <<= 1;
        }
        throw Invalid(); // Ran out of codes.
    }

    private bool CopyStored(ReadOnlySpan<byte> data, ITransportSink sink)
    {
        if (storedRemaining > 0)
        {
            var available = Math.Min(storedRemaining, data.Length - reader.Position);
            if (available == 0) return false;
            foreach (var value in data.Slice(reader.Position, available)) Emit(value, sink);
            reader.Position += available;
            storedRemaining -= available;
            // What was copied stays copied: the unit is "some bytes of the block".
            if (storedRemaining > 0) return true;
        }
        mode = lastBlock ? Mode.Finished : Mode.BlockHeader;
        return true;
    }

    private bool DecodeSymbol(ReadOnlySpan<byte> data, ITransportSink sink)
    {
        var symbol = Decode(data, literals);
        if (symbol < 0) return false;
        if (symbol < 256)
        {
            Emit((byte)symbol, sink);
            return true;
        }
        if (symbol == 256)
        {
            mode = lastBlock ? Mode.Finished : Mode.BlockHeader;
            return true;
        }
        symbol -= 257;
        if (symbol >= 29) throw Invalid(); // Invalid literal/length code.
        if (!reader.TryTake(data, LengthExtra[symbol], out var extra)) return false;
        var length = LengthBase[symbol] + extra;
        var distanceSymbol = Decode(data, distances);
        if (distanceSymbol < 0) return false;
        if (!reader.TryTake(data, DistanceExtra[distanceSymbol], out extra)) return false;
        var distance = DistanceBase[distanceSymbol] + extra;
        if (distance > total) throw Invalid(); // Too far back.
        var from = (windowPosition - distance) & (WindowSize - 1);
        for (var index = 0; index < length; index++)
        {
            Emit(window[from], sink);
            from = (from + 1) & (WindowSize - 1);
        }
        return true;
    }

    private void Emit(byte value, ITransportSink sink)
    {
        window[windowPosition] = value;
        windowPosition = (windowPosition + 1) & (WindowSize - 1);
        total++;
        output[outputLength++] = value;
        if (outputLength == OutputSize) Flush(sink);
    }

    private void Flush(ITransportSink sink)
    {
        if (outputLength == 0) return;
        var length = outputLength;
        outputLength = 0;
        sink.Write(output.AsSpan(0, length));
    }

    public void Dispose()
    {
        TransportSecret.Erase(window);
        TransportSecret.Erase(output);
        TransportSecret.Erase(carry);
    }
}

/// <summary>
/// One Content-Encoding decoder of libcurl's content_encoding.c: "gzip" (zlib's automatic detection of a gzip or
/// a zlib wrapper) or "deflate" (a zlib wrapper, or raw DEFLATE from servers that send no wrapper).
/// As in libcurl, bytes after the end of the compressed stream are CURLE_WRITE_ERROR, a damaged stream is
/// CURLE_BAD_CONTENT_ENCODING and a stream that simply stops early is not an error.
/// </summary>
internal sealed class TransportInflateStage : ITransportSink, IDisposable
{
    private enum State { Start, GzipHeader, ZlibDictionary, Inflating, Trailer, RawTrailer, Finished }
    private enum Wrapper { Zlib, Gzip, Raw }
    private enum GzipField { Method, Flags, Fixed, ExtraLength, Extra, Name, Comment, HeaderCrc }

    private sealed class Tap(TransportInflateStage owner) : ITransportSink
    {
        public void Write(ReadOnlySpan<byte> data)
        {
            if (owner.wrapper == Wrapper.Gzip) owner.check = TransportChecksum.Crc32(owner.check, data);
            else if (owner.wrapper == Wrapper.Zlib) owner.check = TransportChecksum.Adler32(owner.check, data);
            owner.size += (uint)data.Length;
            owner.next.Write(data);
        }
    }

    private readonly bool gzip;
    private readonly ITransportSink next;
    private readonly TransportInflater inflater = new();
    private readonly Tap tap;
    private State state = State.Start;
    private Wrapper wrapper;
    private uint check;
    private uint size;
    private readonly byte[] small = new byte[8];
    private int smallLength;
    private GzipField field;
    private int flags;
    private int fieldRemaining;
    private uint headerCheck;

    public TransportInflateStage(bool gzip, ITransportSink next)
    {
        this.gzip = gzip;
        this.next = next;
        tap = new Tap(this);
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            switch (state)
            {
                case State.Start:
                    small[smallLength++] = data[0];
                    data = data[1..];
                    if (smallLength == 2) Begin();
                    break;
                case State.GzipHeader:
                    data = data[ReadGzipHeader(data)..];
                    break;
                case State.ZlibDictionary:
                    // A preset dictionary is announced; zlib asks for it after its 4 byte identifier and libcurl fails.
                    data = data[1..];
                    if (++smallLength == 4) throw new TransportException(TransportCode.BadContentEncoding);
                    break;
                case State.Inflating:
                    data = data[inflater.Inflate(data, tap)..];
                    if (inflater.Finished)
                    {
                        smallLength = 0;
                        state = wrapper == Wrapper.Raw ? State.RawTrailer : State.Trailer;
                    }
                    break;
                case State.Trailer:
                    small[smallLength++] = data[0];
                    data = data[1..];
                    if (smallLength is 4 or 8) CheckTrailer();
                    break;
                case State.RawTrailer:
                    // libcurl tolerates up to 4 unknown trailer bytes after raw DEFLATE.
                    data = data[1..];
                    if (++smallLength == 4) state = State.Finished;
                    break;
                default:
                    throw new TransportException(TransportCode.WriteError);
            }
        }
    }

    private void Begin()
    {
        int first = small[0], second = small[1];
        smallLength = 0;
        if (gzip && first == 0x1F && second == 0x8B)
        {
            wrapper = Wrapper.Gzip;
            check = 0;
            headerCheck = TransportChecksum.Crc32(0, small.AsSpan(0, 2));
            field = GzipField.Method;
            state = State.GzipHeader;
            return;
        }
        var valid = ((first << 8) | second) % 31 == 0 && (first & 0x0F) == 8 && (first >> 4) + 8 <= 15;
        if (valid)
        {
            wrapper = Wrapper.Zlib;
            check = 1;
            state = (second & 0x20) != 0 ? State.ZlibDictionary : State.Inflating;
            return;
        }
        // zlib's automatic detection has nothing else to try; "deflate" falls back to a stream without wrapper.
        if (gzip) throw new TransportException(TransportCode.BadContentEncoding);
        wrapper = Wrapper.Raw;
        state = State.Inflating;
        Span<byte> head = [(byte)first, (byte)second];
        var used = inflater.Inflate(head, tap);
        if (inflater.Finished)
        {
            // A complete stream in under two bytes: what is left of them is already trailer.
            smallLength = 2 - used;
            state = State.RawTrailer;
        }
    }

    private int ReadGzipHeader(ReadOnlySpan<byte> data)
    {
        var used = 0;
        while (used < data.Length && state == State.GzipHeader)
        {
            var value = data[used++];
            if (field != GzipField.HeaderCrc) headerCheck = TransportChecksum.Crc32(headerCheck, [value]);
            switch (field)
            {
                case GzipField.Method:
                    if (value != 8) throw new TransportException(TransportCode.BadContentEncoding);
                    field = GzipField.Flags;
                    break;
                case GzipField.Flags:
                    if ((value & 0xE0) != 0) throw new TransportException(TransportCode.BadContentEncoding);
                    flags = value;
                    field = GzipField.Fixed;
                    fieldRemaining = 6; // MTIME, XFL, OS
                    break;
                case GzipField.Fixed:
                    if (--fieldRemaining == 0) NextGzipField(GzipField.Fixed);
                    break;
                case GzipField.ExtraLength:
                    small[smallLength++] = value;
                    if (smallLength == 2)
                    {
                        smallLength = 0;
                        fieldRemaining = small[0] | (small[1] << 8);
                        field = GzipField.Extra;
                        if (fieldRemaining == 0) NextGzipField(GzipField.Extra);
                    }
                    break;
                case GzipField.Extra:
                    if (--fieldRemaining == 0) NextGzipField(GzipField.Extra);
                    break;
                case GzipField.Name:
                    if (value == 0) NextGzipField(GzipField.Name);
                    break;
                case GzipField.Comment:
                    if (value == 0) NextGzipField(GzipField.Comment);
                    break;
                default:
                    small[smallLength++] = value;
                    if (smallLength == 2)
                    {
                        smallLength = 0;
                        if ((small[0] | (small[1] << 8)) != (int)(headerCheck & 0xFFFF)) throw new TransportException(TransportCode.BadContentEncoding);
                        state = State.Inflating;
                    }
                    break;
            }
        }
        return used;
    }

    /// <summary>Moves to the first optional header field after <paramref name="done"/> that the flags announce.</summary>
    private void NextGzipField(GzipField done)
    {
        if (done < GzipField.Extra && (flags & 0x04) != 0)
        {
            field = GzipField.ExtraLength;
            smallLength = 0;
        }
        else if (done < GzipField.Name && (flags & 0x08) != 0) field = GzipField.Name;
        else if (done < GzipField.Comment && (flags & 0x10) != 0) field = GzipField.Comment;
        else if ((flags & 0x02) != 0)
        {
            field = GzipField.HeaderCrc;
            smallLength = 0;
        }
        else state = State.Inflating;
    }

    private void CheckTrailer()
    {
        if (wrapper == Wrapper.Zlib)
        {
            var adler = (uint)((small[0] << 24) | (small[1] << 16) | (small[2] << 8) | small[3]);
            if (adler != check) throw new TransportException(TransportCode.BadContentEncoding);
            state = State.Finished;
        }
        else if (smallLength == 4)
        {
            // gzip: CRC-32 of the decoded data, then its length modulo 2^32, both little-endian.
            var crc = (uint)(small[0] | (small[1] << 8) | (small[2] << 16) | (small[3] << 24));
            if (crc != check) throw new TransportException(TransportCode.BadContentEncoding);
        }
        else
        {
            var length = (uint)(small[4] | (small[5] << 8) | (small[6] << 16) | (small[7] << 24));
            if (length != size) throw new TransportException(TransportCode.BadContentEncoding);
            state = State.Finished;
        }
    }

    public void Dispose() => inflater.Dispose();
}
