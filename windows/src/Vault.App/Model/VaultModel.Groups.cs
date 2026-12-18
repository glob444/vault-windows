using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/VaultModel.swift, "MARK: Groups".
public sealed partial class VaultModel
{
    public void UpdateGroups(ValueList<Group> groups)
    {
        ArgumentNullException.ThrowIfNull(groups);
        if (!FlushAllHistory() || Document is not { } doc) return;
        var before = doc;
        var ids = groups.Select(group => group.Id).ToHashSet();
        doc = doc with
        {
            Groups = groups,
            Accounts = doc.Accounts.Map(account => account.GroupID is { } groupID && !ids.Contains(groupID) ? account with { GroupID = null } : account),
        };
        var filterRemoved = FilterGroupID is { } filter && !ids.Contains(filter);
        if (filterRemoved) FilterGroupID = null;
        var entries = new List<HistoryEntry>();
        foreach (var account in doc.Accounts)
        {
            if (before.Accounts.FirstOrDefault(candidate => candidate.Id == account.Id) is not { } old ||
                AccountDiff.ChangedFields(old, account).Count == 0)
            {
                continue;
            }
            entries.Add(ChangeEntry(old, account));
        }
        _ = Persist(doc, entries.ToValueList());
        if (filterRemoved) KeepSelectionListed();
    }

    public void SetGroupLogo(Guid id, string? svg)
    {
        if (!Unlocked) return;
        var list = Groups;
        var i = list.FirstIndex(group => group.Id == id);
        if (i < 0 || list[i].LogoSVG == svg) return;
        UpdateGroups(list.SetItem(i, list[i] with { LogoSVG = svg }));
    }
}
