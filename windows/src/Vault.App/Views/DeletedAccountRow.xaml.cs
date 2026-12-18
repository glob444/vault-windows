using System.Windows;
using System.Windows.Input;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct DeletedAccountRow: View` in Sources/VaultApp/HistoryView.swift.

/// <summary>A row of the Deleted list.</summary>
public partial class DeletedAccountRow : VaultView
{
    public static readonly DependencyProperty EntryProperty = Parameter<DeletedAccountRow, HistoryEntry>(nameof(Entry));

    public DeletedAccountRow()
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

    public string Summary => Entry is { } entry ? $"{AccountDateText.Abbreviated(entry.At)} · {entry.Summary}" : "";

    /// <summary>The fill: Swift <c>RowHighlight(fill: selected ? Color.accentColor.opacity(0.18) : .clear)</c>, here AccentSoftStrong (20 %).</summary>
    public bool IsSelected => Account is { } account && Model.SelectedID == account.Id;

    /// <summary>Swift: <c>.contentShape(Rectangle()).onTapGesture { model.selectedID = account.id }</c>. The buttons inside handle their own clicks.</summary>
    private void RowClicked(object sender, MouseButtonEventArgs e)
    {
        if (Account is { } account) Model.SelectedID = account.Id;
    }
}
