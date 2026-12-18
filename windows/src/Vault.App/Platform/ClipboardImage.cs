using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Vault.App.Platform;

/// <summary>
/// Turns what a clipboard offers as a picture into PNG bytes, the way <c>pngData(_:)</c> in
/// PasteAttachments.swift does: PNG data that decodes is passed through untouched, anything else is
/// decoded and written as PNG. Pure (no clipboard access), so the real clipboard and the in-memory one share it.
/// </summary>
internal static class ClipboardImage
{
    /// <summary>The largest width or height accepted for a bitmap without file header.</summary>
    internal const int MaximumDimension = 65_535;

    /// <summary>The most pixels accepted for a run-length compressed bitmap, whose data does not show its size (8000 by 8000).</summary>
    internal const long MaximumRunLengthPixels = 64_000_000;

    private const uint BiRgb = 0;
    private const uint BiRle8 = 1;
    private const uint BiRle4 = 2;
    private const uint BiBitfields = 3;

    /// <summary>Converts the pictures a pasteboard holds, given in the order the copying program offered them.</summary>
    public static byte[]? ToPng(IReadOnlyList<(PasteboardImageFormat Format, byte[] Data)> images) =>
        ToPng([.. images.Select(image => image.Format)], format => images.First(image => image.Format == format).Data);

    /// <summary>
    /// The same, reading each format's bytes only when it is needed (a screenshot is tens of megabytes
    /// per format).
    /// </summary>
    public static byte[]? ToPng(IReadOnlyList<PasteboardImageFormat> formats, Func<PasteboardImageFormat, byte[]?> read)
    {
        if (formats.Contains(PasteboardImageFormat.Png) && read(PasteboardImageFormat.Png) is { } png && IsDecodable(png)) return png;
        foreach (var format in formats)
        {
            if (format == PasteboardImageFormat.Png || read(format) is not { } data) continue;
            var converted = format is PasteboardImageFormat.Dib or PasteboardImageFormat.DibV5 ? DibToPng(data) : Reencode(data);
            if (converted is not null) return converted;
        }
        return null;
    }

    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    internal static bool HasPngSignature(ReadOnlySpan<byte> data) => data.StartsWith(PngSignature);

