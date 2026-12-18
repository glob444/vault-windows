using System.Windows;
using Vault.App.Design;
using Vault.Core;

namespace Vault.App.Views;

/// <summary>
/// The <c>.confirmationDialog("Delete \(account.displayName)?", isPresented: $confirmDelete)</c> shared by
/// <see cref="AccountEditor"/> and <see cref="ArchivedAccountDetails"/>: Delete moves the account to Deleted, Cancel
/// gives back the authorization. <see cref="Dismiss"/> is Swift's <c>confirmDelete = false</c> on lock: the dialog
/// closes without running either button.
/// </summary>
internal sealed class AccountDeleteConfirmation
{
    private CancellationTokenSource? dismiss;

    public void Dismiss() => dismiss?.Cancel();

    /// <param name="account">Read when Delete is pressed, so the latest edit of the account is the one deleted.</param>
    public async Task ShowAsync(VaultModel model, Window? owner, Func<Account> account, CancellationToken cancellation)
    {
        var shown = account();
        using var source = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        dismiss = source;
        try
        {
            _ = await Alerts.Show(owner, $"Delete {shown.DisplayName}?", "The account moves to Deleted and can be restored any time.",
                [
                    AlertButton.Destructive("Delete", () => model.Delete(account())),
                    AlertButton.Cancel(() => model.CancelAuthorization(new VaultModel.HistoryAction.Delete(shown.Id))),
                ], source.Token).ConfigureAwait(true);
        }
        finally
        {
            if (ReferenceEquals(dismiss, source)) dismiss = null;
        }
    }
}
