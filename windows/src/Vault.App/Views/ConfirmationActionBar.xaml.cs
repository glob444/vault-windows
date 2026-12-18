using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct ConfirmationActionBar: View` in Sources/VaultApp/ConfirmationDetailView.swift.
// ConfirmationButtonStyle(primary:) is the kit's ConfirmationPrimaryButton / ConfirmationSecondaryButton.

/// <summary>The Accept and Deny buttons of a confirmation. <c>Respond</c> is Swift's <c>action: (Bool) -> Void</c> (true accepts).</summary>
public partial class ConfirmationActionBar : AppView
{
    public static readonly DependencyProperty ConfirmationProperty = Parameter<ConfirmationActionBar, Confirmation>(nameof(Confirmation));
    public static readonly DependencyProperty RespondProperty = Parameter<ConfirmationActionBar, Action<bool>>(nameof(Respond));

    public ConfirmationActionBar()
    {
        InitializeComponent();
    }

    public Confirmation? Confirmation
    {
        get => (Confirmation?)GetValue(ConfirmationProperty);
        set => SetValue(ConfirmationProperty, value);
    }

    public Action<bool>? Respond
    {
        get => (Action<bool>?)GetValue(RespondProperty);
        set => SetValue(RespondProperty, value);
    }

    public string AcceptTitle => Confirmation is not { } confirmation ? ""
        : confirmation.Kind == ConfirmationKind.Trade ? "Confirm trade"
        : confirmation.Kind == ConfirmationKind.MarketListing ? "Confirm listing"
        : confirmation.AcceptLabel;

    public string CancelTitle => Confirmation is not { } confirmation ? ""
        : confirmation.Kind == ConfirmationKind.Trade ? "Revoke offer"
        : confirmation.Kind == ConfirmationKind.MarketListing ? "Cancel listing"
        : confirmation.CancelLabel;

    private void DenyClicked(object sender, RoutedEventArgs e) => Respond?.Invoke(false);

    private void AcceptClicked(object sender, RoutedEventArgs e) => Respond?.Invoke(true);
}
