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
    /// <summary>The picture for this SVG markup, or null when it cannot be drawn. Cached.</summary>
    public static System.Windows.Media.ImageSource? Image(string svg) => throw new NotImplementedException();

    public static System.Windows.Media.ImageSource? Render(string svg) => throw new NotImplementedException();

    /// <summary>Asks for an .svg file. Returns its markup, or null if cancelled or refused (with the reason in <c>model.ErrorMessage</c>).</summary>
    public static string? ImportSVG(VaultModel model) => throw new NotImplementedException();
}
