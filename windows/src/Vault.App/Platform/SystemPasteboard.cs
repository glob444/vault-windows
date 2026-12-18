namespace Vault.App.Platform;

/// <summary>
/// The Windows clipboard (<c>NSPasteboard.general</c>). Create one for the app on the user-interface
/// thread and dispose it on exit; calls from other threads are passed to that thread.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>No call throws for a state of the clipboard. Another program may hold the clipboard open; each call
/// then tries <see cref="OpenAttempts"/> times, <see cref="RetryDelayMilliseconds"/> ms apart (under 50 ms in
/// all), and reports failure instead of waiting longer.</item>
/// <item>Text written here carries the three markers Windows defines for secrets
/// (<c>ExcludeClipboardContentFromMonitorProcessing</c>, <c>CanIncludeInClipboardHistory</c> = 0,
/// <c>CanUploadToCloudClipboard</c> = 0): it stays out of the clipboard history and off other devices.</item>
/// <item>What was copied stays on the clipboard after Vault quits, as on the Mac, unless it was cleared.</item>
/// </list>
/// </remarks>
public sealed unsafe class SystemPasteboard : IPasteboard, IDisposable
{
    internal const int OpenAttempts = 10;
    internal const int RetryDelayMilliseconds = 5;

    private readonly HiddenWindow window;
    private readonly uint excludeFormat;
    private readonly uint historyFormat;
    private readonly uint cloudFormat;
    private readonly uint pngFormat;
    private readonly uint mimePngFormat;

    public SystemPasteboard()
    {
        excludeFormat = AppNative.RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing");
        historyFormat = AppNative.RegisterClipboardFormatW("CanIncludeInClipboardHistory");
        cloudFormat = AppNative.RegisterClipboardFormatW("CanUploadToCloudClipboard");
        pngFormat = AppNative.RegisterClipboardFormatW("PNG");
        mimePngFormat = AppNative.RegisterClipboardFormatW("image/png");
        if (excludeFormat == 0 || historyFormat == 0 || cloudFormat == 0) throw AppNative.LastError("RegisterClipboardFormat");
        window = new HiddenWindow("Vault clipboard", static (int _, nint _, nint _, ref bool _) => 0);
    }

    public int ChangeCount => unchecked((int)AppNative.GetClipboardSequenceNumber());

    public int? SetString(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return OnOwnerThread(() => SetStringCore(text));
    }

    public bool ClearContents() => OnOwnerThread(() =>
    {
        if (!TryOpen()) return false;
        try
        {
            return AppNative.EmptyClipboard();
        }
        finally
        {
            _ = AppNative.CloseClipboard();
        }
    });

    public PasteboardClearResult ClearIfUnchanged(int changeCount) => OnOwnerThread(() =>
    {
        if (ChangeCount != changeCount) return PasteboardClearResult.Changed;
        if (!TryOpen()) return PasteboardClearResult.Busy;
        try
        {
            // Checked again now that no other program can write.
            if (ChangeCount != changeCount) return PasteboardClearResult.Changed;
            return AppNative.EmptyClipboard() ? PasteboardClearResult.Cleared : PasteboardClearResult.Busy;
        }
        finally
        {
            _ = AppNative.CloseClipboard();
        }
    });

    public IReadOnlyList<string> ReadFilePaths() => OnOwnerThread<IReadOnlyList<string>>(() =>
    {
        if (!TryOpen()) return [];
        try
        {
            var drop = AppNative.GetClipboardData(AppNative.CfHDrop);
            if (drop == 0) return [];
            var count = AppNative.DragQueryFileW(drop, uint.MaxValue, null, 0);
            var paths = new List<string>((int)Math.Min(count, 1024));
            for (uint index = 0; index < count; index++)
            {
                var length = AppNative.DragQueryFileW(drop, index, null, 0);
                if (length == 0) continue;
                var buffer = new char[length + 1];
                fixed (char* pointer = buffer)
                {
                    var copied = AppNative.DragQueryFileW(drop, index, pointer, (uint)buffer.Length);
                    if (copied > 0) paths.Add(new string(pointer, 0, (int)Math.Min(copied, length)));
                }
            }
            return paths;
        }
        finally
        {
            _ = AppNative.CloseClipboard();
        }
    });

