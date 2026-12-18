using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct GroupsSheet: View` in Sources/VaultApp/Sheets.swift.

/// <summary>The sheet that edits the groups.</summary>
public partial class GroupsSheet : VaultView
{
    private ValueList<Group> draft = ValueList<Group>.Empty;

    public GroupsSheet()
    {
        InitializeComponent();
    }

    /// <summary>Swift's <c>@State private var groups</c>: the draft the rows edit until Save.</summary>
    public ValueList<Group> Draft
    {
        get => draft;
        set => SetState(ref draft, value);
    }

    /// <summary>Swift: <c>.onAppear { groups = model.groups }</c>.</summary>
    protected override void OnAppear() => Draft = Model.Groups;

    private void CancelClicked(object sender, RoutedEventArgs e) => Dismiss();

    private void SaveClicked(object sender, RoutedEventArgs e)
    {
        Model.UpdateGroups(GroupRowsEditor.Cleaned(Draft));
        Dismiss();
    }
}
