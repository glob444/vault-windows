using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vault.App.Platform;
using Vault.App.Tests.Support;

namespace Vault.App.Tests;

/// <summary>Pictures made and read back by the tests.</summary>
internal static class PlatformPictures
{
    public const uint Red = 0xFFFF0000;
    public const uint Green = 0xFF00FF00;
    public const uint Blue = 0xFF0000FF;
    public const uint White = 0xFFFFFFFF;

    /// <summary>A picture from pixels 0xAARRGGBB (alpha not premultiplied), first row on top.</summary>
    public static BitmapSource Source(int width, int height, uint[] pixels)
    {
        var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        source.Freeze();
        return source;
    }

    public static byte[] Encode(BitmapEncoder encoder, BitmapSource source)
    {
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    /// <summary>The fixture of the Swift tests: a PNG of 2 by 2 pixels with an alpha channel.</summary>
    public static byte[] PngFixture() =>
        Encode(new PngBitmapEncoder(), Source(2, 2, [Red, Green, Blue, 0x80FFFFFF]));

    public static (int Width, int Height, uint[] Pixels) Decode(byte[] file)
    {
        using var stream = new MemoryStream(file, writable: false);
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var converted = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Bgra32, null, 0);
        var pixels = new uint[converted.PixelWidth * converted.PixelHeight];
        converted.CopyPixels(pixels, converted.PixelWidth * 4, 0);
        return (converted.PixelWidth, converted.PixelHeight, pixels);
    }

    /// <summary>
    /// A bitmap without file header as the clipboard holds it. <paramref name="pixels"/> are the stored
    /// values (0xAARRGGBB as they lie in memory), first row on top.
    /// </summary>
    public static byte[] Dib(int width, int height, uint[] pixels, int bits = 32, bool topDown = false, int header = 40,
        bool bitfields = false, uint alphaMask = 0, bool repeatMasks = false)
    {
        var stride = (width * bits + 31) / 32 * 4;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((uint)header);
        writer.Write(width);
        writer.Write(topDown ? -height : height);
        writer.Write((ushort)1);
        writer.Write((ushort)bits);
        writer.Write(bitfields ? 3u : 0u);
        writer.Write((uint)(stride * height));
        writer.Write(2835);
        writer.Write(2835);
        writer.Write(0u);
        writer.Write(0u);
        void Masks()
        {
            writer.Write(0x00FF0000u);
            writer.Write(0x0000FF00u);
            writer.Write(0x000000FFu);
        }
        if (header > 40)
        {
            Masks();
            if (header >= 56) writer.Write(alphaMask);
            while (stream.Length < header) writer.Write((byte)0);
            if (repeatMasks) Masks();
        }
        else if (bitfields)
        {
            Masks();
        }
        for (var stored = 0; stored < height; stored++)
        {
            var row = topDown ? stored : height - 1 - stored;
            var written = 0;
            for (var column = 0; column < width; column++)
            {
                var pixel = pixels[row * width + column];
                writer.Write((byte)pixel);
                writer.Write((byte)(pixel >> 8));
                writer.Write((byte)(pixel >> 16));
                written += 3;
                if (bits == 32)
                {
                    writer.Write((byte)(pixel >> 24));
                    written++;
                }
            }
            for (; written < stride; written++) writer.Write((byte)0);
        }
        writer.Flush();
        return stream.ToArray();
    }
}

/// <summary>The paste tests of the Swift app (PasteAttachmentsTests.swift) on the in-memory pasteboard, and the pasteboard itself.</summary>
public sealed class PlatformPasteAttachmentTests
{
    [Fact]
    public void ScreenshotBecomesATimestampedPng()
    {
        var board = new MemoryPasteboard();
        var png = PlatformPictures.PngFixture();
        board.SetData(png, PasteboardImageFormat.Png);
        var now = new DateTimeOffset(new DateTime(2026, 11, 17, 9, 5, 7, DateTimeKind.Local));

        var items = PastedAttachment.Read(board, now);

        Assert.Equal([new PastedAttachment("Pasted image 2026-11-17 at 09.05.07.png", png)], items);
        Assert.Equal(png, items[0].Data);
    }

    [Fact]
    public void TheNameUsesTheLocalTimeOfTheMoment()
    {
        var board = new MemoryPasteboard();
        board.SetData(PlatformPictures.PngFixture(), PasteboardImageFormat.Png);
        var local = new DateTime(2026, 1, 2, 23, 59, 58, DateTimeKind.Local);

        // The same moment written in another time zone gives the same name.
        var name = PastedAttachment.Read(board, new DateTimeOffset(local).ToOffset(TimeSpan.FromHours(13)))[0].Filename;

        Assert.Equal("Pasted image 2026-01-02 at 23.59.58.png", name);
        Assert.StartsWith("Pasted image 2", PastedAttachment.Read(board)[0].Filename, StringComparison.Ordinal);
    }

