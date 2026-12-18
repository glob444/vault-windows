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
    public Guid? DestinationGroup(AccountDropTarget target) => throw new NotImplementedException();

    /// <summary>
    /// Moves an account in the stored order and switches the list to Custom order.
    /// Dropping it among another group's accounts moves it into that group, with a history entry.
    /// </summary>
    public void MoveAccount(Guid id, AccountDropTarget target) => throw new NotImplementedException();

    /// <summary>Moves a group before or after another. A null target is the Ungrouped section, which always stays last.</summary>
    public void MoveGroup(Guid id, Guid? target, bool after) => throw new NotImplementedException();
}