    /// <summary>
    /// The bytes up to the end of the PNG file. Memory taken from the clipboard can be a few bytes longer than
    /// the file that was put there; the attachment must be the file exactly. Unchanged when the chunks cannot
    /// be followed.
    /// </summary>
    internal static byte[] TrimToPngEnd(byte[] data)
    {
        if (!HasPngSignature(data)) return data;
        long position = PngSignature.Length;
        while (position + 12 <= data.Length)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan((int)position));
            var isEnd = data.AsSpan((int)position + 4, 4).SequenceEqual("IEND"u8);
            position += 12L + length;
            if (position > data.Length) return data;
            if (isEnd) return position == data.Length ? data : data[..(int)position];
        }
        return data;
    }

    /// <summary><c>NSBitmapImageRep(data:) != nil</c>: whether the bytes are a picture Windows can open.</summary>
    internal static bool IsDecodable(byte[] data)
    {
        try
        {
            using var stream = new MemoryStream(data, writable: false);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None);
            return decoder.Frames.Count > 0 && decoder.Frames[0].PixelWidth > 0 && decoder.Frames[0].PixelHeight > 0;
        }
        catch (Exception error) when (IsImageFailure(error))
        {
            return false;
        }
    }

    /// <summary>Any picture file Windows can decode (TIFF, JPEG, GIF, BMP), written as PNG; null when it cannot.</summary>
    internal static byte[]? Reencode(byte[] data)
    {
        try
        {
            using var stream = new MemoryStream(data, writable: false);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            return decoder.Frames.Count == 0 ? null : Encode(decoder.Frames[0]);
        }
        catch (Exception error) when (IsImageFailure(error))
        {
            return null;
        }
    }

    /// <summary>
    /// A device-independent bitmap as the clipboard holds it (<c>CF_DIB</c>, <c>CF_DIBV5</c>: header, optional
    /// colour masks and palette, then the pixels), written as PNG. Transparency survives: see
    /// <see cref="AlphaOf"/> for how it is recognised. Null when the data is not a usable bitmap.
    /// </summary>
    internal static byte[]? DibToPng(ReadOnlySpan<byte> dib)
    {
        try
        {
            return TryReadDirect(dib, out var source) ? Encode(source!) : ReencodeDib(dib);
        }
        catch (Exception error) when (IsImageFailure(error))
        {
            return null;
        }
    }

    /// <summary>The common cases, 24 and 32 bits per pixel without compression, read here so that alpha is kept.</summary>
    private static bool TryReadDirect(ReadOnlySpan<byte> dib, out BitmapSource? source)
    {
        source = null;
        if (dib.Length < 40) return false;
        var headerSize = BinaryPrimitives.ReadUInt32LittleEndian(dib);
        if (headerSize is not (40 or 52 or 56 or 108 or 124) || headerSize > dib.Length) return false;
        var width = BinaryPrimitives.ReadInt32LittleEndian(dib[4..]);
        var signedHeight = BinaryPrimitives.ReadInt32LittleEndian(dib[8..]);
        var bitCount = BinaryPrimitives.ReadUInt16LittleEndian(dib[14..]);
        var compression = BinaryPrimitives.ReadUInt32LittleEndian(dib[16..]);
        var colorsUsed = BinaryPrimitives.ReadUInt32LittleEndian(dib[32..]);
        if (signedHeight == int.MinValue) return false;
        var height = Math.Abs(signedHeight);
        if (width <= 0 || height == 0 || width > MaximumDimension || height > MaximumDimension) return false;
        if (bitCount is not (24 or 32)) return false;

        uint alpha = 0;
        long offset = headerSize;
        if (compression == BiBitfields)
        {
            if (bitCount != 32) return false;
            if (headerSize == 40)
            {
                // The three masks follow the header.
                if (dib.Length < 52) return false;
                offset = 52;
            }
            // Only the usual order blue, green, red is read here; any other goes to Windows' decoder.
            var red = BinaryPrimitives.ReadUInt32LittleEndian(dib[40..]);
            var green = BinaryPrimitives.ReadUInt32LittleEndian(dib[44..]);
            var blue = BinaryPrimitives.ReadUInt32LittleEndian(dib[48..]);
            if (red != 0x00FF0000 || green != 0x0000FF00 || blue != 0x000000FF) return false;
        }
        else if (compression != BiRgb)
        {
            return false;
        }
        if (headerSize >= 56) alpha = BinaryPrimitives.ReadUInt32LittleEndian(dib[52..]);
        if (alpha is not (0 or 0xFF000000)) return false;
        if (colorsUsed > 256) return false;
        offset += colorsUsed * 4L;

        var stride = ((long)width * bitCount + 31) / 32 * 4;
        var imageBytes = stride * height;
        if (imageBytes > Array.MaxLength || offset + imageBytes > dib.Length) return false;
        // Windows, when it makes a V5 bitmap out of another clipboard format, repeats the three colour masks
        // between the header and the pixels although the header already holds them.
        if (compression == BiBitfields && headerSize > 40 && offset + 12 + imageBytes <= dib.Length
            && dib.Slice((int)offset, 12).SequenceEqual(dib.Slice(40, 12)))
        {
            offset += 12;
        }

        var pixels = new byte[imageBytes];
        var rows = dib.Slice((int)offset, (int)imageBytes);
        var rowBytes = (int)stride;
        if (signedHeight < 0)
        {
            rows.CopyTo(pixels);
        }
        else
        {
            // Stored bottom row first.
            for (var row = 0; row < height; row++)
            {
                rows.Slice((height - 1 - row) * rowBytes, rowBytes).CopyTo(pixels.AsSpan(row * rowBytes, rowBytes));
            }
        }

        var format = bitCount == 24 ? PixelFormats.Bgr24 : AlphaOf(pixels, declared: alpha != 0) switch
        {
            DibAlpha.Premultiplied => PixelFormats.Pbgra32,
            DibAlpha.Straight => PixelFormats.Bgra32,
            _ => PixelFormats.Bgr32,
        };
        source = BitmapSource.Create(width, height, 96, 96, format, null, pixels, rowBytes);
        return true;
    }

    internal enum DibAlpha
    {
        /// <summary>The fourth byte of each pixel means nothing; the picture is opaque.</summary>
        None,
        Straight,
        Premultiplied,
    }

    /// <summary>
    /// What the fourth byte of 32-bit pixels means. Windows never defined it, so programs differ:
    /// <list type="bullet">
    /// <item>All zero: the byte is unused (a screenshot from Print Screen): opaque. A picture that is
    /// completely transparent has nothing to show anyway.</item>
    /// <item>All 255: opaque.</item>
    /// <item>No colour value above its alpha anywhere: premultiplied alpha, what Windows drawing uses.</item>
    /// <item>Otherwise: straight alpha when the header declares an alpha channel, else unused (opaque).</item>
    /// </list>
    /// </summary>
    internal static DibAlpha AlphaOf(ReadOnlySpan<byte> bgra, bool declared)
    {
        var pixels = MemoryMarshal.Cast<byte, uint>(bgra[..(bgra.Length & ~3)]);
        var anyAlpha = false;
        var allOpaque = true;
        var premultiplied = true;
        foreach (var pixel in pixels)
        {
            var a = pixel >> 24;
            if (a != 0) anyAlpha = true;
            if (a == 255) continue;
            allOpaque = false;
            if (premultiplied && (((pixel >> 16) & 0xFF) > a || ((pixel >> 8) & 0xFF) > a || (pixel & 0xFF) > a)) premultiplied = false;
        }
        if (!anyAlpha || allOpaque) return DibAlpha.None;
        if (premultiplied) return DibAlpha.Premultiplied;
        return declared ? DibAlpha.Straight : DibAlpha.None;
    }

    /// <summary>
    /// Every other bitmap (palette, 16 bits, run-length): given a file header and left to Windows' BMP
    /// decoder. Opaque. The header is checked first, so that a few bytes claiming to be an enormous picture
    /// cannot make the decoder reserve memory for it.
    /// </summary>
    private static byte[]? ReencodeDib(ReadOnlySpan<byte> dib)
    {
        if (dib.Length < 12) return null;
        var headerSize = BinaryPrimitives.ReadUInt32LittleEndian(dib);
        if (headerSize < 12 || headerSize > dib.Length) return null;
        long offset = headerSize;
        long width;
        long height;
        ushort bits;
        uint compression = BiRgb;
        if (headerSize == 12)
        {
            width = BinaryPrimitives.ReadUInt16LittleEndian(dib[4..]);
            height = BinaryPrimitives.ReadUInt16LittleEndian(dib[6..]);
            bits = BinaryPrimitives.ReadUInt16LittleEndian(dib[10..]);
            if (bits <= 8) offset += 3L << bits;
        }
        else
        {
            if (headerSize < 40) return null;
            width = BinaryPrimitives.ReadInt32LittleEndian(dib[4..]);
            height = Math.Abs((long)BinaryPrimitives.ReadInt32LittleEndian(dib[8..]));
            bits = BinaryPrimitives.ReadUInt16LittleEndian(dib[14..]);
            compression = BinaryPrimitives.ReadUInt32LittleEndian(dib[16..]);
            var colorsUsed = BinaryPrimitives.ReadUInt32LittleEndian(dib[32..]);
            if (colorsUsed > 256) return null;
            if (headerSize == 40 && compression == BiBitfields) offset += 12;
            if (colorsUsed != 0) offset += colorsUsed * 4L;
            else if (bits <= 8) offset += 4L << bits;
        }
        if (width <= 0 || height <= 0 || width > MaximumDimension || height > MaximumDimension) return null;
        if (bits is not (1 or 4 or 8 or 16 or 24 or 32)) return null;
        if (offset > dib.Length || dib.Length > int.MaxValue - 14) return null;
        if (compression is BiRgb or BiBitfields)
        {
            // Without compression every pixel must be there.
            var stride = (width * bits + 31) / 32 * 4;
            if (offset + stride * height > dib.Length) return null;
        }
        else if (compression is BiRle8 or BiRle4)
        {
            if (width * height > MaximumRunLengthPixels) return null;
        }
        else
        {
            return null; // A JPEG or PNG wrapped in a bitmap header is for printers, not for the clipboard.
        }

        var file = new byte[14 + dib.Length];
        file[0] = (byte)'B';
        file[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(2), (uint)file.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(10), (uint)(14 + offset));
        dib.CopyTo(file.AsSpan(14));
        using var stream = new MemoryStream(file, writable: false);
        var decoder = new BmpBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        return decoder.Frames.Count == 0 ? null : Encode(decoder.Frames[0]);
    }

    private static byte[] Encode(BitmapSource source)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(source as BitmapFrame ?? BitmapFrame.Create(source));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    // What Windows imaging throws for data it cannot read or a size it cannot hold.
    private static bool IsImageFailure(Exception error) =>
        error is NotSupportedException or FileFormatException or InvalidOperationException or ArgumentException
            or OverflowException or IOException or COMException or OutOfMemoryException;
}
