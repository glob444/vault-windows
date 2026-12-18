using System.Windows;

namespace Vault.App.Views;

/// <summary>
/// SwiftUI's environment for this app: <c>.environmentObject(model)</c> and
/// <c>@Environment(\.openWindow)</c>. Two inherited attached properties, set once on the root of every
/// window; every element below reads them. <see cref="VaultView"/> does the reading.
///
/// Inherited properties do not cross into another window. A sheet and a popover are separate windows:
/// present them with <see cref="VaultView.PresentSheet"/> and <see cref="VaultView.ShowPopover"/>, which
/// copy the scope. A context menu takes the scope from the element it belongs to.
/// </summary>
public static class VaultScope
{
    public static readonly DependencyProperty ModelProperty = DependencyProperty.RegisterAttached(
        "Model", typeof(VaultModel), typeof(VaultScope),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits));

    public static readonly DependencyProperty WindowsProperty = DependencyProperty.RegisterAttached(
        "Windows", typeof(IAppWindows), typeof(VaultScope),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits));

    public static VaultModel? GetModel(DependencyObject element) => (VaultModel?)element.GetValue(ModelProperty);

    public static void SetModel(DependencyObject element, VaultModel? value) => element.SetValue(ModelProperty, value);

    public static IAppWindows? GetWindows(DependencyObject element) => (IAppWindows?)element.GetValue(WindowsProperty);

    public static void SetWindows(DependencyObject element, IAppWindows? value) => element.SetValue(WindowsProperty, value);

    /// <summary><c>.environmentObject(model)</c> on the root of a window, a tray popup or an overlay.</summary>
    public static void Set(DependencyObject root, VaultModel model, IAppWindows? windows = null)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(model);
        SetModel(root, model);
        SetWindows(root, windows ?? model.Windows);
    }

    /// <summary>Gives <paramref name="to"/> the scope that <paramref name="from"/> is in. Nothing happens when there is none.</summary>
    public static void Copy(DependencyObject from, DependencyObject to)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        if (GetModel(from) is { } model) SetModel(to, model);
        if (GetWindows(from) is { } windows) SetWindows(to, windows);
    }
}
