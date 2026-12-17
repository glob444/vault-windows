namespace Vault.Core;

/// <summary>Byte-level text helpers with the meaning of the C library functions libcurl uses on header lines.</summary>
internal static class TransportText
{
    /// <summary>C <c>isspace</c> in the "C" locale.</summary>
    public static bool IsSpace(byte value) => value is (byte)' ' or (byte)'\t' or (byte)'\n' or 0x0B or 0x0C or (byte)'\r';

    /// <summary>libcurl's <c>ISBLANK</c>.</summary>
    public static bool IsBlank(byte value) => value is (byte)' ' or (byte)'\t';

    public static bool IsDigit(byte value) => value is >= (byte)'0' and <= (byte)'9';

    private static byte Lower(byte value) => value is >= (byte)'A' and <= (byte)'Z' ? (byte)(value + 32) : value;

    /// <summary>libcurl's <c>checkprefix</c>: <paramref name="text"/> starts with <paramref name="prefix"/>, ASCII case ignored.</summary>
    public static bool HasPrefix(ReadOnlySpan<byte> text, ReadOnlySpan<byte> prefix)
    {
        if (text.Length < prefix.Length) return false;
        for (var index = 0; index < prefix.Length; index++)
        {
            if (Lower(text[index]) != Lower(prefix[index])) return false;
        }
        return true;
    }

    public static bool EqualsIgnoreCase(ReadOnlySpan<byte> text, ReadOnlySpan<byte> other) =>
        text.Length == other.Length && HasPrefix(text, other);

    /// <summary>True when <paramref name="content"/> occurs anywhere in <paramref name="text"/>, ASCII case ignored.</summary>
    public static bool ContainsIgnoreCase(ReadOnlySpan<byte> text, ReadOnlySpan<byte> content)
    {
        for (var index = 0; index + content.Length <= text.Length; index++)
        {
            if (HasPrefix(text[index..], content)) return true;
        }
        return false;
    }

    /// <summary>libcurl's <c>Curl_compareheader</c>: the line is the header <paramref name="name"/> (with its colon) and its value contains <paramref name="content"/>.</summary>
    public static bool HeaderContains(ReadOnlySpan<byte> line, ReadOnlySpan<byte> name, ReadOnlySpan<byte> content) =>
        HasPrefix(line, name) && ContainsIgnoreCase(line[name.Length..], content);
}

/// <summary>
/// Port of libcurl's http_chunks.c: decodes a chunked body as it arrives. As libcurl, it takes a bare LF for
/// CRLF and skips chunk extensions; everything else that is not chunk framing is CURLE_RECV_ERROR.
/// </summary>
internal sealed class TransportChunkedDecoder(ITransportSink? body, ITransportSink? trailers) : IDisposable
{
    private enum State { Hex, LineFeed, Data, PostLineFeed, Stop, Trailer, TrailerCarriageReturn, TrailerPostCarriageReturn, Done }

    // libcurl: a size of at most 16 hexadecimal digits and a trailer line buffer of 4096 bytes including CRLF and terminator.
    private const int MaximumHexDigits = 16;
    private const int MaximumTrailer = 4093;

    private State state = State.Hex;
    private int hexDigits;
    private ulong size;
    private readonly byte[] trailer = TransportSecret.Allocate(MaximumTrailer + 2);
    private int trailerLength;

    public bool Done => state == State.Done;

