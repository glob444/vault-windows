using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct SteamRegistrationCard: View` in Sources/VaultApp/SteamRegistrationCard.swift. The class name, base class, constructor and
// parameters are final. To port: add SteamRegistrationCard.xaml (x:Class="Vault.App.Views.SteamRegistrationCard"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>The card of a Steam signup draft.</summary>
public partial class SteamRegistrationCard : VaultView
{
    public static readonly DependencyProperty AccountIDProperty = Parameter<SteamRegistrationCard, Guid>(nameof(AccountID), default(Guid));

    public SteamRegistrationCard()
    {
    }

    public Guid AccountID
    {
        get => (Guid)GetValue(AccountIDProperty);
        set => SetValue(AccountIDProperty, value);
    }
}
