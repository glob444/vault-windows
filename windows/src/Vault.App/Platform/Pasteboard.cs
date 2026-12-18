using System.Globalization;
using System.IO;
using System.Windows.Input;

namespace Vault.App.Platform;

/// <summary>What <see cref="IPasteboard.ClearIfUnchanged"/> did.</summary>
public enum PasteboardClearResult
{
    /// <summary>The clipboard still held what Vault put there and is now empty.</summary>
    Cleared,

    /// <summary>Something else was copied since; nothing was touched.</summary>
    Changed,

    /// <summary>Another program kept the clipboard open for the whole retry time; nothing was touched. Try again on the next tick.</summary>
    Busy,
}

/// <summary>The data formats a pasteboard can be given directly (<c>NSPasteboard.PasteboardType</c>).</summary>
public enum PasteboardImageFormat
{
    /// <summary><c>.png</c>: a PNG file's bytes (clipboard formats "PNG" and "image/png").</summary>
    Png,

    /// <summary><c>.tiff</c>: a TIFF file's bytes (<c>CF_TIFF</c>).</summary>
    Tiff,

    /// <summary>A Windows bitmap without file header, <c>BITMAPV5HEADER</c> first (<c>CF_DIBV5</c>).</summary>
    DibV5,

    /// <summary>A Windows bitmap without file header (<c>CF_DIB</c>).</summary>
    Dib,
}

/// <summary>
/// The clipboard, with the operations the Swift app performs on <c>NSPasteboard</c>. The app uses
/// <see cref="SystemPasteboard"/>; tests use <see cref="MemoryPasteboard"/>, the counterpart of the private
/// named pasteboards of the Swift tests. No member throws for a state of the clipboard.
/// </summary>
public interface IPasteboard
{
    /// <summary>
    /// <c>changeCount</c>: a number that changes whenever the content changes, whoever changes it. Only
    /// equality means anything.
    /// </summary>
    int ChangeCount { get; }

    /// <summary>
    /// <c>clearContents()</c> followed by <c>setString(text, forType: .string)</c>. The text is marked so
    /// that Windows neither keeps it in the clipboard history (Win+V) nor sends it to the user's other devices.
    /// </summary>
    /// <returns>
    /// <see cref="ChangeCount"/> right after the write, for <c>security.copied(changeCount:)</c>; null when
    /// the clipboard could not be written (another program held it open), in which case nothing was copied.
    /// </returns>
    int? SetString(string text);

    /// <summary><c>clearContents()</c>: empties the clipboard. False when another program held it open.</summary>
    bool ClearContents();

    /// <summary>
    /// Empties the clipboard only if <see cref="ChangeCount"/> still equals <paramref name="changeCount"/>,
    /// checked while no other program can change it in between.
    /// </summary>
    PasteboardClearResult ClearIfUnchanged(int changeCount);

    /// <summary>
    /// <c>readObjects(forClasses: [NSURL.self], options: [.urlReadingFileURLsOnly: true])</c>: the full paths
    /// of the files and folders copied in File Explorer; empty when there are none.
    /// </summary>
    IReadOnlyList<string> ReadFilePaths();

    /// <summary><c>string(forType: .string)</c>: the copied text, or null when there is none.</summary>
    string? ReadString();

    /// <summary>
    /// The copied picture as PNG, as <c>pngData(_:)</c> in PasteAttachments.swift produces it: PNG data that
    /// decodes is returned unchanged, any other picture is converted. Null when there is no usable picture.
    /// </summary>
    byte[]? ReadImageAsPng();
}

/// <summary>
/// What a paste attaches to an account: a copied screenshot or picture, or files copied in File Explorer.
/// A port of <c>PastedAttachment</c> in PasteAttachments.swift.
/// </summary>
public sealed record PastedAttachment(string Filename, byte[] Data)
{
    /// <summary>
    /// <c>PastedAttachment.read(from:now:)</c>. Files win over text, because File Explorer may offer a copied
    /// file's name as text too; folders (and links) are skipped; text is never taken, so pasting text keeps
    /// working; otherwise a picture becomes "Pasted image yyyy-MM-dd at HH.mm.ss.png".
    /// </summary>
    public static IReadOnlyList<PastedAttachment> Read(IPasteboard pasteboard, DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(pasteboard);
        var paths = pasteboard.ReadFilePaths();
        if (paths.Count > 0)
        {
            var files = new List<PastedAttachment>();
            foreach (var path in paths)
            {
                if (ReadRegularFile(path) is { } data) files.Add(new PastedAttachment(Path.GetFileName(path), data));
            }
            return files;
        }
        if (pasteboard.ReadString() is { Length: > 0 }) return [];
        if (pasteboard.ReadImageAsPng() is not { } png) return [];
        var stamp = (now ?? DateTimeOffset.Now).LocalDateTime.ToString("yyyy-MM-dd 'at' HH.mm.ss", CultureInfo.InvariantCulture);
        return [new PastedAttachment("Pasted image " + stamp + ".png", png)];
    }