    /// <summary>Takes bytes of the body and returns how many belonged to it: all, unless the body ended.</summary>
    public int Read(ReadOnlySpan<byte> data)
    {
        var used = 0;
        while (used < data.Length)
        {
            var value = data[used];
            switch (state)
            {
                case State.Hex:
                    if (char.IsAsciiHexDigit((char)value))
                    {
                        if (hexDigits >= MaximumHexDigits) throw new TransportException(TransportCode.RecvError);
                        size = (size << 4) | (uint)(value <= '9' ? value - '0' : (value | 0x20) - 'a' + 10);
                        hexDigits++;
                        used++;
                    }
                    else
                    {
                        // Junk where a hexadecimal digit was expected, or a size beyond a signed 64 bit number.
                        if (hexDigits == 0 || size > long.MaxValue) throw new TransportException(TransportCode.RecvError);
                        state = State.LineFeed;
                    }
                    break;
                case State.LineFeed:
                    // Waiting for the LF after a chunk size; a chunk extension in between is passed over.
                    if (value == '\n') state = size == 0 ? State.Trailer : State.Data;
                    used++;
                    break;
                case State.Data:
                    var piece = (int)Math.Min(size, (ulong)(data.Length - used));
                    body?.Write(data.Slice(used, piece));
                    used += piece;
                    size -= (ulong)piece;
                    if (size == 0) state = State.PostLineFeed;
                    break;
                case State.PostLineFeed:
                    if (value == '\n')
                    {
                        state = State.Hex;
                        hexDigits = 0;
                        size = 0;
                    }
                    else if (value != '\r') throw new TransportException(TransportCode.RecvError);
                    used++;
                    break;
                case State.Trailer:
                    if (value is (byte)'\r' or (byte)'\n')
                    {
                        if (trailerLength > 0)
                        {
                            // The end of a trailer line: it goes where response headers go, ended with CRLF.
                            trailer[trailerLength++] = (byte)'\r';
                            trailer[trailerLength++] = (byte)'\n';
                            var length = trailerLength;
                            trailerLength = 0;
                            trailers?.Write(trailer.AsSpan(0, length));
                            state = State.TrailerCarriageReturn;
                            if (value == '\n') break; // Already on the LF.
                        }
                        else
                        {
                            // No trailer: this is the final CRLF.
                            state = State.TrailerPostCarriageReturn;
                            break;
                        }
                    }
                    else
                    {
                        if (trailerLength >= MaximumTrailer) throw new TransportException(TransportCode.TooLarge);
                        trailer[trailerLength++] = value;
                    }
                    used++;
                    break;
                case State.TrailerCarriageReturn:
                    if (value != '\n') throw new TransportException(TransportCode.RecvError);
                    state = State.TrailerPostCarriageReturn;
                    used++;
                    break;
                case State.TrailerPostCarriageReturn:
                    if (value is not ((byte)'\r' or (byte)'\n'))
                    {
                        // Not the final CRLF, so another trailer line.
                        state = State.Trailer;
                        break;
                    }
                    if (value == '\r') used++;
                    state = State.Stop;
                    break;
                case State.Stop:
                    if (value != '\n') throw new TransportException(TransportCode.RecvError);
                    used++;
                    state = State.Done;
                    return used;
                default:
                    return used;
            }
        }
        return used;
    }

    public void Dispose() => TransportSecret.Erase(trailer);
}

/// <summary>A Content-Encoding this engine was not asked for: libcurl fails when body bytes reach it.</summary>
internal sealed class TransportUnknownEncodingStage : ITransportSink
{
    public void Write(ReadOnlySpan<byte> data) => throw new TransportException(TransportCode.BadContentEncoding);
}

/// <summary>
/// Reads an HTTP/1.x response from a channel: header blocks line by line, then the body by the framing the final
/// block announced. The rules are libcurl's (http.c), except where a comment says a response is refused that
/// libcurl would have guessed about.
/// </summary>
internal sealed class TransportResponseReader(TransportChannel channel, ITransportSink headers, bool headRequest) : IDisposable
{
    private enum Encoding { Identity, Deflate, Gzip, Unknown }

    // libcurl's CURL_MAX_HTTP_HEADER: one header line, with its terminator, must fit a buffer of 102400 bytes.
    private const int MaximumLine = 102399;
    // libcurl's MAX_ENCODE_STACK: the fifth content decoder is refused.
    private const int MaximumEncodings = 4;

    private byte[] line = TransportSecret.Allocate(4096);
    private int lineLength;
    private int blocks;
    private bool bodiless;
    private bool hasLength, lengthOverflow, chunked;
    private long contentLength;
    private readonly List<Encoding> encodings = [];

    /// <summary>The status code of the block read last.</summary>
    public int Status { get; private set; }

    private void AppendToLine(ReadOnlySpan<byte> data)
    {
        if (lineLength + data.Length > MaximumLine) throw new TransportException(TransportCode.TooLarge);
        if (lineLength + data.Length > line.Length)
        {
            var grown = TransportSecret.Allocate(Math.Min(MaximumLine, Math.Max(line.Length * 2, lineLength + data.Length)));
            line.AsSpan(0, lineLength).CopyTo(grown);
            TransportSecret.Erase(line);
            line = grown;
        }
        data.CopyTo(line.AsSpan(lineLength));
        lineLength += data.Length;
    }

