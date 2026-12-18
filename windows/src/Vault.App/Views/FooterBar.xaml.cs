using System.Globalization;
using System.Windows;
using System.Windows.Input;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct FooterBar: View` in Sources/VaultApp/Views.swift. `FooterLinkButtonStyle` is the design kit's
// FooterLinkButton style.

/// <summary>The bar under the account list: status text, lock, settings and the expand button. Compact window and tray panel only; expanded mode keeps these in the sidebar.</summary>
public partial class FooterBar : VaultView
{
    public static readonly DependencyProperty ShowOpenProperty = Parameter<FooterBar, bool>(nameof(ShowOpen), false);

    public FooterBar()
    {
        InitializeComponent();
        // Button("Quit") { … }.keyboardShortcut("q", modifiers: .command): only where the button is, the tray panel.
        KeyboardShortcut(Key.Q, ModifierKeys.Control, Quit, () => ShowOpen);
    }

    public bool ShowOpen
    {
        get => (bool)GetValue(ShowOpenProperty);
        set => SetValue(ShowOpenProperty, value);
    }

    private Account? Selected => Model.Selected;

    /// <summary>Swift: <c>account.map { model.pendingCount(for: $0) } ?? 0</c>.</summary>
    public int PendingCount => Selected is { } account ? Model.PendingCount(account) : 0;

    /// <summary>Swift: <c>.disabled(!model.unlocked || account == nil || account?.archived == true)</c>.</summary>
    public bool CanOpenConfirmations => Model.Unlocked && Selected is { Archived: false };

    public string ConfirmationsHelp => Selected is { } account ? $"Open confirmations for {account.DisplayName}" : "Select an account first";

    public string ConfirmationsName => PendingCount > 0
        ? string.Create(CultureInfo.InvariantCulture, $"Confirmations, {PendingCount} pending")
        : "Confirmations";

    /// <summary>Swift: <c>if !showOpen, let s = model.statusMessage</c>.</summary>
    public bool ShowsStatus => !ShowOpen && Model.StatusMessage is not null;

    public string LockSymbol => Model.Unlocked ? "lock" : "lock.open";

    public string LockTitle => Model.Unlocked ? "Lock Vault" : "Unlock Vault";

    private void ConfirmationsClicked(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } account) return;
        Model.OpenConfirmations(account.Id, Windows.OpenWindow);
    }

    /// <summary>Swift: <c>openWindow(id: "main"); NSApp.activate(ignoringOtherApps: true)</c>.</summary>
    private void OpenVaultClicked(object sender, RoutedEventArgs e)
    {
        Windows.OpenWindow(WindowID.Main);
        Windows.Activate();
    }

    private void ExpandClicked(object sender, RoutedEventArgs e) => Model.ToggleDetails();

    /// <summary>Swift's <c>SettingsLink</c>.</summary>
    private void SettingsClicked(object sender, RoutedEventArgs e) => Windows.OpenSettings();

    private void LockClicked(object sender, RoutedEventArgs e)
    {
        if (Model.Unlocked) Model.Lock();
        else Model.Unlock();
    }

    private void QuitClicked(object sender, RoutedEventArgs e) => Quit();

    /// <summary>Swift: <c>NSApp.terminate(nil)</c>.</summary>
    private void Quit() => Windows.Quit();
}