    [Fact]
    public void TiffImageIsConvertedToPng()
    {
        var board = new MemoryPasteboard();
        var tiff = PlatformPictures.Encode(new TiffBitmapEncoder(), PlatformPictures.Source(2, 2, [PlatformPictures.Red, PlatformPictures.Green, PlatformPictures.Blue, 0x80FFFFFF]));
        board.SetData(tiff, PasteboardImageFormat.Tiff);

        var item = Assert.Single(PastedAttachment.Read(board));

        Assert.EndsWith(".png", item.Filename, StringComparison.Ordinal);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, item.Data[..4]);
        var (width, height, pixels) = PlatformPictures.Decode(item.Data);
        Assert.Equal((2, 2), (width, height));
        Assert.Equal([PlatformPictures.Red, PlatformPictures.Green, PlatformPictures.Blue, 0x80FFFFFF], pixels);
    }

    [Fact]
    public void TextIsLeftToTheFocusedField()
    {
        var board = new MemoryPasteboard();
        Assert.NotNull(board.SetString("a note"));
        Assert.Empty(PastedAttachment.Read(board));
        Assert.True(board.ClearContents());
        Assert.Empty(PastedAttachment.Read(board));
    }

    [Fact]
    public void TextWinsOverAPictureAndEmptyTextDoesNot()
    {
        var board = new MemoryPasteboard();
        Assert.NotNull(board.SetString("a note"));
        board.SetData(PlatformPictures.PngFixture(), PasteboardImageFormat.Png);
        Assert.Empty(PastedAttachment.Read(board));

        Assert.NotNull(board.SetString(""));
        board.SetData(PlatformPictures.PngFixture(), PasteboardImageFormat.Png);
        _ = Assert.Single(PastedAttachment.Read(board));
    }

    [Fact]
    public void CopiedFilesAttachButFoldersAreSkipped()
    {
        using var root = new PlatformTempFolder();
        var file = root.File("receipt.pdf", "pdf");
        var folder = root.Folder("Folder");

        var board = new MemoryPasteboard();
        board.WriteFiles([file, folder]);
        Assert.Equal([new PastedAttachment("receipt.pdf", "pdf"u8.ToArray())], PastedAttachment.Read(board));

        // Only a folder: nothing to attach, and its name is not pasted as an image.
        var folderOnly = new MemoryPasteboard();
        folderOnly.WriteFiles([folder]);
        Assert.Empty(PastedAttachment.Read(folderOnly));
    }

    [Fact]
    public void FilesWinOverTextAndPicturesAndAMissingFileIsSkipped()
    {
        using var root = new PlatformTempFolder();
        var first = root.File("één.txt", "one");
        var second = root.File("two.bin", [0, 1, 2, 255]);
        var empty = root.File("empty.dat", []);

        var board = new MemoryPasteboard();
        Assert.NotNull(board.SetString("één.txt"));
        board.SetData(PlatformPictures.PngFixture(), PasteboardImageFormat.Png);
        board.WriteFiles([first, Path.Combine(root.Path, "gone.txt"), second, empty]);

        Assert.Equal(
            [new PastedAttachment("één.txt", "one"u8.ToArray()), new PastedAttachment("two.bin", [0, 1, 2, 255]), new PastedAttachment("empty.dat", [])],
            PastedAttachment.Read(board));

        // A file that is gone, alone: nothing, and the picture is not taken instead.
        var gone = new MemoryPasteboard();
        gone.SetData(PlatformPictures.PngFixture(), PasteboardImageFormat.Png);
        gone.WriteFiles([Path.Combine(root.Path, "gone.txt")]);
        Assert.Empty(PastedAttachment.Read(gone));
    }

    [Fact]
    public void APictureNothingCanReadAttachesNothing()
    {
        var board = new MemoryPasteboard();
        board.SetData([1, 2, 3, 4, 5], PasteboardImageFormat.Png);
        board.SetData([9, 9, 9], PasteboardImageFormat.Tiff);
        board.SetData(new byte[64], PasteboardImageFormat.Dib);
        Assert.Null(board.ReadImageAsPng());
        Assert.Empty(PastedAttachment.Read(board));
        Assert.Empty(PastedAttachment.Read(new MemoryPasteboard()));
    }

    [Fact]
    public void AttachmentsCompareByNameAndContent()
    {
        var one = new PastedAttachment("a.png", [1, 2, 3]);
        Assert.Equal(one, new PastedAttachment("a.png", [1, 2, 3]));
        Assert.Equal(one.GetHashCode(), new PastedAttachment("a.png", [1, 2, 3]).GetHashCode());
        Assert.NotEqual(one, new PastedAttachment("A.png", [1, 2, 3]));
        Assert.NotEqual(one, new PastedAttachment("a.png", [1, 2, 4]));
        Assert.NotEqual(one, new PastedAttachment("a.png", [1, 2]));
        Assert.False(one.Equals(null));
    }

    [Fact]
    public void OnlyPlainControlVIsAPaste()
    {
        Assert.True(PasteShortcut.IsPaste(Key.V, ModifierKeys.Control));
        Assert.False(PasteShortcut.IsPaste(Key.V, ModifierKeys.Control | ModifierKeys.Shift));
        Assert.False(PasteShortcut.IsPaste(Key.V, ModifierKeys.Control | ModifierKeys.Alt));
        Assert.False(PasteShortcut.IsPaste(Key.V, ModifierKeys.Control | ModifierKeys.Windows));
        Assert.False(PasteShortcut.IsPaste(Key.V, ModifierKeys.None));
        Assert.False(PasteShortcut.IsPaste(Key.C, ModifierKeys.Control));
        // Windows only: the other paste key of every Windows text box.
        Assert.True(PasteShortcut.IsPaste(Key.Insert, ModifierKeys.Shift));
        Assert.False(PasteShortcut.IsPaste(Key.Insert, ModifierKeys.None));
        Assert.False(PasteShortcut.IsPaste(Key.Insert, ModifierKeys.Control));
        Assert.False(PasteShortcut.IsPaste(Key.Insert, ModifierKeys.Shift | ModifierKeys.Control));
        _ = Assert.Throws<ArgumentNullException>(() => PasteShortcut.IsPaste(null!));
    }

    [Fact]
    public void TheMemoryPasteboardCountsEveryChange()
    {
        var board = new MemoryPasteboard();
        var counts = new List<int> { board.ChangeCount };
        var written = board.SetString("one");
        Assert.Equal(board.ChangeCount, written);
        counts.Add(board.ChangeCount);
        board.SetData(PlatformPictures.PngFixture(), PasteboardImageFormat.Png);
        counts.Add(board.ChangeCount);
        board.WriteFiles(["C:\\nowhere\\x.txt"]);
        counts.Add(board.ChangeCount);
        Assert.True(board.ClearContents());
        counts.Add(board.ChangeCount);
        Assert.Equal(counts.Count, counts.Distinct().Count());
        Assert.Null(board.ReadString());
        Assert.Empty(board.ReadFilePaths());
        Assert.Null(board.ReadImageAsPng());
    }

    [Fact]
    public void WritingTextReplacesEverything()
    {
        var board = new MemoryPasteboard();
        board.SetData(PlatformPictures.PngFixture(), PasteboardImageFormat.Png);
        board.WriteFiles(["C:\\nowhere\\x.txt"]);
        Assert.NotNull(board.SetString("secret"));
        Assert.Equal("secret", board.ReadString());
        Assert.Empty(board.ReadFilePaths());
        Assert.Null(board.ReadImageAsPng());
    }

    [Fact]
    public void TheMemoryPasteboardClearsOnlyWhatIsStillThere()
    {
        var board = new MemoryPasteboard();
        var copied = board.SetString("code") ?? throw new InvalidOperationException();

        // Something else was copied since.
        var later = board.SetString("something else") ?? throw new InvalidOperationException();
        Assert.Equal(PasteboardClearResult.Changed, board.ClearIfUnchanged(copied));
        Assert.Equal("something else", board.ReadString());

        // Another program holds the clipboard.
        board.IsBusy = true;
        Assert.Equal(PasteboardClearResult.Busy, board.ClearIfUnchanged(later));
        Assert.Null(board.SetString("x"));
        Assert.False(board.ClearContents());
        Assert.Equal("something else", board.ReadString());
        Assert.Equal(later, board.ChangeCount);

        board.IsBusy = false;
        Assert.Equal(PasteboardClearResult.Cleared, board.ClearIfUnchanged(later));
        Assert.Null(board.ReadString());
        Assert.Equal(PasteboardClearResult.Changed, board.ClearIfUnchanged(later));
    }

    [Fact]
    public void DataOfOneFormatReplacesOnlyThatFormat()
    {
        var board = new MemoryPasteboard();
        var data = new byte[] { 1, 2, 3 };
        board.SetData(data, PasteboardImageFormat.Png);
        data[0] = 9; // The pasteboard keeps its own copy.
        board.SetData(PlatformPictures.PngFixture(), PasteboardImageFormat.Png);
        Assert.Equal(PlatformPictures.PngFixture(), board.ReadImageAsPng());
    }
}

