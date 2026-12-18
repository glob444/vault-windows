using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct SteamDetailsCard: View` in Sources/VaultApp/SteamDetailsCard.swift. The class name, base class, constructor and
// parameters are final. To port: add SteamDetailsCard.xaml (x:Class="Vault.App.Views.SteamDetailsCard"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>The card with Steam details captured from the account browser, and its links.</summary>
public partial class SteamDetailsCard : VaultView
{
    public static readonly DependencyProperty AccountIDProperty = Parameter<SteamDetailsCard, Guid>(nameof(AccountID), default(Guid));

    public SteamDetailsCard()
    {
    }

    public Guid AccountID
    {
        get => (Guid)GetValue(AccountIDProperty);
        set => SetValue(AccountIDProperty, value);
    }
}
