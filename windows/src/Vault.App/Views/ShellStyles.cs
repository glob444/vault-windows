using System.Windows;

namespace Vault.App.Views;

/// <summary>
/// Styles of the shell's own rows (sidebar entries, account rows, section headers), loaded once from
/// ShellStyles.xaml and shared by every row. UI thread only; the design kit must be loaded
/// (<c>AppTheme.Initialize</c>), as for any view.
/// </summary>
internal static class ShellStyles
{
    private static ResourceDictionary? dictionary;

    private static ResourceDictionary Dictionary => dictionary ??=
        (ResourceDictionary)Application.LoadComponent(new Uri("/Vault;component/Views/ShellStyles.xaml", UriKind.Relative));

    /// <summary>The kit's RowButton with content that fills the row.</summary>
    public static Style RowButton => (Style)Dictionary["StretchRowButton"];
}
