using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct ArchivedAccountDetails: View` in Sources/VaultApp/AccountEditor.swift (shown only by DetailsPane).

/// <summary>Archived accounts are out of use: no codes, sign-in or tools, only Restore or Delete.</summary>
internal sealed partial class ArchivedAccountDetails : VaultView
{
    public static readonly DependencyProperty AccountProperty = Parameter<ArchivedAccountDetails, Account>(nameof(Account));

    private readonly AccountDeleteConfirmation deleteConfirmation = new();
    private bool authenticating;

    public ArchivedAccountDetails()
    {
        InitializeComponent();
        // The name lives in the header's name slot, another name scope: named here for UI Automation and tests.
        if (Header.NameContent is FrameworkElement name) name.Name = "NameText";
        // .onChange(of: model.unlocked) { _, unlocked in if !unlocked { confirmDelete = false } }
        OnChange(() => Model.Unlocked, (_, unlocked) =>
        {
            if (!unlocked) deleteConfirmation.Dismiss();
        });
    }

    public Account? Account
    {
        get => (Account?)GetValue(AccountProperty);
        set => SetValue(AccountProperty, value);
    }

    public bool Authenticating
    {
        get => authenticating;
        set => SetState(ref authenticating, value);
    }

    public bool ActionsEnabled => !Authenticating && Model.Unlocked;

    public string LoginShown => Account is { Login: { Length: > 0 } login } ? login : "—";

    public string Saved => Account is { } account ? DeletedAccountDetails.SavedSummary(account) : "";

    private void RestoreClicked(object sender, RoutedEventArgs e)
    {
        if (Account is { } account) Model.SetArchived(account.Id, false);
    }

    private void DeleteClicked(object sender, RoutedEventArgs e)
    {
        if (Account is not { } account) return;
        Authenticating = true;
        _ = StartTask(async cancellation =>
        {
            var authorized = await Model.AuthorizeAsync(new VaultModel.HistoryAction.Delete(account.Id), cancellation);
            Authenticating = false;
            if (authorized) await deleteConfirmation.ShowAsync(Model, OwnerWindow, () => Account ?? account, cancellation);
        });
    }
}
