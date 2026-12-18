using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct DeletedAccountDetails: View` in Sources/VaultApp/HistoryView.swift. The class name, base class, constructor and
// parameters are final. To port: add DeletedAccountDetails.xaml (x:Class="Vault.App.Views.DeletedAccountDetails"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>The details column for a deleted account.</summary>
public partial class DeletedAccountDetails : VaultView
{
    public static readonly DependencyProperty EntryProperty = Parameter<DeletedAccountDetails, HistoryEntry>(nameof(Entry));

    public DeletedAccountDetails()
    {
    }

    public HistoryEntry? Entry
    {
        get => (HistoryEntry?)GetValue(EntryProperty);
        set => SetValue(EntryProperty, value);
    }
}
