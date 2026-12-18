using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct DeletedAccountRow: View` in Sources/VaultApp/HistoryView.swift. The class name, base class, constructor and
// parameters are final. To port: add DeletedAccountRow.xaml (x:Class="Vault.App.Views.DeletedAccountRow"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>A row of the Deleted list.</summary>
public partial class DeletedAccountRow : VaultView
{
    public static readonly DependencyProperty EntryProperty = Parameter<DeletedAccountRow, HistoryEntry>(nameof(Entry));

    public DeletedAccountRow()
    {
    }

    public HistoryEntry? Entry
    {
        get => (HistoryEntry?)GetValue(EntryProperty);
        set => SetValue(EntryProperty, value);
    }
}
