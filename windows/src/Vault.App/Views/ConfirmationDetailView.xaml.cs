using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct ConfirmationDetailView: View` in Sources/VaultApp/ConfirmationDetailView.swift. The class name, base class, constructor and
// parameters are final. To port: add ConfirmationDetailView.xaml (x:Class="Vault.App.Views.ConfirmationDetailView"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>One confirmation with Steam's details page. <c>Respond</c> is Swift's <c>action: (Bool) -> Void</c> (true accepts).</summary>
public partial class ConfirmationDetailView : VaultView
{
    public static readonly DependencyProperty AccountIDProperty = Parameter<ConfirmationDetailView, Guid>(nameof(AccountID), default(Guid));
    public static readonly DependencyProperty ConfirmationProperty = Parameter<ConfirmationDetailView, Confirmation>(nameof(Confirmation));
    public static readonly DependencyProperty BusyProperty = Parameter<ConfirmationDetailView, bool>(nameof(Busy), false);
    public static readonly DependencyProperty BackProperty = Parameter<ConfirmationDetailView, Action>(nameof(Back));
    public static readonly DependencyProperty RespondProperty = Parameter<ConfirmationDetailView, Action<bool>>(nameof(Respond));

    public ConfirmationDetailView()
    {
    }

    public Guid AccountID
    {
        get => (Guid)GetValue(AccountIDProperty);
        set => SetValue(AccountIDProperty, value);
    }

    public Confirmation? Confirmation
    {
        get => (Confirmation?)GetValue(ConfirmationProperty);
        set => SetValue(ConfirmationProperty, value);
    }

    public bool Busy
    {
        get => (bool)GetValue(BusyProperty);
        set => SetValue(BusyProperty, value);
    }

    public Action? Back
    {
        get => (Action?)GetValue(BackProperty);
        set => SetValue(BackProperty, value);
    }

    public Action<bool>? Respond
    {
        get => (Action<bool>?)GetValue(RespondProperty);
        set => SetValue(RespondProperty, value);
    }
}
