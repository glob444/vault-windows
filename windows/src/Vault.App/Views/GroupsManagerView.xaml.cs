using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct GroupsManagerView: View` in Sources/VaultApp/UtilitiesView.swift (used only by AccountDetailsView).

/// <summary>The Groups tab of the details column: the group list, edited as a draft and saved together.</summary>
internal sealed partial class GroupsManagerView : VaultView
{
    private ValueList<Group> draft = ValueList<Group>.Empty;

    public GroupsManagerView()
    {
        InitializeComponent();
        // .onChange(of: model.groups) { old, new in if draft == old { draft = new } }: an unedited draft follows.
        OnChange(() => Model.Groups, (old, current) =>
        {
            if (Draft == old) Draft = current;
        });
    }

    /// <summary>Swift's <c>@State draft</c>; the editor writes it.</summary>
    public ValueList<Group> Draft
    {
        get => draft;
        set => SetState(ref draft, value ?? ValueList<Group>.Empty);
    }

    /// <summary><c>.disabled(draft == model.groups)</c> on Revert and Save.</summary>
    public bool HasChanges => Draft != Model.Groups;

    protected override void OnAppear() => Draft = Model.Groups;

    private void RevertClicked(object sender, RoutedEventArgs e) => Draft = Model.Groups;

    private void SaveClicked(object sender, RoutedEventArgs e)
    {
        var cleaned = GroupRowsEditor.Cleaned(Draft);
        Model.UpdateGroups(cleaned);
        if (Model.Groups == cleaned) Draft = cleaned;
    }
}