    /// <summary>
    /// Reads one header block — a status line, header lines and the empty line — and returns its status code.
    /// Every line goes to the header sink as it stood on the wire. A 1xx block is followed by another block.
    /// </summary>
    public async Task<int> ReadBlockAsync(CancellationToken token)
    {
        var lines = 0;
        Status = 0;
        bodiless = headRequest;
        hasLength = lengthOverflow = chunked = false;
        contentLength = 0;
        encodings.Clear();
        while (true)
        {
            lineLength = 0;
            while (true)
            {
                if (channel.Buffered.IsEmpty && !await channel.FillAsync(token))
                {
                    // The connection closed. Before any complete line of this block that is libcurl's "empty
                    // reply" (earlier 1xx blocks do not count). Inside a block libcurl would report success with
                    // whatever headers arrived; a response cut off in its headers is refused here instead.
                    throw new TransportException(lines == 0 ? TransportCode.GotNothing : TransportCode.RecvError);
                }
                var data = channel.Buffered;
                var end = data.IndexOf((byte)'\n');
                var take = end < 0 ? data.Length : end + 1;
                AppendToLine(data[..take]);
                channel.Consume(take);
                // The first line must begin a status line; libcurl checks as soon as bytes are there.
                if (lines == 0 && !TransportText.HasPrefix("HTTP/"u8, line.AsSpan(0, Math.Min(lineLength, 5))))
                    throw new TransportException(blocks == 0 ? TransportCode.UnsupportedProtocol : TransportCode.WeirdServerReply);
                if (end >= 0) break;
            }
            var text = line.AsSpan(0, lineLength);
            lines++;
            if (lines == 1)
            {
                ReadStatusLine(text);
                if (text.Contains((byte)0)) throw new TransportException(TransportCode.WeirdServerReply);
            }
            else if (text[0] is (byte)'\r' or (byte)'\n')
            {
                // libcurl takes any line that starts with CR or LF as the end of the headers. Only a real empty
                // line is accepted here.
                if (!(text.SequenceEqual("\r\n"u8) || text.SequenceEqual("\n"u8))) throw new TransportException(TransportCode.WeirdServerReply);
                headers.Write(text);
                break;
            }
            else ReadHeaderLine(text, lines);
            headers.Write(text);
        }
        blocks++;
        // This engine never asks for a protocol switch, so "101 Switching Protocols" answers a question that was
        // not asked. libcurl would treat everything after it as the body.
        if (Status == 101) throw new TransportException(TransportCode.WeirdServerReply);
        return Status;
    }

    private void ReadStatusLine(ReadOnlySpan<byte> text)
    {
        // "HTTP/1.0" or "HTTP/1.1", a blank, three digits, white space. libcurl also takes "HTTP/2 200" here and
        // turns other lines that merely start with "HTTP/" (in any case) into a 200; those are refused.
        var fine = text.Length >= 13 && text[..7].SequenceEqual("HTTP/1."u8) && text[7] is (byte)'0' or (byte)'1' &&
                   TransportText.IsBlank(text[8]) && TransportText.IsDigit(text[9]) && TransportText.IsDigit(text[10]) &&
                   TransportText.IsDigit(text[11]) && TransportText.IsSpace(text[12]);
        if (!fine) throw new TransportException(TransportCode.UnsupportedProtocol);
        Status = (text[9] - '0') * 100 + (text[10] - '0') * 10 + (text[11] - '0');
        // 1xx, 204 and 304 never have a body, and neither has the answer to HEAD.
        bodiless = headRequest || Status is (>= 100 and < 200) or 204 or 304;
    }

    private void ReadHeaderLine(ReadOnlySpan<byte> text, int lines)
    {
        // libcurl's verify_header.
        if (text.Contains((byte)0)) throw new TransportException(TransportCode.WeirdServerReply);
        var folded = text[0] is (byte)' ' or (byte)'\t' && lines > 2;
        if (!folded && !text.Contains((byte)':')) throw new TransportException(TransportCode.WeirdServerReply);
        if (bodiless) return;
        if (TransportText.HasPrefix(text, "Content-Length:"u8)) ReadContentLength(text["Content-Length:".Length..]);
        else if (TransportText.HasPrefix(text, "Transfer-Encoding:"u8)) ReadTransferEncoding(text["Transfer-Encoding:".Length..]);
        else if (TransportText.HasPrefix(text, "Content-Encoding:"u8)) ReadContentEncoding(text["Content-Encoding:".Length..]);
    }

    private void ReadContentLength(ReadOnlySpan<byte> value)
    {
        // Digits only. libcurl would also take "+5" and "5 apples", and of two different lengths the last one.
        var index = 0;
        while (index < value.Length && TransportText.IsBlank(value[index])) index++;
        var first = index;
        long length = 0;
        var overflow = false;
        while (index < value.Length && TransportText.IsDigit(value[index]))
        {
            var digit = value[index] - '0';
            if (length > (long.MaxValue - digit) / 10) overflow = true;
            else length = length * 10 + digit;
            index++;
        }
        if (index == first) throw new TransportException(TransportCode.WeirdServerReply);
        while (index < value.Length && TransportText.IsSpace(value[index])) index++;
        if (index != value.Length) throw new TransportException(TransportCode.WeirdServerReply);
        if (overflow) length = 0;
        if (hasLength && (overflow != lengthOverflow || length != contentLength)) throw new TransportException(TransportCode.WeirdServerReply);
        hasLength = true;
        // A length beyond 64 bits: libcurl reads until the connection closes.
        lengthOverflow = overflow;
        contentLength = length;
    }