    public string? ReadString() => OnOwnerThread(() =>
    {
        if (!TryOpen()) return null;
        try
        {
            var handle = AppNative.GetClipboardData(AppNative.CfUnicodeText);
            if (handle == 0) return null;
            var pointer = (char*)AppNative.GlobalLock(handle);
            if (pointer is null) return null;
            try
            {
                var characters = new ReadOnlySpan<char>(pointer, (int)Math.Min(AppNative.GlobalSize(handle) / sizeof(char), int.MaxValue));
                var end = characters.IndexOf('\0');
                return new string(end < 0 ? characters : characters[..end]);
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
    });

    public byte[]? ReadImageAsPng() => OnOwnerThread(() =>
    {
        // The clipboard is held open only while bytes are copied out, never while a picture is converted.
        var first = Snapshot(preferPngAlone: true, out var pngAlone, out var count);
        if (first.Count == 0) return null;
        var png = ClipboardImage.ToPng(first);
        if (png is not null || !pngAlone) return png;
        // Data that calls itself PNG did not decode: now the other formats, if the content is still the same.
        if (ChangeCount != count) return null;
        var rest = Snapshot(preferPngAlone: false, out _, out _);
        _ = rest.RemoveAll(image => image.Format == PasteboardImageFormat.Png);
        return ClipboardImage.ToPng(rest);
    });

    public void Dispose() => window.Dispose();

    /// <summary>
    /// Copies picture data out of the clipboard, in the order the copying program offered it. With
    /// <paramref name="preferPngAlone"/>, PNG data that starts like a PNG file is taken alone
    /// (<paramref name="pngAlone"/>), so the copying program is not asked to produce its other (large, often
    /// rendered on demand) formats for nothing.
    /// </summary>
    private List<(PasteboardImageFormat Format, byte[] Data)> Snapshot(bool preferPngAlone, out bool pngAlone, out int changeCount)
    {
        var data = new List<(PasteboardImageFormat Format, byte[] Data)>();
        pngAlone = false;
        changeCount = 0;
        if (!TryOpen()) return data;
        try
        {
            changeCount = ChangeCount;
            var found = new List<(PasteboardImageFormat Format, uint Identifier)>();
            // Formats come in the order the copying program set them; those Windows derives come last.
            for (var format = AppNative.EnumClipboardFormats(0); format != 0; format = AppNative.EnumClipboardFormats(format))
            {
                PasteboardImageFormat? kind =
                    format == pngFormat && pngFormat != 0 ? PasteboardImageFormat.Png
                    : format == mimePngFormat && mimePngFormat != 0 ? PasteboardImageFormat.Png
                    : format == AppNative.CfDibV5 ? PasteboardImageFormat.DibV5
                    : format == AppNative.CfDib ? PasteboardImageFormat.Dib
                    : format == AppNative.CfTiff ? PasteboardImageFormat.Tiff
                    : null;
                if (kind is not { } known) continue;
                // Of the two bitmap formats only the first is the program's own; the other is derived from it.
                var isBitmap = known is PasteboardImageFormat.Dib or PasteboardImageFormat.DibV5;
                if (found.Exists(entry => entry.Format == known
                        || (isBitmap && entry.Format is PasteboardImageFormat.Dib or PasteboardImageFormat.DibV5))) continue;
                found.Add((known, format));
            }
            if (preferPngAlone && found.Find(candidate => candidate.Format == PasteboardImageFormat.Png) is { Identifier: not 0 } pngEntry
                && ReadBytes(pngEntry.Identifier) is { } png && ClipboardImage.HasPngSignature(png))
            {
                pngAlone = found.Count > 1;
                data.Add((PasteboardImageFormat.Png, ClipboardImage.TrimToPngEnd(png)));
                return data;
            }
            foreach (var (format, identifier) in found)
            {
                if (ReadBytes(identifier) is { } bytes) data.Add((format, bytes));
            }
            return data;
        }
        finally
        {
            _ = AppNative.CloseClipboard();
        }
    }

    private int? SetStringCore(string text)
    {
        using var textMemory = Allocate(System.Runtime.InteropServices.MemoryMarshal.AsBytes(text.AsSpan()), terminatorBytes: sizeof(char));
        using var exclude = Allocate([0, 0, 0, 0], 0);
        using var history = Allocate([0, 0, 0, 0], 0);
        using var cloud = Allocate([0, 0, 0, 0], 0);
        if (textMemory is null || exclude is null || history is null || cloud is null) return null;
        if (!TryOpen()) return null;
        int written;
        try
        {
            if (!AppNative.EmptyClipboard()) return null;
            // A secret without its "keep out of the history" markers is not put on the clipboard at all.
            if (!Put(excludeFormat, exclude) || !Put(historyFormat, history) || !Put(cloudFormat, cloud) || !Put(AppNative.CfUnicodeText, textMemory))
            {
                _ = AppNative.EmptyClipboard();
                return null;
            }
            written = ChangeCount;
        }
        finally
        {
            _ = AppNative.CloseClipboard();
        }
        // Windows may count the closing as one more change. If another program got in right after the
        // close, the number from before is returned: it will never match again, as it should not.
        var after = ChangeCount;
        return AppNative.GetClipboardOwner() == window.Handle ? after : written;
    }

    private static bool Put(uint format, SafeGlobalMemory memory)
    {
        if (AppNative.SetClipboardData(format, memory) == 0) return false;
        memory.Relinquish(); // The clipboard owns it now.
        return true;
    }

    private static SafeGlobalMemory? Allocate(ReadOnlySpan<byte> content, int terminatorBytes)
    {
        var memory = AppNative.GlobalAlloc(AppNative.GmemMoveable | AppNative.GmemZeroInit, (nuint)(content.Length + terminatorBytes));
        if (memory.IsInvalid)
        {
            memory.Dispose();
            return null;
        }
        var pointer = AppNative.GlobalLock(memory.DangerousGetHandle());
        if (pointer is null)
        {
            memory.Dispose();
            return null;
        }
        content.CopyTo(new Span<byte>(pointer, content.Length));
        _ = AppNative.GlobalUnlock(memory.DangerousGetHandle());
        return memory;
    }

    private static byte[]? ReadBytes(uint format)
    {
        var handle = AppNative.GetClipboardData(format);
        if (handle == 0) return null;
        var pointer = AppNative.GlobalLock(handle);
        if (pointer is null) return null;
        try
        {
            var size = AppNative.GlobalSize(handle);
            return size == 0 || size > (nuint)Array.MaxLength ? null : new ReadOnlySpan<byte>(pointer, (int)size).ToArray();
        }
        finally
        {
            _ = AppNative.GlobalUnlock(handle);
        }
    }

    private bool TryOpen()
    {
        var owner = window.Handle;
        if (owner == 0) return false;
        for (var attempt = 1; ; attempt++)
        {
            if (AppNative.OpenClipboard(owner)) return true;
            if (attempt >= OpenAttempts) return false;
            Thread.Sleep(RetryDelayMilliseconds);
        }
    }

    private T OnOwnerThread<T>(Func<T> work)
    {
        var dispatcher = window.Dispatcher;
        return dispatcher.CheckAccess() ? work() : dispatcher.Invoke(work);
    }
}
