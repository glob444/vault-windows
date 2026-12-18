using System.Windows;
using System.Windows.Controls;
using Vault.App.Design;
using Vault.Core;

namespace Vault.App.Views;

// Port of `struct GroupRowsEditor: View` in Sources/VaultApp/Sheets.swift and its drop delegate
// (`GroupDraftDropDelegate`, SidebarDrag.swift). Group rows shared by the Groups sheet and the Groups tab.
// Edits stay in the caller's draft until it saves.

/// <summary>The editable list of groups, used by the Groups sheet and Settings.</summary>
public partial class GroupRowsEditor : VaultView
{
    public static readonly DependencyProperty GroupsProperty = Parameter<GroupRowsEditor, ValueList<Group>>(nameof(Groups), twoWay: true);

    public GroupRowsEditor()
    {
        InitializeComponent();
        Rows = SyncedList(() => CurrentGroups.Select(group => new GroupRow(this, group, Model.Accounts.Count(account => account.GroupID == group.Id))),
            row => row.Group.Id);
        // GroupDraftDropDelegate: entering another row moves the dragged group to its place at once (live
        // reorder, no insertion line); the drop only ends the drag.
        Drag = new DragReorder
        {
            Resolve = query =>
            {
                if (query.Item is not Guid dragging || query.Target is not KeyedRow<Guid, GroupRow> over) return null;
                MoveLive(dragging, over.Key);
                return new DropResolution(new DropIndicator(DropPlacement.Into, query.Key), () => { });
            },
        };
    }

    public ValueList<Group>? Groups
    {
        get => (ValueList<Group>?)GetValue(GroupsProperty);
        set => SetValue(GroupsProperty, value);
    }

    /// <summary>Swift's <c>static func cleaned(_:)</c>: the groups as they are saved (empty rows dropped).</summary>
    /// <remarks>Swift keeps the names as typed and drops only the groups whose name is empty after trimming spaces.</remarks>
    public static ValueList<Group> Cleaned(ValueList<Group> groups)
    {
        ArgumentNullException.ThrowIfNull(groups);
        return groups.Filter(group => ModelText.TrimmingWhitespaces(group.Name).Length != 0);
    }

    public KeyedList<Guid, GroupRow> Rows { get; }

    /// <summary>The drag controller of the rows (Swift's <c>@State private var dragging</c> lives in it).</summary>
    public DragReorder Drag { get; }

    internal ValueList<Group> CurrentGroups => Groups ?? ValueList<Group>.Empty;

    /// <summary>
    /// Writes the draft back through the binding (Swift's <c>$groups</c>). SetCurrentValue keeps the caller's
    /// two-way binding in place, where SetValue would replace it with a local value.
    /// </summary>
    private void Write(ValueList<Group> groups) => SetCurrentValue(GroupsProperty, groups);

    internal void Change(Guid id, Func<Group, Group> change)
    {
        var groups = CurrentGroups;
        var index = groups.FirstIndex(group => group.Id == id);
        if (index < 0) return;
        Write(groups.SetItem(index, change(groups[index])));
    }

    /// <summary>GroupDraftDropDelegate.dropEntered.</summary>
    internal void MoveLive(Guid dragging, Guid over)
    {
        var list = CurrentGroups.ToList();
        var from = list.FindIndex(group => group.Id == dragging);
        var to = list.FindIndex(group => group.Id == over);
        if (from < 0 || to < 0 || !DragReorder.LiveMove(list, list[from], list[to])) return;
        Write(list.ToValueList());
    }

    private void RemoveClicked(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is KeyedRow<Guid, GroupRow> row) Write(CurrentGroups.RemoveAll(group => group.Id == row.Key));
    }

    private void NewGroupClicked(object sender, RoutedEventArgs e) =>
        Write(CurrentGroups.Add(new Group { Name = "New group", ColorHex = "#8E8E93" }));

    /// <summary><c>Menu { GroupLogoMenuItems(current: g.logoSVG) { g.logoSVG = $0 } } label: { Text("Logo") }</c>.</summary>
    private void LogoMenuOpened(object sender, RoutedEventArgs e)
    {
        var menu = (ContextMenu)sender;
        menu.Items.Clear();
        if (menu.DataContext is not KeyedRow<Guid, GroupRow> row) return;
        var id = row.Key;
        foreach (var item in GroupLogoMenuItems.Create(this, row.Value.Group.LogoSVG, svg => Change(id, group => group with { LogoSVG = svg })))
            _ = menu.Items.Add(item);
    }

    /// <summary>One row of the editor: the group in the draft and how many accounts are in it.</summary>
    public sealed record GroupRow(GroupRowsEditor Editor, Group Group, int Count)
    {
        public string Key => Group.Id.UuidString();

        public string ReorderLabel => $"Reorder {Group.Name}";

        public string CountText => Count.ToString(UserCulture.Current);

        /// <summary>The group as it is in the draft now. WPF reads a property back right after a two-way write, and this record's snapshot would undo the keystroke and reset the caret.</summary>
        private Group Current => Editor.CurrentGroups.FirstOrDefault(group => group.Id == Group.Id) ?? Group;

        public string Name
        {
            get => Current.Name;
            set => Editor.Change(Group.Id, group => group with { Name = value });
        }

        public bool EngineAccess
        {
            get => Current.GrantsEngineAccess;
            set => Editor.Change(Group.Id, group => group with { GrantsEngineAccess = value });
        }

        public string ColorHex
        {
            get => Current.ColorHex;
            set => Editor.Change(Group.Id, group => group with { ColorHex = value });
        }
    }
}