/// <summary>Turning what a clipboard holds into PNG.</summary>
public sealed class PlatformClipboardImageTests
{
    private static uint[] Pixels(byte[]? png)
    {
        Assert.NotNull(png);
        Assert.True(ClipboardImage.HasPngSignature(png));
        return PlatformPictures.Decode(png).Pixels;
    }

    private static readonly uint[] Six = [PlatformPictures.Red, PlatformPictures.Green, PlatformPictures.Blue, PlatformPictures.White, 0xFF102030, 0xFF000000];

    [Fact]
    public void ABottomUpBitmapOf24BitsWithRowPadding()
    {
        var dib = PlatformPictures.Dib(3, 2, Six, bits: 24);
        Assert.Equal(40 + 2 * 12, dib.Length);
        var (width, height, pixels) = PlatformPictures.Decode(ClipboardImage.DibToPng(dib)!);
        Assert.Equal((3, 2), (width, height));
        Assert.Equal(Six, pixels);
    }

    [Fact]
    public void ATopDownBitmapOf24Bits() =>
        Assert.Equal(Six, Pixels(ClipboardImage.DibToPng(PlatformPictures.Dib(3, 2, Six, bits: 24, topDown: true))));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A32BitBitmapWhoseFourthByteIsUnusedIsOpaque(bool topDown)
    {
        // What Print Screen puts on the clipboard: the fourth byte is zero everywhere.
        var stored = Six.Select(pixel => pixel & 0x00FFFFFF).ToArray();
        Assert.Equal(Six, Pixels(ClipboardImage.DibToPng(PlatformPictures.Dib(3, 2, stored, topDown: topDown))));
        // And 255 everywhere.
        Assert.Equal(Six, Pixels(ClipboardImage.DibToPng(PlatformPictures.Dib(3, 2, Six, topDown: topDown))));
    }

    [Theory]
    [InlineData(40, false)]
    [InlineData(124, true)]
    public void PremultipliedTransparencyIsKept(int header, bool bitfields)
    {
        // Half transparent red and a fully transparent pixel, colour already multiplied by alpha.
        uint[] stored = [0x80800000, 0x00000000, 0xFF00FF00, 0x40000040];
        var pixels = Pixels(ClipboardImage.DibToPng(PlatformPictures.Dib(2, 2, stored, header: header, bitfields: bitfields,
            alphaMask: header > 40 ? 0xFF000000 : 0)));
        Assert.Equal(0x80u, pixels[0] >> 24);
        Assert.InRange((pixels[0] >> 16) & 0xFF, 0xFDu, 0xFFu);
        Assert.Equal(0u, pixels[0] & 0xFFFF);
        Assert.Equal(0u, pixels[1] >> 24);
        Assert.Equal(PlatformPictures.Green, pixels[2]);
        Assert.Equal(0x40u, pixels[3] >> 24);
        Assert.InRange(pixels[3] & 0xFF, 0xFDu, 0xFFu);
    }

    [Fact]
    public void StraightTransparencyIsKeptOnlyWhenTheHeaderDeclaresIt()
    {
        // Colour above alpha: cannot be premultiplied.
        uint[] stored = [0x40FF0000, 0xFF00FF00, 0x800000FF, 0x10FFFFFF];
        var declared = PlatformPictures.Dib(2, 2, stored, header: 124, bitfields: true, alphaMask: 0xFF000000);
        Assert.Equal(stored, Pixels(ClipboardImage.DibToPng(declared)));

        // The same pixels without a declared alpha channel: the fourth byte is noise, the picture opaque.
        var undeclared = PlatformPictures.Dib(2, 2, stored);
        Assert.Equal(stored.Select(pixel => pixel | 0xFF000000).ToArray(), Pixels(ClipboardImage.DibToPng(undeclared)));
        var noMask = PlatformPictures.Dib(2, 2, stored, header: 124, bitfields: true, alphaMask: 0);
        Assert.Equal(stored.Select(pixel => pixel | 0xFF000000).ToArray(), Pixels(ClipboardImage.DibToPng(noMask)));
    }

