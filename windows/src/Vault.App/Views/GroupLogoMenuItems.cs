using System.Windows.Controls;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct GroupLogoMenuItems: View` in Sources/VaultApp/SidebarDrag.swift. In SwiftUI it is a view
// placed inside a Menu or a contextMenu; a WPF menu takes MenuItem objects, so here it is a factory.

/// <summary>The menu items that choose, replace or remove a group's logo.</summary>
public static class GroupLogoMenuItems
{
    /// <param name="owner">The view the menu belongs to (for its window and the model).</param>
    /// <param name="current">The group's SVG markup now, or null.</param>
    /// <param name="apply">Receives the new SVG markup, or null to remove the logo.</param>
    public static IReadOnlyList<Control> Create(VaultView owner, string? current, Action<string?> apply)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(apply);
        var clover = Item("GroupLogoCloverMenuItem", "Clover");
        clover.Click += (_, _) => apply(GroupLogo.Clover);
        var import = Item("GroupLogoImportMenuItem", "Import SVG…");
        import.Click += (_, _) =>
        {
            if (GroupLogoCache.ImportSVG(owner.Model) is { } svg) apply(svg);
        };
        if (current is null) return [clover, import];
        var remove = Item("GroupLogoRemoveMenuItem", "Remove logo");
        remove.Click += (_, _) => apply(null);
        return [clover, import, new Separator(), remove];
    }

    // A TextBlock header: a string header would make an underscore an access key.
    private static MenuItem Item(string name, string title) => new() { Name = name, Header = new TextBlock { Text = title } };
}
