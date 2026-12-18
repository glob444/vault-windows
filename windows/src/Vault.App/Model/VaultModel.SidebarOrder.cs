using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/VaultModel.swift, "MARK: Sidebar order".
public sealed partial class VaultModel
{
    /// <summary>Dragging needs the full list: a search, Archived, and Deleted show partial or read-only lists.</summary>
    public bool CanReorder => Unlocked && !ArchivedFilter && !DeletedFilter && !FavoritesFilter && !UngroupedFilter && !IsSearching;

    public abstract record AccountDropTarget
    {
        private AccountDropTarget() { }

        /// <summary>Beside another account. The moved account joins that account's group.</summary>
        public sealed record Account(Guid Id, bool After) : AccountDropTarget;

        /// <summary>Onto a section header: the top of that group. Null is Ungrouped.</summary>
        public sealed record Section(Guid? Id) : AccountDropTarget;
    }

    /// <summary>A group that no longer exists counts as Ungrouped, matching the sidebar.</summary>
    private Guid? LiveGroupID(Guid? id) => id is { } value && Groups.Any(group => group.Id == value) ? value : null;

    /// <summary>The group an account dropped at this target ends up in. Null means Ungrouped.</summary>
    public Guid? DestinationGroup(AccountDropTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return target switch
        {
            AccountDropTarget.Account(var id, _) => LiveGroupID(Accounts.FirstOrDefault(account => account.Id == id)?.GroupID),
            AccountDropTarget.Section(var id) => LiveGroupID(id),
            _ => throw new ArgumentOutOfRangeException(nameof(target)),
        };
    }

    /// <summary>
    /// Moves an account in the stored order and switches the list to Custom order.
    /// Dropping it among another group's accounts moves it into that group, with a history entry.
    /// </summary>
    public void MoveAccount(Guid id, AccountDropTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target is AccountDropTarget.Account(var same, _) && same == id) return;
        if (!CanReorder || !FlushHistory(id) || Document is not { } doc) return;
        var list = doc.Accounts;
        // The order on screen becomes the stored order, so leaving Name or date order moves nothing else.
        if (Preferences.AccountSort != VaultPreferencesAccountSort.Custom) list = Preferences.AccountSort.Sorted(list);
        var from = list.FirstIndex(account => account.Id == id);
        if (from < 0) return;
        var before = list[from];
        list = list.RemoveAt(from);
        var group = DestinationGroup(target);
        var moved = before;
        if (LiveGroupID(before.GroupID) != group) moved = moved with { GroupID = group, UpdatedAt = DateTimeOffset.UtcNow };
        int index;
        if (target is AccountDropTarget.Account(var other, var after))
        {
            var i = list.FirstIndex(account => account.Id == other);
            if (i < 0) return;
            index = after ? i + 1 : i;
        }
        else
        {
            var first = list.FirstIndex(account => !account.Archived && LiveGroupID(account.GroupID) == group);
            index = first < 0 ? list.Count : first;
        }
        doc = doc with { Accounts = list.Insert(index, moved) };
        ValueList<HistoryEntry> entries = moved == before ? ValueList<HistoryEntry>.Empty : [ChangeEntry(before, moved)];
        if (!Persist(doc, entries)) return;
        Preferences = Preferences with { AccountSort = VaultPreferencesAccountSort.Custom };
    }

    /// <summary>Moves a group before or after another. A null target is the Ungrouped section, which always stays last.</summary>
    public void MoveGroup(Guid id, Guid? target, bool after)
    {
        if (!CanReorder || id == target) return;
        var list = Groups;
        var from = list.FirstIndex(group => group.Id == id);
        if (from < 0) return;
        var moved = list[from];
        list = list.RemoveAt(from);
        var i = target is { } wanted ? list.FirstIndex(group => group.Id == wanted) : -1;
        list = i >= 0 ? list.Insert(after ? i + 1 : i, moved) : list.Add(moved);
        if (list == Groups) return;
        UpdateGroups(list);
    }
}
