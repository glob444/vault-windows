using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct ConfirmationActionBar: View` in Sources/VaultApp/ConfirmationDetailView.swift. The class name, base class, constructor and
// parameters are final. To port: add ConfirmationActionBar.xaml (x:Class="Vault.App.Views.ConfirmationActionBar"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>The Accept and Deny buttons of a confirmation. <c>Respond</c> is Swift's <c>action: (Bool) -> Void</c> (true accepts).</summary>
public partial class ConfirmationActionBar : AppView
{
    public static readonly DependencyProperty ConfirmationProperty = Parameter<ConfirmationActionBar, Confirmation>(nameof(Confirmation));
    public static readonly DependencyProperty RespondProperty = Parameter<ConfirmationActionBar, Action<bool>>(nameof(Respond));

    public ConfirmationActionBar()
    {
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
}
