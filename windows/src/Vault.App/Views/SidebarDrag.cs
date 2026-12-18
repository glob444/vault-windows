using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Xml;
using SharpVectors.Converters;
using SharpVectors.Dom;
using SharpVectors.Renderers.Wpf;
using Vault.App.Design;
using Vault.Core;

namespace Vault.App.Views;

// Port of the non-view declarations of Sources/VaultApp/SidebarDrag.swift.
//
// - `SidebarDropDelegate`, `GroupDraftDropDelegate`, the `sidebarReorderable` modifier and the
//   `sidebarReorder` environment value are the design kit's DragReorder (Design/DragReorder.cs): the views
//   attach it and turn its drop positions into SidebarDrag.Indicator and VaultModel.AccountDropTarget.
// - `NSItemProvider` and the private pasteboard type have no counterpart: a drag never leaves the window.

/// <summary>
/// What is being dragged in the sidebar. Which account or group is moving stays in this object; one
/// instance per account list, shared with its rows (Swift passes it as an environment object).
/// </summary>
public sealed class SidebarDrag : ModelObject
{
    public abstract record DragItem
    {
        private DragItem() { }

        public sealed record Account(Guid Id) : DragItem;

        public sealed record Group(Guid Id) : DragItem;
    }

    /// <summary>Where the drop would land, keyed by row id: a line before or after a row, or a highlighted header.</summary>
    public abstract record DropIndicator
    {
        private DropIndicator() { }

        public sealed record Before(string Id) : DropIndicator;

        public sealed record After(string Id) : DropIndicator;

        public sealed record Into(string Id) : DropIndicator;
    }

    public sealed record PendingMove(Guid AccountID, VaultModel.AccountDropTarget Target, string AccountName, string GroupName)
    {
        public Guid Id { get; } = Guid.NewGuid();
    }

    private DragItem? item;
    private DropIndicator? indicator;
    private PendingMove? pendingEngineMove;

    /// <summary>Swift's <c>item</c>.</summary>
    public DragItem? Item
    {
        get => item;
        set => SetProperty(ref item, value);
    }

    /// <summary>Swift's <c>indicator</c>.</summary>
    public DropIndicator? Indicator
    {
        get => indicator;
        set => SetProperty(ref indicator, value);
    }

    /// <summary>A move into a group with engine access waits for confirmation.</summary>
    public PendingMove? PendingEngineMove
    {
        get => pendingEngineMove;
        set => SetProperty(ref pendingEngineMove, value);
    }

    /// <summary>Swift's <c>provider(for:)</c>: a drag of <paramref name="dragged"/> starts.</summary>
    public void Begin(DragItem dragged)
    {
        Item = dragged;
        Indicator = null;
    }

    public void Finish()
    {
        Item = null;
        Indicator = null;
    }
}

/// <summary>Swift's <c>enum GroupLogoCache</c>: parsed group logos, so a row does not parse its SVG on every refresh. UI thread only.</summary>
public static class GroupLogoCache
{
    // Swift: [String: NSImage?]. A null entry is an SVG that does not render, remembered like any other.
    private static readonly Dictionary<string, ImageSource?> Images = new(StringComparer.Ordinal);

    /// <summary>The open panel, replaceable by tests (which must not open a real dialog).</summary>
    internal static Func<Window?, OpenFileOptions, IReadOnlyList<string>> ChooseFile { get; set; } = FileDialogs.Open;

    /// <summary>The picture for this SVG markup, or null when it cannot be drawn. Cached.</summary>
    public static ImageSource? Image(string svg)
    {
        ArgumentNullException.ThrowIfNull(svg);
        if (Images.TryGetValue(svg, out var cached)) return cached;
        if (Images.Count > 32) Images.Clear();
        var image = Render(svg);
        Images[svg] = image;
        return image;
    }

    /// <summary>
    /// Swift: <c>NSImage(data: Data(svg.utf8))</c> with a size above zero. Here SharpVectors draws the markup
    /// into a frozen vector image. The markup comes from a file the user chose, so nothing outside it is read:
    /// no external entities, no linked pictures, style sheets or fonts.
    /// </summary>
    public static ImageSource? Render(string svg)
    {
        ArgumentNullException.ThrowIfNull(svg);
        try
        {
            var settings = new WpfDrawingSettings
            {
                IncludeRuntime = false,
                TextAsGeometry = true,
                // The picture has the size of the SVG's viewBox, as NSImage reports it, not of the ink inside it.
                EnsureViewboxSize = true,
                EnsureViewboxPosition = true,
                CanUseBitmap = false,
                ExternalResourcesAccessMode = ExternalResourcesAccessModes.Ignore,
            };
            var xmlSettings = new XmlReaderSettings
            {
                // Design tools write a DOCTYPE with entities of their own: read those, but never fetch anything,
                // and stop an entity that expands without end.
                DtdProcessing = DtdProcessing.Parse,
                XmlResolver = null,
                MaxCharactersFromEntities = 1_000_000,
                MaxCharactersInDocument = 8L * GroupLogo.MaxBytes,
            };
            using var text = new StringReader(svg);
            using var xml = XmlReader.Create(text, xmlSettings);
            using var reader = new FileSvgReader(settings, false);
            if (reader.Read(xml) is not { } drawing) return null;
            var image = new DrawingImage(drawing);
            if (!(image.Width > 0) || !(image.Height > 0) || double.IsInfinity(image.Width) || double.IsInfinity(image.Height)) return null;
            image.Freeze();
            return image;
        }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            // Whatever the SVG library makes of a broken file: it does not render, which is all Swift knows too.
            return null;
        }
    }

    /// <summary>Asks for an .svg file. Returns its markup, or null if cancelled or refused (with the reason in <c>model.ErrorMessage</c>).</summary>
    public static string? ImportSVG(VaultModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var chosen = ChooseFile(OwnerWindow(model), new OpenFileOptions
        {
            Title = "Choose an SVG logo",
            Types = [FileType.Svg],
            AllowsMultipleSelection = false,
            CanChooseDirectories = false,
        });
        if (chosen.Count == 0) return null;
        try
        {
            var markup = GroupLogo.Markup(ReadLimited(chosen[0]));
            if (Render(markup) is null) throw GroupLogo.ImportError.NotSVG;
            return markup;
        }
        catch (Exception error) when (error is GroupLogo.ImportError or IOException or UnauthorizedAccessException
                                          or NotSupportedException or System.Security.SecurityException)
        {
            model.ErrorMessage = error.Message;
            return null;
        }
    }

    /// <summary>For tests: forgets every parsed logo.</summary>
    internal static void Clear() => Images.Clear();

    /// <summary>
    /// Swift's <c>Data(contentsOf:)</c>, but never more than one byte past the limit: a larger file is refused
    /// by <see cref="GroupLogo.Markup"/> whatever it holds, so the rest need not be read.
    /// </summary>
    private static byte[] ReadLimited(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var buffer = new byte[GroupLogo.MaxBytes + 1];
        var count = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        return buffer[..count];
    }

    /// <summary>The window the panel belongs to (Swift's <c>runModal()</c> is application-modal): the active one, else the main window.</summary>
    private static Window? OwnerWindow(VaultModel model) =>
        Application.Current?.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive) ?? model.MainWindow;
}
