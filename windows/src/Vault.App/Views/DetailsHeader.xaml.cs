using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct DetailsHeader: View` in Sources/VaultApp/DetailsHeader.swift. The class name, base class, constructor and
// parameters are final. To port: add DetailsHeader.xaml (x:Class="Vault.App.Views.DetailsHeader"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>The header of the details column: logo, name, Confirmations, star and the "…" menu.</summary>
public partial class DetailsHeader : VaultView
{
    public static readonly DependencyProperty AccountProperty = Parameter<DetailsHeader, Account>(nameof(Account));
    public static readonly DependencyProperty GroupIDProperty = Parameter<DetailsHeader, ValueBinding<Guid?>>(nameof(GroupID));
    public static readonly DependencyProperty ShowsToolbarProperty = Parameter<DetailsHeader, bool>(nameof(ShowsToolbar), true);
    public static readonly DependencyProperty NameContentProperty = Parameter<DetailsHeader, object>(nameof(NameContent));

    public DetailsHeader()
    {
    }

    public Account? Account
    {
        get => (Account?)GetValue(AccountProperty);
        set => SetValue(AccountProperty, value);
    }

    public ValueBinding<Guid?>? GroupID
    {
        get => (ValueBinding<Guid?>?)GetValue(GroupIDProperty);
        set => SetValue(GroupIDProperty, value);
    }

    public bool ShowsToolbar
    {
        get => (bool)GetValue(ShowsToolbarProperty);
        set => SetValue(ShowsToolbarProperty, value);
    }

    public object? NameContent
    {
        get => (object?)GetValue(NameContentProperty);
        set => SetValue(NameContentProperty, value);
    }

    // Swift: `groupID: Binding<UUID?>?` (the group picker in the "…" menu writes through it), `showsToolbar` (false for
    // archived accounts: no Confirmations, star or "…" menu) and the `name` view builder, here NameContent
    // (FrameworkElement.Name is taken).
}
