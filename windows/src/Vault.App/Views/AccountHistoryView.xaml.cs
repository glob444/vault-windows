using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct AccountHistoryView: View` in Sources/VaultApp/HistoryView.swift.

/// <summary>The History tab of an account.</summary>
public partial class AccountHistoryView : VaultView
{
    public static readonly DependencyProperty AccountProperty = Parameter<AccountHistoryView, Account>(nameof(Account));

    public AccountHistoryView()
    {
        InitializeComponent();
        Entries = SyncedList(() => Account is { } account ? Model.HistoryFor(account.Id).Select(HistoryRow.For) : [], row => row.Entry.Id);
    }

    public Account? Account
    {
        get => (Account?)GetValue(AccountProperty);
        set => SetValue(AccountProperty, value);
    }

    public KeyedList<Guid, HistoryRow> Entries { get; }

    public string Intro => $"Restore an earlier version of {Account?.DisplayName}. Passwords and Steam Guard secrets stay hidden here.";

    public bool IsEmpty => Entries.Count == 0;

    /// <summary>Swift: <c>.onAppear { model.flushHistory(for: account.id) }</c>.</summary>
    protected override void OnAppear()
    {
        if (Account is { } account) _ = Model.FlushHistory(account.Id);
    }

    private void RestoreClicked(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is KeyedRow<Guid, HistoryRow> row) _ = Model.RestoreVersion(row.Value.Entry);
    }

    /// <summary>One history entry as the row shows it.</summary>
    public sealed record HistoryRow(HistoryEntry Entry, string Icon, string When, string WhenHelp)
    {
        public bool CanRestore => Entry.Before is not null;

        internal static HistoryRow For(HistoryEntry entry) =>
            new(entry, IconFor(entry.Kind), AccountDateText.RelativeNamed(entry.At, DateTimeOffset.UtcNow), AccountDateText.CompleteStandardTime(entry.At));
    }

    /// <summary>Swift's <c>HistoryKind.historyIcon</c>.</summary>
    internal static string IconFor(HistoryKind kind) => kind switch
    {
        HistoryKind.Changed => "pencil",
        HistoryKind.Deleted => "trash",
        HistoryKind.Restored => "arrow.uturn.backward",
        HistoryKind.Created => "plus.circle",
        HistoryKind.Imported => "square.and.arrow.down",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
}