    [Theory]
    [InlineData(40)]
    [InlineData(52)]
    [InlineData(56)]
    [InlineData(108)]
    [InlineData(124)]
    public void EveryHeaderSizeWithColourMasks(int header)
    {
        var dib = PlatformPictures.Dib(3, 2, Six, header: header, bitfields: true, alphaMask: header >= 56 ? 0xFF000000 : 0);
        Assert.Equal(Six, Pixels(ClipboardImage.DibToPng(dib)));
    }

    [Fact]
    public void TheMasksWindowsRepeatsAfterTheHeaderAreNotTakenForPixels()
    {
        // Windows makes such a bitmap when it derives CF_DIBV5 from another format.
        var dib = PlatformPictures.Dib(3, 2, Six, header: 124, bitfields: true, alphaMask: 0xFF000000, repeatMasks: true);
        Assert.Equal(Six, Pixels(ClipboardImage.DibToPng(dib)));
    }

    [Fact]
    public void APaletteBitmapGoesThroughWindowsOwnDecoder()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(40u);
        writer.Write(2);
        writer.Write(2);
        writer.Write((ushort)1);
        writer.Write((ushort)8);
        writer.Write(0u);
        writer.Write(8u);
        writer.Write(2835);
        writer.Write(2835);
        writer.Write(2u); // Two colours in the palette.
        writer.Write(0u);
        writer.Write(0x00FF0000u); // 0: red
        writer.Write(0x000000FFu); // 1: blue
        writer.Write(new byte[] { 1, 0, 0, 0 }); // Bottom row: blue, red.
        writer.Write(new byte[] { 0, 1, 0, 0 }); // Top row: red, blue.
        writer.Flush();

        var pixels = Pixels(ClipboardImage.DibToPng(stream.ToArray()));

