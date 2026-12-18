using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct DeletedAccountDetails: View` in Sources/VaultApp/HistoryView.swift.

/// <summary>The details column for a deleted account.</summary>
public partial class DeletedAccountDetails : VaultView
{
    public static readonly DependencyProperty EntryProperty = Parameter<DeletedAccountDetails, HistoryEntry>(nameof(Entry));

    public DeletedAccountDetails()
    {
        InitializeComponent();
    }

    public HistoryEntry? Entry
    {
        get => (HistoryEntry?)GetValue(EntryProperty);
        set => SetValue(EntryProperty, value);
    }

    public Account? Account => Entry?.Before;

    public bool HasAccount => Account is not null;

    public string When => Entry is { } entry ? AccountDateText.LongShortTime(entry.At) : "";

    public string Saved => Account is { } account ? SavedSummary(account) : "";

    /// <summary>"2 details · 1 attachment · Steam Guard saved", as the deleted and archived details show it.</summary>
    internal static string SavedSummary(Account account)
    {
        var fields = account.Fields.Count;
        var attachments = account.Attachments.Count;
        return string.Create(UserCulture.Current, $"{fields} detail{(fields == 1 ? "" : "s")} · {attachments} attachment{(attachments == 1 ? "" : "s")} · ") +
            (account.HasGuard ? "Steam Guard saved" : "No Steam Guard");
    }
}
