using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct DetailsPane: View` in Sources/VaultApp/AccountEditor.swift. The customer ledger is chosen by
// MainWindow, which shows CustomerDetailsPane in this column instead (as in Swift).

/// <summary>The details column: the selected account, a deleted or archived account, the customer ledger, or the empty state.</summary>
public partial class DetailsPane : VaultView
{
    private Branch? shown;

    public DetailsPane()
    {
        InitializeComponent();
    }

    /// <summary>Which view the Swift body shows.</summary>
    public enum Branch { Locked, Deleted, Archived, Account, Empty }

    public Branch Current =>
        !Model.Unlocked ? Branch.Locked
        : Model.SelectedDeletedEntry is not null ? Branch.Deleted
        : Model.Selected is { } account ? (account.Archived ? Branch.Archived : Branch.Account)
        : Branch.Empty;

    public HistoryEntry? DeletedEntry => Model.SelectedDeletedEntry;

    public Account? SelectedAccount => Model.Selected;

    protected override void OnRefresh()
    {
        var branch = Current;
        if (branch == shown) return;
        shown = branch;
        BranchHost.Content = branch switch
        {
            Branch.Locked => Placeholder("Unlock to see details"),
            Branch.Deleted => Bound(new DeletedAccountDetails(), DeletedAccountDetails.EntryProperty, nameof(DeletedEntry)),
            Branch.Archived => Bound(new ArchivedAccountDetails(), ArchivedAccountDetails.AccountProperty, nameof(SelectedAccount)),
            Branch.Account => Bound(new AccountDetailsView(), AccountDetailsView.AccountProperty, nameof(SelectedAccount)),
            _ => Placeholder("Select an account"),
        };
    }

    private FrameworkElement Bound(FrameworkElement view, DependencyProperty property, string path)
    {
        _ = view.SetBinding(property, new Binding(path) { Source = this, Mode = BindingMode.OneWay });
        return view;
    }

    /// <summary>Text(text).foregroundStyle(.secondary).frame(maxWidth: .infinity, maxHeight: .infinity)</summary>
    private static TextBlock Placeholder(string text)
    {
        var placeholder = new TextBlock
        {
            Text = text,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };
        placeholder.SetResourceReference(StyleProperty, "Ui13");
        placeholder.SetResourceReference(TextBlock.ForegroundProperty, "LabelSecondaryBrush");
        return placeholder;
    }
}
