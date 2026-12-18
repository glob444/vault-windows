using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct ConfirmationsView: View` in Sources/VaultApp/ConfirmationsView.swift. The class name, base class, constructor and
// parameters are final. To port: add ConfirmationsView.xaml (x:Class="Vault.App.Views.ConfirmationsView"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>The list of pending confirmations of an account, or the details of one.</summary>
public partial class ConfirmationsView : VaultView
{
    public static readonly DependencyProperty AccountIDProperty = Parameter<ConfirmationsView, Guid>(nameof(AccountID), default(Guid));
    public static readonly DependencyProperty OnDoneProperty = Parameter<ConfirmationsView, Action>(nameof(OnDone));

    public ConfirmationsView()
    {
    }

    public Guid AccountID
    {
        get => (Guid)GetValue(AccountIDProperty);
        set => SetValue(AccountIDProperty, value);
    }

    public Action? OnDone
    {
        get => (Action?)GetValue(OnDoneProperty);
        set => SetValue(OnDoneProperty, value);
    }
}
