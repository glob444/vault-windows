using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct DeletedAccountActions: View` in Sources/VaultApp/HistoryView.swift (used only by the two
// deleted-account views of that file).

/// <summary>Restore and Delete forever for a deleted account.</summary>
internal sealed partial class DeletedAccountActions : VaultView
{
    public static readonly DependencyProperty EntryProperty = Parameter<DeletedAccountActions, HistoryEntry>(nameof(Entry));

    private bool authenticating;

    public DeletedAccountActions()
    {
        InitializeComponent();
    }

    public HistoryEntry? Entry
    {
        get => (HistoryEntry?)GetValue(EntryProperty);
        set => SetValue(EntryProperty, value);
    }

    public bool Authenticating
    {
        get => authenticating;
        set => SetState(ref authenticating, value);
    }

    public bool ActionsEnabled => !Authenticating && Model.Unlocked;

    private void RestoreClicked(object sender, RoutedEventArgs e)
    {
        if (Entry is { } entry) _ = Model.Restore(entry);
    }

    private void DeleteForeverClicked(object sender, RoutedEventArgs e)
    {
        if (Entry is not { } entry) return;
        Authenticating = true;
        _ = StartTask(async cancellation =>
        {
            if (await Model.AuthorizeAsync(new VaultModel.HistoryAction.DeleteForever(entry.Id), cancellation)) _ = Model.DeleteForever(entry);
            Authenticating = false;
        });
    }
}
