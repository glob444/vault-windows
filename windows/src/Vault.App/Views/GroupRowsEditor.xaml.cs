using System.Windows;
using Vault.Core;

namespace Vault.App.Views;

// Stub of `struct GroupRowsEditor: View` in Sources/VaultApp/Sheets.swift. The class name, base class, constructor and
// parameters are final. To port: add GroupRowsEditor.xaml (x:Class="Vault.App.Views.GroupRowsEditor"), call
// InitializeComponent() at the end of the constructor, and remove this comment.

/// <summary>The editable list of groups, used by the Groups sheet and Settings.</summary>
public partial class GroupRowsEditor : VaultView
{
    public static readonly DependencyProperty GroupsProperty = Parameter<GroupRowsEditor, ValueList<Group>>(nameof(Groups), twoWay: true);

    public GroupRowsEditor()
    {
    }

    public ValueList<Group>? Groups
    {
        get => (ValueList<Group>?)GetValue(GroupsProperty);
        set => SetValue(GroupsProperty, value);
    }

    /// <summary>Swift's <c>static func cleaned(_:)</c>: the groups as they are saved (names trimmed, empty rows dropped).</summary>
    public static ValueList<Group> Cleaned(ValueList<Group> groups) => throw new NotImplementedException();
}