        Assert.Equal([PlatformPictures.Red, PlatformPictures.Blue, PlatformPictures.Blue, PlatformPictures.Red], pixels);
    }

    [Fact]
    public void DataThatIsNotABitmapGivesNothing()
    {
        Assert.Null(ClipboardImage.DibToPng([]));
        Assert.Null(ClipboardImage.DibToPng(new byte[11]));
        Assert.Null(ClipboardImage.DibToPng(new byte[40]));
        Assert.Null(ClipboardImage.DibToPng(Enumerable.Repeat((byte)0xAB, 500).ToArray()));

        var good = PlatformPictures.Dib(3, 2, Six);
        byte[] With(int offset, int value)
        {
            var copy = (byte[])good.Clone();
            BitConverter.TryWriteBytes(copy.AsSpan(offset), value);
            return copy;
        }
        Assert.Null(ClipboardImage.DibToPng(With(4, 0))); // No width.
        Assert.Null(ClipboardImage.DibToPng(With(4, -3)));
        Assert.Null(ClipboardImage.DibToPng(With(8, 0))); // No height.
        Assert.Null(ClipboardImage.DibToPng(With(8, int.MinValue)));
        Assert.Null(ClipboardImage.DibToPng(With(4, ClipboardImage.MaximumDimension + 1)));
        Assert.Null(ClipboardImage.DibToPng(With(8, ClipboardImage.MaximumDimension + 1)));
        Assert.Null(ClipboardImage.DibToPng(With(0, 4000))); // A header longer than the data.
        Assert.Null(ClipboardImage.DibToPng(With(32, 100_000))); // More palette colours than can be.
    }

    [Fact]
    public void BrokenBitmapsNeverThrow()
    {
        var good = PlatformPictures.Dib(4, 4, Enumerable.Repeat(PlatformPictures.Red, 16).ToArray(), header: 124, bitfields: true, alphaMask: 0xFF000000);
        var random = new Random(20261217);
        for (var round = 0; round < 400; round++)
        {
            var copy = (byte[])good.Clone();
            for (var change = 0; change < 3; change++) copy[random.Next(0, 60)] = (byte)random.Next(256);
            var result = ClipboardImage.DibToPng(copy.AsSpan(0, random.Next(0, copy.Length + 1)));
            if (result is not null) Assert.True(ClipboardImage.HasPngSignature(result));
        }
    }

    [Fact]
    public void APngFileIsCutAtItsEnd()
    {
        var png = PlatformPictures.PngFixture();
        Assert.Same(png, ClipboardImage.TrimToPngEnd(png));
        Assert.Equal(png, ClipboardImage.TrimToPngEnd([.. png, 0, 0, 0, 0, 0, 0, 0]));
        Assert.Equal(png, ClipboardImage.TrimToPngEnd([.. png, .. new byte[4096]]));

        byte[] notPng = [1, 2, 3];
        Assert.Same(notPng, ClipboardImage.TrimToPngEnd(notPng));
        // Cut in the middle, or with a chunk length that points beyond the data: left alone.
        var cut = png[..(png.Length - 5)];
        Assert.Same(cut, ClipboardImage.TrimToPngEnd(cut));
        var wrong = (byte[])png.Clone();
        wrong[8] = 0x7F;
        Assert.Same(wrong, ClipboardImage.TrimToPngEnd(wrong));
        byte[] signatureOnly = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        Assert.Same(signatureOnly, ClipboardImage.TrimToPngEnd(signatureOnly));
    }

    [Fact]
    public void WhatWindowsCanOpenIsDecodable()
    {
        Assert.True(ClipboardImage.IsDecodable(PlatformPictures.PngFixture()));
        Assert.False(ClipboardImage.IsDecodable([]));
        Assert.False(ClipboardImage.IsDecodable([1, 2, 3, 4]));
        Assert.False(ClipboardImage.IsDecodable([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4, 5, 6, 7, 8]));
        Assert.False(ClipboardImage.IsDecodable(Encoding.UTF8.GetBytes("<html>not a picture</html>")));
    }

    [Fact]
    public void OtherPictureFilesAreWrittenAsPng()
    {
        var source = PlatformPictures.Source(3, 2, Six);
        Assert.Equal(Six, Pixels(ClipboardImage.Reencode(PlatformPictures.Encode(new TiffBitmapEncoder(), source))));
        Assert.Equal(Six, Pixels(ClipboardImage.Reencode(PlatformPictures.Encode(new BmpBitmapEncoder(), source))));
        Assert.Equal(6, Pixels(ClipboardImage.Reencode(PlatformPictures.Encode(new JpegBitmapEncoder(), source))).Length);
        Assert.Equal(6, Pixels(ClipboardImage.Reencode(PlatformPictures.Encode(new GifBitmapEncoder(), source))).Length);
        Assert.Null(ClipboardImage.Reencode([1, 2, 3]));
        Assert.Null(ClipboardImage.Reencode([]));
    }

    [Fact]
    public void PngIsPassedThroughAndOtherFormatsAreTriedInTheOrderOffered()
    {
        var png = PlatformPictures.PngFixture();
        var red = PlatformPictures.Dib(1, 1, [PlatformPictures.Red]);
        var blue = PlatformPictures.Encode(new TiffBitmapEncoder(), PlatformPictures.Source(1, 1, [PlatformPictures.Blue]));

        // PNG that decodes: the very bytes, wherever it stands.
        Assert.Same(png, ClipboardImage.ToPng([(PasteboardImageFormat.Dib, red), (PasteboardImageFormat.Png, png)]));
        // PNG that does not decode: the next format.
        Assert.Equal([PlatformPictures.Red], Pixels(ClipboardImage.ToPng([(PasteboardImageFormat.Png, [1, 2, 3]), (PasteboardImageFormat.Dib, red), (PasteboardImageFormat.Tiff, blue)])));
        Assert.Equal([PlatformPictures.Blue], Pixels(ClipboardImage.ToPng([(PasteboardImageFormat.Tiff, blue), (PasteboardImageFormat.DibV5, red)])));
        // A format that does not decode is passed over.
        Assert.Equal([PlatformPictures.Blue], Pixels(ClipboardImage.ToPng([(PasteboardImageFormat.Dib, new byte[50]), (PasteboardImageFormat.Tiff, blue)])));
        Assert.Null(ClipboardImage.ToPng([]));
        Assert.Null(ClipboardImage.ToPng([(PasteboardImageFormat.Png, [1, 2, 3])]));
    }

    [Fact]
    public void OnlyTheFormatsNeededAreRead()
    {
        var png = PlatformPictures.PngFixture();
        var asked = new List<PasteboardImageFormat>();
        var result = ClipboardImage.ToPng([PasteboardImageFormat.DibV5, PasteboardImageFormat.Png, PasteboardImageFormat.Tiff], format =>
        {
            asked.Add(format);
            return format == PasteboardImageFormat.Png ? png : throw new InvalidOperationException("Read without need.");
        });
        Assert.Same(png, result);
        Assert.Equal([PasteboardImageFormat.Png], asked);

        // A format that cannot be read is passed over.
        Assert.Null(ClipboardImage.ToPng([PasteboardImageFormat.Png, PasteboardImageFormat.Dib], _ => null));
    }

    [Theory]
    [InlineData(new uint[] { 0x00112233, 0x00FFFFFF }, true, (int)ClipboardImage.DibAlpha.None)] // Unused.
    [InlineData(new uint[] { 0xFF112233, 0xFFFFFFFF }, false, (int)ClipboardImage.DibAlpha.None)] // Opaque.
    [InlineData(new uint[] { 0x80101010, 0xFFFFFFFF }, false, (int)ClipboardImage.DibAlpha.Premultiplied)]
    [InlineData(new uint[] { 0x80808080, 0x00000000 }, true, (int)ClipboardImage.DibAlpha.Premultiplied)]
    [InlineData(new uint[] { 0x10FFFFFF, 0xFFFFFFFF }, true, (int)ClipboardImage.DibAlpha.Straight)]
    [InlineData(new uint[] { 0x10FFFFFF, 0xFFFFFFFF }, false, (int)ClipboardImage.DibAlpha.None)]
    [InlineData(new uint[] { 0x00000001 }, true, (int)ClipboardImage.DibAlpha.None)] // Colour without any alpha anywhere: unused.
    [InlineData(new uint[0], true, (int)ClipboardImage.DibAlpha.None)]
    public void WhatTheFourthByteMeans(uint[] pixels, bool declared, int expected)
    {
        var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(pixels.AsSpan());
        Assert.Equal((ClipboardImage.DibAlpha)expected, ClipboardImage.AlphaOf(bytes, declared));
    }
}

/// <summary>The real clipboard as another program fills and reads it.</summary>
internal static unsafe class PlatformClipboard
{
    public const string Exclude = "ExcludeClipboardContentFromMonitorProcessing";
    public const string History = "CanIncludeInClipboardHistory";
    public const string Cloud = "CanUploadToCloudClipboard";

    public static uint Format(string name)
    {
        var format = AppNative.RegisterClipboardFormatW(name);
        Assert.NotEqual(0u, format);
        return format;
    }

    /// <summary>
    /// Replaces the clipboard's content as a copying program does. Test data is marked like Vault's own
    /// text, so that it does not land in the clipboard history of the person running the tests.
    /// </summary>
    public static void Put(params (uint Format, byte[] Data)[] items)
    {
        using var owner = new HiddenWindow("Vault platform test clipboard", static (int _, nint _, nint _, ref bool _) => 0);
        Open(owner.Handle);
        try
        {
            Assert.True(AppNative.EmptyClipboard());
            foreach (var (format, data) in items.Append((Format(Exclude), new byte[4])))
            {
                using var memory = AppNative.GlobalAlloc(AppNative.GmemMoveable | AppNative.GmemZeroInit, (nuint)Math.Max(1, data.Length));
                Assert.False(memory.IsInvalid);
                var pointer = AppNative.GlobalLock(memory.DangerousGetHandle());
                Assert.True(pointer is not null);
                data.CopyTo(new Span<byte>(pointer, data.Length));
                _ = AppNative.GlobalUnlock(memory.DangerousGetHandle());
                Assert.NotEqual((nint)0, AppNative.SetClipboardData(format, memory));
                memory.Relinquish();
            }
        }
        finally
        {
            _ = AppNative.CloseClipboard();
        }
    }

