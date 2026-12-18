using System.Windows.Controls;

namespace Vault.App.Views;

// Stub of `struct GroupLogoMenuItems: View` in Sources/VaultApp/SidebarDrag.swift. In SwiftUI it is a view
// placed inside a Menu or a contextMenu; a WPF menu takes MenuItem objects, so here it is a factory.

/// <summary>The menu items that choose, replace or remove a group's logo.</summary>
public static class GroupLogoMenuItems
{
    /// <param name="owner">The view the menu belongs to (for its window and the model).</param>
    /// <param name="current">The group's SVG markup now, or null.</param>
    /// <param name="apply">Receives the new SVG markup, or null to remove the logo.</param>
    public static IReadOnlyList<Control> Create(VaultView owner, string? current, Action<string?> apply) =>
        throw new NotImplementedException();
}