    /// <summary>The next name of a comma-separated list, as libcurl's <c>Curl_build_unencoding_stack</c> splits it.</summary>
    private static bool NextName(ref ReadOnlySpan<byte> list, out ReadOnlySpan<byte> name)
    {
        while (!list.IsEmpty)
        {
            var index = 0;
            while (index < list.Length && (TransportText.IsBlank(list[index]) || list[index] == ',')) index++;
            var start = index;
            var length = 0;
            for (; index < list.Length && list[index] != ','; index++)
            {
                if (!TransportText.IsSpace(list[index])) length = index - start + 1;
            }
            name = list.Slice(start, length);
            list = list[index..];
            if (length > 0) return true;
        }
        name = default;
        return false;
    }

    private void ReadTransferEncoding(ReadOnlySpan<byte> list)
    {
        var chunkedHere = false;
        while (NextName(ref list, out var name))
        {
            if (TransportText.EqualsIgnoreCase(name, "chunked"u8))
            {
                // A second "chunked" is ignored, with the rest of its line.
                if (chunked) return;
                chunked = chunkedHere = true;
                continue;
            }
            // Only "chunked" was asked for. "identity" changes nothing; any other coding, and anything listed
            // after chunked, cannot be undone.
            if (chunkedHere) throw new TransportException(TransportCode.BadContentEncoding);
            if (name.Length >= 8 && TransportText.HasPrefix(name, "identity"u8)) continue;
            throw new TransportException(TransportCode.BadContentEncoding);
        }
    }

    private void ReadContentEncoding(ReadOnlySpan<byte> list)
    {
        while (NextName(ref list, out var name))
        {
            if (encodings.Count + 1 > MaximumEncodings) throw new TransportException(TransportCode.BadContentEncoding);
            encodings.Add(
                TransportText.EqualsIgnoreCase(name, "identity"u8) || TransportText.EqualsIgnoreCase(name, "none"u8) ? Encoding.Identity :
                TransportText.EqualsIgnoreCase(name, "deflate"u8) ? Encoding.Deflate :
                TransportText.EqualsIgnoreCase(name, "gzip"u8) || TransportText.EqualsIgnoreCase(name, "x-gzip"u8) ? Encoding.Gzip :
                Encoding.Unknown);
        }
    }

    /// <summary>
    /// Reads the body of the block read last into <paramref name="body"/>, undoing chunking and the content
    /// encodings. A connection that closes before the announced end is CURLE_PARTIAL_FILE.
    /// </summary>
    public async Task ReadBodyAsync(ITransportSink body, CancellationToken token)
    {
        if (bodiless) return;
        List<IDisposable> owned = [];
        try
        {
            // The encoding listed last was applied last, so it is undone first.
            var sink = body;
            foreach (var encoding in encodings)
            {
                switch (encoding)
                {
                    case Encoding.Deflate:
                    case Encoding.Gzip:
                        var stage = new TransportInflateStage(encoding == Encoding.Gzip, sink);
                        owned.Add(stage);
                        sink = stage;
                        break;
                    case Encoding.Unknown:
                        sink = new TransportUnknownEncodingStage();
                        break;
                    default:
                        break;
                }
            }
            if (chunked)
            {
                // Chunked framing wins over a Content-Length.
                var decoder = new TransportChunkedDecoder(sink, headers);
                owned.Add(decoder);
                while (!decoder.Done)
                {
                    if (channel.Buffered.IsEmpty && !await channel.FillAsync(token)) throw new TransportException(TransportCode.PartialFile);
                    channel.Consume(decoder.Read(channel.Buffered));
                }
            }
            else if (hasLength && !lengthOverflow)
            {
                var remaining = contentLength;
                while (remaining > 0)
                {
                    if (channel.Buffered.IsEmpty && !await channel.FillAsync(token)) throw new TransportException(TransportCode.PartialFile);
                    var piece = (int)Math.Min(remaining, channel.Buffered.Length);
                    sink.Write(channel.Buffered[..piece]);
                    channel.Consume(piece);
                    remaining -= piece;
                }
            }
            else
            {
                // Neither a length nor chunking: the body is everything up to the close of the connection.
                while (!channel.Buffered.IsEmpty || await channel.FillAsync(token))
                {
                    sink.Write(channel.Buffered);
                    channel.Consume(channel.Buffered.Length);
                }
            }
        }
        finally
        {
            foreach (var item in owned) item.Dispose();
        }
    }

    public void Dispose() => TransportSecret.Erase(line);
}