    public static bool Has(uint format) => PlatformTestNative.IsClipboardFormatAvailable(format);

    public static int FormatCount => PlatformTestNative.CountClipboardFormats();

    public static byte[]? Bytes(uint format)
    {
        Open(0);
        try
        {
            var handle = AppNative.GetClipboardData(format);
            if (handle == 0) return null;
            var pointer = AppNative.GlobalLock(handle);
            if (pointer is null) return null;
            try
            {
                return new ReadOnlySpan<byte>(pointer, (int)AppNative.GlobalSize(handle)).ToArray();
            }
            finally
            {
                _ = AppNative.GlobalUnlock(handle);
            }
        }
        finally
        {
            _ = AppNative.CloseClipboard();
        }
    }

    /// <summary>What File Explorer puts on the clipboard for copied files: a DROPFILES header and the paths.</summary>
    public static byte[] DropList(params string[] paths)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.Unicode);
        writer.Write(20u); // Where the paths start.
        writer.Write(0);
        writer.Write(0);
        writer.Write(0);
        writer.Write(1); // The paths are UTF-16.
        foreach (var path in paths)
        {
            writer.Write(Encoding.Unicode.GetBytes(path));
            writer.Write((ushort)0);
        }
        writer.Write((ushort)0);
        writer.Flush();
        return stream.ToArray();
    }

    public static byte[] Text(string text) => Encoding.Unicode.GetBytes(text + "\0");

    /// <summary>
    /// Other programs (the clipboard history, a remote-desktop session) look at the clipboard right after
    /// every change and hold it open for a moment. The app tries again on its next tick; a test tries again here.
    /// </summary>
    public static T Retry<T>(Func<T> call, Func<T, bool> succeeded)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var result = call();
            if (succeeded(result) || watch.Elapsed > PlatformWait.Short) return result;
            Thread.Sleep(10);
        }
    }

    private static void Open(nint owner)
    {
        var watch = Stopwatch.StartNew();
        while (!AppNative.OpenClipboard(owner))
        {
            Assert.True(watch.Elapsed < PlatformWait.Short, "Another program kept the clipboard open for ten seconds.");
            Thread.Sleep(5);
        }
    }

    /// <summary>Another thread that holds the clipboard open, as another program would, until disposed.</summary>
    public sealed class Holder : IDisposable
    {
        private readonly ManualResetEventSlim held = new();
        private readonly ManualResetEventSlim release = new();
        private readonly Thread thread;
        private bool opened;

        public Holder()
        {
            thread = new Thread(() =>
            {
                var watch = Stopwatch.StartNew();
                while (!(opened = AppNative.OpenClipboard(0)) && watch.Elapsed < PlatformWait.Short) Thread.Sleep(5);
                held.Set();
                release.Wait();
                if (opened) _ = AppNative.CloseClipboard();
            })
            {
                IsBackground = true,
                Name = "Vault platform test clipboard holder",
            };
            thread.Start();
            held.Wait();
            if (!opened)
            {
                Dispose();
                Assert.Fail("The test could not open the clipboard to hold it.");
            }
        }

        public void Dispose()
        {
            release.Set();
            thread.Join();
            held.Dispose();
            release.Dispose();
        }
    }
}

/// <summary>
/// The real Windows clipboard. These tests replace whatever the person running them had copied; they
/// restore nothing and leave the clipboard empty.
/// </summary>
[Collection(WpfCollection.Name)]
public sealed class PlatformSystemPasteboardTests
{
    /// <summary>Runs on the user-interface thread with a pasteboard, and leaves the clipboard empty whatever happens.</summary>
    private static void WithClipboard(Action<SystemPasteboard> test) => StaTest.Run(() =>
    {
        var board = new SystemPasteboard();
        try
        {
            test(board);
        }
        finally
        {
            var cleared = PlatformClipboard.Retry(board.ClearContents, done => done);
            board.Dispose();
            Assert.True(cleared, "The clipboard could not be emptied after the test.");
            Assert.Equal(0, PlatformClipboard.FormatCount);
        }
    });

    private static int Copy(SystemPasteboard board, string text) =>
        PlatformClipboard.Retry(() => board.SetString(text), count => count is not null) ?? throw new InvalidOperationException("The clipboard stayed busy.");

    private static string? Text(SystemPasteboard board) => PlatformClipboard.Retry(board.ReadString, text => text is not null);

    private static byte[]? Picture(SystemPasteboard board) => PlatformClipboard.Retry(board.ReadImageAsPng, png => png is not null);

    private static IReadOnlyList<string> Files(SystemPasteboard board) => PlatformClipboard.Retry(board.ReadFilePaths, paths => paths.Count > 0);

    [Theory]
    [InlineData("hunter2")]
    [InlineData("")]
    [InlineData("  spaces and\ttabs\r\nand lines\n")]
    [InlineData("Ünïcödé – 密码 – пароль – 🔐👩‍💻")]
    public void TextComesBackAsItWasCopied(string text) => WithClipboard(board =>
    {
        var count = Copy(board, text);
        Assert.Equal(board.ChangeCount, count);
        Assert.Equal(text, Text(board));
        // As another program finds it: UTF-16 with a terminating zero.
        var raw = PlatformClipboard.Retry(() => PlatformClipboard.Bytes(AppNative.CfUnicodeText), bytes => bytes is not null) ?? throw new InvalidOperationException("No text.");
        Assert.Equal(PlatformClipboard.Text(text), raw[..(text.Length * 2 + 2)]);
        Assert.Empty(board.ReadFilePaths());
        Assert.Null(board.ReadImageAsPng());
    });

    [Fact]
    public void ALongTextComesBackWhole() => WithClipboard(board =>
    {
        var text = string.Concat(Enumerable.Range(0, 100_000).Select(index => (char)('a' + index % 26))) + "é";
        _ = Copy(board, text);
        Assert.Equal(text, Text(board));
    });