    public bool Equals(PastedAttachment? other) =>
        other is not null && string.Equals(Filename, other.Filename, StringComparison.Ordinal) && Data.AsSpan().SequenceEqual(other.Data);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Filename, StringComparer.Ordinal);
        hash.AddBytes(Data);
        return hash.ToHashCode();
    }

    /// <summary>The bytes of a regular file; null for a folder, a link, or a file that cannot be read.</summary>
    private static byte[]? ReadRegularFile(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.LinkTarget is not null) return null;
            return File.ReadAllBytes(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException
            or System.Security.SecurityException or ArgumentException)
        {
            return null; // `try? Data(contentsOf:)`: an unreadable file is skipped.
        }
    }
}

/// <summary>The key test of <c>PasteAttachmentCatcher.CatcherView.isPaste</c>.</summary>
public static class PasteShortcut
{
    /// <summary>
    /// True for a plain paste: Ctrl+V with no other modifier (⌘V on the Mac), and Shift+Insert, which
    /// Windows text boxes treat the same. Caps Lock does not matter.
    /// </summary>
    public static bool IsPaste(Key key, ModifierKeys modifiers) =>
        (key == Key.V && modifiers == ModifierKeys.Control) || (key == Key.Insert && modifiers == ModifierKeys.Shift);

    /// <summary>The same for a key-down event, also while an input method is composing.</summary>
    public static bool IsPaste(KeyEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        var key = e.Key switch
        {
            Key.ImeProcessed => e.ImeProcessedKey,
            Key.System => e.SystemKey,
            _ => e.Key,
        };
        return IsPaste(key, e.KeyboardDevice.Modifiers);
    }
}

/// <summary>
/// A pasteboard that lives in memory: for tests (the counterpart of <c>NSPasteboard(name:)</c>) and for
/// previews. It reads pictures through the same decoder as the real clipboard.
/// </summary>
public sealed class MemoryPasteboard : IPasteboard
{
    private readonly List<(PasteboardImageFormat Format, byte[] Data)> images = [];
    private readonly List<string> files = [];
    private string? text;
    private int changeCount;

    public int ChangeCount => changeCount;

    /// <summary>When true, every write and clear fails as if another program held the clipboard open.</summary>
    public bool IsBusy { get; set; }

    public int? SetString(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (IsBusy) return null;
        Reset();
        this.text = text;
        return ++changeCount;
    }

    public bool ClearContents()
    {
        if (IsBusy) return false;
        Reset();
        changeCount++;
        return true;
    }

    public PasteboardClearResult ClearIfUnchanged(int changeCount)
    {
        if (this.changeCount != changeCount) return PasteboardClearResult.Changed;
        return ClearContents() ? PasteboardClearResult.Cleared : PasteboardClearResult.Busy;
    }

    /// <summary><c>setData(_:forType:)</c>: adds picture data in one format, keeping what is already there.</summary>
    public void SetData(byte[] data, PasteboardImageFormat format)
    {
        ArgumentNullException.ThrowIfNull(data);
        _ = images.RemoveAll(image => image.Format == format);
        images.Add((format, (byte[])data.Clone()));
        changeCount++;
    }

    /// <summary><c>writeObjects([url as NSURL, ...])</c>: adds copied files and folders.</summary>
    public void WriteFiles(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        files.AddRange(paths);
        changeCount++;
    }

    public IReadOnlyList<string> ReadFilePaths() => [.. files];

    public string? ReadString() => text;

    public byte[]? ReadImageAsPng() => ClipboardImage.ToPng(images);

    private void Reset()
    {
        images.Clear();
        files.Clear();
        text = null;
    }
}
