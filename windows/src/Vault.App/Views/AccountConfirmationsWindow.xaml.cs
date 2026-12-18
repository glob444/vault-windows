using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct AccountConfirmationsWindow: View` in Sources/VaultApp/ConfirmationsView.swift.
// The two branches are swapped, not hidden: as in SwiftUI, locking removes ConfirmationsView (its dialog
// closes with it) and unlocking makes a new one, which checks Steam again when it appears.

/// <summary>The content of the Confirmations window of one account (<c>openWindow(WindowID.Confirmations, accountID)</c>).</summary>
public partial class AccountConfirmationsWindow : VaultView
{
    public AccountConfirmationsWindow(Guid accountID)
    {
        AccountID = accountID;
        InitializeComponent();
        OnChange(() => Model.Unlocked, (_, unlocked) => Host.Content = unlocked
            ? new ConfirmationsView { AccountID = AccountID, OnDone = () => Windows.DismissWindow(WindowID.Confirmations, AccountID) }
            : new LockedView { Width = 500, Height = 460 }, initial: true);
    }

    public Guid AccountID { get; }

    private string WindowKind => "confirmations:" + AccountID.UuidString();

    protected override void OnAppear() => Model.WindowDidAppear(WindowKind);

    protected override void OnDisappear() => Model.WindowDidDisappear(WindowKind);
}