    [Fact]
    public void CopiedTextIsKeptOutOfTheHistoryAndOffOtherDevices() => WithClipboard(board =>
    {
        _ = Copy(board, "a password");
        Assert.True(PlatformClipboard.Has(PlatformClipboard.Format(PlatformClipboard.Exclude)));
        Assert.True(PlatformClipboard.Has(AppNative.CfUnicodeText));
        var history = PlatformClipboard.Retry(() => PlatformClipboard.Bytes(PlatformClipboard.Format(PlatformClipboard.History)), bytes => bytes is not null);
        var cloud = PlatformClipboard.Bytes(PlatformClipboard.Format(PlatformClipboard.Cloud));
        // A 32-bit zero: "no".
        Assert.Equal(new byte[4], (history ?? throw new InvalidOperationException("No history marker."))[..4]);
        Assert.Equal(new byte[4], (cloud ?? throw new InvalidOperationException("No cloud marker."))[..4]);
    });

    [Fact]
    public void EveryCopyChangesTheCountAndReadingDoesNot() => WithClipboard(board =>
    {
        var first = Copy(board, "one");
        _ = Text(board);
        _ = board.ReadFilePaths();
        _ = board.ReadImageAsPng();
        Assert.Equal(first, board.ChangeCount);
        var second = Copy(board, "one");
        Assert.NotEqual(first, second);
        Assert.Equal(second, board.ChangeCount);
        Assert.True(PlatformClipboard.Retry(board.ClearContents, done => done));
        Assert.NotEqual(second, board.ChangeCount);
        Assert.Null(board.ReadString());
    });

    [Fact]
    public void TheClipboardIsClearedOnlyWhileItStillHoldsWhatVaultCopied() => WithClipboard(board =>
    {
        var count = Copy(board, "123456");
        Assert.Equal(PasteboardClearResult.Cleared, PlatformClipboard.Retry(() => board.ClearIfUnchanged(count), result => result != PasteboardClearResult.Busy));
        Assert.Equal(0, PlatformClipboard.FormatCount);
        Assert.Null(board.ReadString());

        // The user copied something else in another program meanwhile: it is not touched.
        count = Copy(board, "654321");
        PlatformClipboard.Put((AppNative.CfUnicodeText, PlatformClipboard.Text("the user's own text")));
        Assert.Equal(PasteboardClearResult.Changed, board.ClearIfUnchanged(count));
        Assert.Equal("the user's own text", Text(board));

        // A count from long ago never matches.
        Assert.Equal(PasteboardClearResult.Changed, board.ClearIfUnchanged(count - 1000));
        Assert.Equal("the user's own text", Text(board));
    });

    [Fact]
    public void WhileAnotherProgramHoldsTheClipboardEveryCallGivesUpQuicklyAndNothingThrows() => WithClipboard(board =>
    {
        var count = Copy(board, "held");
        Assert.Equal("held", Text(board));
        var watch = Stopwatch.StartNew();
        using (new PlatformClipboard.Holder())
        {
            watch.Restart();
            Assert.Equal(PasteboardClearResult.Busy, board.ClearIfUnchanged(count));
            Assert.Null(board.SetString("other"));
            Assert.False(board.ClearContents());
            Assert.Null(board.ReadString());
            Assert.Empty(board.ReadFilePaths());
            Assert.Null(board.ReadImageAsPng());
            watch.Stop();
            Assert.Equal(count, board.ChangeCount);
        }
        // Six calls, each bounded by its ten attempts.
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(3));
        Assert.True(SystemPasteboard.OpenAttempts * SystemPasteboard.RetryDelayMilliseconds <= 50);

        // Nothing was changed, and the next tick succeeds.
        Assert.Equal("held", Text(board));
        Assert.Equal(PasteboardClearResult.Cleared, PlatformClipboard.Retry(() => board.ClearIfUnchanged(count), result => result != PasteboardClearResult.Busy));
    });

    [Fact]
    public void CallsFromAnotherThreadAreCarriedOutOnTheOwningThread() => WithClipboard(board =>
    {
        var work = Task.Run(() =>
        {
            var count = PlatformClipboard.Retry(() => board.SetString("from a worker"), result => result is not null);
            var text = PlatformClipboard.Retry(board.ReadString, result => result is not null);
            var cleared = PlatformClipboard.Retry(() => board.ClearIfUnchanged(count ?? 0), result => result != PasteboardClearResult.Busy);
            return (count, text, cleared);
        });
        PlatformWait.Until(() => work.IsCompleted, "the worker's clipboard calls");
        var (count, text, cleared) = work.GetAwaiter().GetResult();
        Assert.NotNull(count);
        Assert.Equal("from a worker", text);
        Assert.Equal(PasteboardClearResult.Cleared, cleared);
    });

    [Fact]
    public void WhatWasCopiedStaysAfterThePasteboardIsDisposedAndADisposedOneDoesNothing() => WithClipboard(board =>
    {
        var other = new SystemPasteboard();
        var count = Copy(other, "stays");
        other.Dispose();
        other.Dispose();

        Assert.Equal("stays", Text(board));
        Assert.Null(other.SetString("x"));
        Assert.False(other.ClearContents());
        Assert.Equal(PasteboardClearResult.Busy, other.ClearIfUnchanged(count));
        Assert.Null(other.ReadString());
        Assert.Empty(other.ReadFilePaths());
        Assert.Null(other.ReadImageAsPng());
        Assert.Equal("stays", Text(board));
    });

    [Theory]
    [InlineData("PNG")]
    [InlineData("image/png")]
    public void ACopiedPngComesBackByteForByte(string format) => WithClipboard(board =>
    {
        var png = PlatformPictures.PngFixture();
        PlatformClipboard.Put((PlatformClipboard.Format(format), png));
        Assert.Equal(png, Picture(board));
        Assert.Null(board.ReadString());
        Assert.Empty(board.ReadFilePaths());

        var now = new DateTimeOffset(new DateTime(2026, 11, 17, 9, 5, 7, DateTimeKind.Local));
        Assert.Equal([new PastedAttachment("Pasted image 2026-11-17 at 09.05.07.png", png)], PlatformClipboard.Retry(() => PastedAttachment.Read(board, now), items => items.Count > 0));
    });

    [Fact]
    public void AScreenshotAsABitmapBecomesPng() => WithClipboard(board =>
    {
        uint[] pixels = [PlatformPictures.Red, PlatformPictures.Green, PlatformPictures.Blue, PlatformPictures.White, 0xFF102030, 0xFF000000];
        // As Print Screen leaves it: 32 bits, the fourth byte unused. Windows offers CF_DIBV5 next to it.
        PlatformClipboard.Put((AppNative.CfDib, PlatformPictures.Dib(3, 2, [.. pixels.Select(pixel => pixel & 0x00FFFFFF)])));
        Assert.True(PlatformClipboard.Has(AppNative.CfDibV5));
        var (width, height, read) = PlatformPictures.Decode(Picture(board) ?? throw new InvalidOperationException("No picture."));
        Assert.Equal((3, 2), (width, height));
        Assert.Equal(pixels, read);
    });

    [Fact]
    public void ABitmapWithTransparencyKeepsIt() => WithClipboard(board =>
    {
        uint[] pixels = [0x40FF0000, 0xFF00FF00, 0x800000FF, 0x10FFFFFF];
        PlatformClipboard.Put((AppNative.CfDibV5, PlatformPictures.Dib(2, 2, pixels, header: 124, bitfields: true, alphaMask: 0xFF000000)));
        Assert.Equal(pixels, PlatformPictures.Decode(Picture(board) ?? throw new InvalidOperationException("No picture.")).Pixels);
    });

    [Fact]
    public void TheBitmapWindowsDerivesIsReadCorrectlyToo() => WithClipboard(board =>
    {
        uint[] pixels = [PlatformPictures.Red, PlatformPictures.Green, PlatformPictures.Blue, PlatformPictures.White];
        PlatformClipboard.Put((AppNative.CfDib, PlatformPictures.Dib(2, 2, pixels, bits: 24)));
        // What Windows makes of it on demand, with whatever header and masks it chooses.
        var derived = PlatformClipboard.Retry(() => PlatformClipboard.Bytes(AppNative.CfDibV5), bytes => bytes is not null);
        Assert.Equal(pixels, PlatformPictures.Decode(ClipboardImage.DibToPng(derived ?? throw new InvalidOperationException("Windows offered no CF_DIBV5.")) ?? throw new InvalidOperationException("Not converted.")).Pixels);
        Assert.Equal(pixels, PlatformPictures.Decode(Picture(board) ?? throw new InvalidOperationException("No picture.")).Pixels);
    });

    [Fact]
    public void ATiffPictureBecomesPng() => WithClipboard(board =>
    {
        uint[] pixels = [PlatformPictures.Red, PlatformPictures.Green, PlatformPictures.Blue, 0x80FFFFFF];
        PlatformClipboard.Put((AppNative.CfTiff, PlatformPictures.Encode(new TiffBitmapEncoder(), PlatformPictures.Source(2, 2, pixels))));
        Assert.Equal(pixels, PlatformPictures.Decode(Picture(board) ?? throw new InvalidOperationException("No picture.")).Pixels);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DataThatOnlyCallsItselfPngFallsBackToTheOtherFormats(bool withSignature) => WithClipboard(board =>
    {
        byte[] broken = withSignature ? [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4, 5, 6, 7, 8] : [1, 2, 3, 4, 5, 6, 7, 8];
        PlatformClipboard.Put((PlatformClipboard.Format("PNG"), broken), (AppNative.CfDib, PlatformPictures.Dib(1, 1, [PlatformPictures.Blue])));
        Assert.Equal([PlatformPictures.Blue], PlatformPictures.Decode(Picture(board) ?? throw new InvalidOperationException("No picture.")).Pixels);

        // And alone it is no picture.
        PlatformClipboard.Put((PlatformClipboard.Format("PNG"), broken));
        Assert.Null(board.ReadImageAsPng());
        Assert.Empty(PastedAttachment.Read(board));
    });

    [Fact]
    public void FilesCopiedInFileExplorerAreListedAndAttached() => WithClipboard(board =>
    {
        using var root = new PlatformTempFolder();
        var file = root.File("kwitantie – ü 密.pdf", "pdf");
        var folder = root.Folder("Folder");
        var deep = root.Folder(string.Join('\\', Enumerable.Repeat("a-rather-long-folder-name", 9)));
        var far = Path.Combine(deep, "far.txt");
        File.WriteAllText(far, "far");
        // File Explorer offers the name as text too.
        PlatformClipboard.Put((AppNative.CfHDrop, PlatformClipboard.DropList(file, folder, far)), (AppNative.CfUnicodeText, PlatformClipboard.Text(file)));

        Assert.Equal([file, folder, far], Files(board));
        Assert.Equal(
            [new PastedAttachment("kwitantie – ü 密.pdf", "pdf"u8.ToArray()), new PastedAttachment("far.txt", "far"u8.ToArray())],
            PlatformClipboard.Retry(() => PastedAttachment.Read(board), items => items.Count > 0));

        // Only a folder: nothing to attach.
        PlatformClipboard.Put((AppNative.CfHDrop, PlatformClipboard.DropList(folder)));
        Assert.Equal([folder], Files(board));
        Assert.Empty(PastedAttachment.Read(board));
    });

    [Fact]
    public void AnEmptyClipboardGivesNothing() => WithClipboard(board =>
    {
        Assert.True(PlatformClipboard.Retry(board.ClearContents, done => done));
        Assert.Null(board.ReadString());
        Assert.Empty(board.ReadFilePaths());
        Assert.Null(board.ReadImageAsPng());
        Assert.Empty(PastedAttachment.Read(board));
        Assert.True(PlatformClipboard.Retry(board.ClearContents, done => done));
    });
}
