using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/VaultModel.swift, "MARK: Accounts".
public sealed partial class VaultModel
{
    public ValueList<Group> Groups => Document?.Groups ?? ValueList<Group>.Empty;

    public ValueList<Account> Accounts => Document?.Accounts ?? ValueList<Account>.Empty;

    /// <summary>Accounts in the current list and search, in sidebar order. Collapsed sections still count.</summary>
    public ValueList<Account> FilteredAccounts =>
        ArchivedFilter ? MatchingAccounts : AccountSections.SelectMany(section => section.Accounts).ToValueList();

    private ValueList<Account> MatchingAccounts
    {
        get
        {
            IEnumerable<Account> list = Accounts.Where(account => account.Archived == ArchivedFilter);
            if (!ArchivedFilter && FilterGroupID is { } group) list = list.Where(account => account.GroupID == group);
            if (!ArchivedFilter && FavoritesFilter) list = list.Where(account => account.IsFavorite);
            if (!ArchivedFilter && UngroupedFilter) list = list.Where(account => !IsKnownGroup(account.GroupID));
            if (IsSearching)
            {
                var query = ModelText.Lowercased(ModelText.TrimmingWhitespaces(SearchText));
                list = list.Where(account =>
                    ModelText.Lowercased(account.DisplayName).Contains(query, StringComparison.Ordinal) ||
                    ModelText.Lowercased(account.Login).Contains(query, StringComparison.Ordinal));
            }
            return Preferences.AccountSort.Sorted(list);
        }
    }

    public bool IsSearching => ModelText.TrimmingWhitespaces(SearchText).Length != 0;

    /// <summary>
    /// One sidebar section per group that has accounts to show, in group order.
    /// Accounts without a group (or whose group is gone) come last.
    /// </summary>
    public sealed record AccountSection(string Id, Group? Group, ValueList<Account> Accounts)
    {
        public const string UngroupedID = "ungrouped";

        public string Title => Group?.Name ?? "Ungrouped";
    }

    public ValueList<AccountSection> AccountSections
    {
        get
        {
            if (ArchivedFilter) return ValueList<AccountSection>.Empty;
            var list = MatchingAccounts;
            var sections = new List<AccountSection>();
            foreach (var group in Groups)
            {
                var members = list.Filter(account => account.GroupID == group.Id);
                if (!members.IsEmpty) sections.Add(new AccountSection(group.Id.UuidString(), group, members));
            }
            var loose = list.Filter(account => !IsKnownGroup(account.GroupID));
            if (!loose.IsEmpty) sections.Add(new AccountSection(AccountSection.UngroupedID, null, loose));
            return sections.ToValueList();
        }
    }

    private bool IsKnownGroup(Guid? id) => id is { } value && Groups.Any(group => group.Id == value);

    /// <summary>Live accounts with no group, or whose group no longer exists.</summary>
    public int UngroupedCount => Accounts.Count(account => !account.Archived && !IsKnownGroup(account.GroupID));

    /// <summary>Headers only help once some account sits in a group.</summary>
    public bool ShowsSectionHeaders => AccountSections.Any(section => section.Group is not null);

    /// <summary>A search shows every match, so folding is set aside until it is cleared.</summary>
    public bool IsCollapsed(AccountSection section) => !IsSearching && Preferences.CollapsedSections.Contains(section.Id);

    public bool AllSectionsCollapsed
    {
        get
        {
            var sections = AccountSections;
            return !sections.IsEmpty && sections.All(section => Preferences.CollapsedSections.Contains(section.Id));
        }
    }

    private ValueSet<string> SectionIDs =>
        Groups.Select(group => group.Id.UuidString()).Append(AccountSection.UngroupedID).ToValueSet();

    public void ToggleSection(string id) => throw new NotImplementedException();

    public void SetAllSectionsCollapsed(bool collapsed) => throw new NotImplementedException();

    public Account? Selected => DeletedFilter ? null : Accounts.FirstOrDefault(account => account.Id == SelectedID);

    /// <summary>
    /// What the sidebar lists: one group (null = all), starred accounts, archived accounts, deleted ones,
    /// or the customer ledger (which swaps both the list and the details column).
    /// </summary>
    public abstract record ListFilter
    {
        private ListFilter() { }

        public sealed record Group(Guid? Id) : ListFilter;

        public sealed record Favorites : ListFilter;

        public sealed record Ungrouped : ListFilter;

        public sealed record Archived : ListFilter;

        public sealed record Deleted : ListFilter;

        public sealed record Customers : ListFilter;
    }

    /// <summary>Swift's <c>var listFilter</c> (a C# class cannot have a property and a nested type of one name).</summary>
    public ListFilter CurrentListFilter
    {
        get
        {
            if (CustomersFilter) return new ListFilter.Customers();
            if (DeletedFilter) return new ListFilter.Deleted();
            if (ArchivedFilter) return new ListFilter.Archived();
            if (FavoritesFilter) return new ListFilter.Favorites();
            if (UngroupedFilter) return new ListFilter.Ungrouped();
            return new ListFilter.Group(FilterGroupID);
        }
    }

    /// <summary>Switches the sidebar list. The selected account stays selected when the new list still shows it.</summary>
    public void ShowList(ListFilter filter) => throw new NotImplementedException();

    public void KeepSelectionListed() => throw new NotImplementedException();

    /// <summary>Live (not archived) accounts in a group; null counts every live account.</summary>
    public int AccountCount(Guid? inGroup) =>
        Accounts.Count(account => !account.Archived && (inGroup is null || account.GroupID == inGroup));

    public int ArchivedCount => Accounts.Count(account => account.Archived);

    /// <summary>Live (not archived) starred accounts.</summary>
    public int FavoritesCount => Accounts.Count(account => !account.Archived && account.IsFavorite);

    /// <summary>Stars or unstars an account. Not an edit: no history entry and no "last edited" change.</summary>
    public void ToggleFavorite(Guid id) => throw new NotImplementedException();

    /// <summary>
    /// Opens the existing Confirmations window for one account. Opening it is the only
    /// thing that checks Steam, and only for this account (see ConfirmationsView).
    /// </summary>
    public void OpenConfirmations(Guid id, OpenWindowAction openWindow) => throw new NotImplementedException();

    public Account? LoginConflict(string login, Guid? excluding = null) => throw new NotImplementedException();

    public void WarnAboutDuplicateLogins() => throw new NotImplementedException();

    public Group? GroupFor(Account account) => Groups.FirstOrDefault(group => group.Id == account.GroupID);

    public int SecondsRemaining => SteamGuard.SecondsRemaining(Now);

    public string? Code(Account account) => GuardClock.Code(account);

    public void Copy(Account account) => throw new NotImplementedException();

    public void CopyText(string text) => throw new NotImplementedException();

    public void Update(Account account) => throw new NotImplementedException();

    /// <summary>Archived accounts are out of use (unused or banned): Vault keeps them read-only until restored.</summary>
    public bool IsArchived(Guid id) => Accounts.FirstOrDefault(account => account.Id == id)?.Archived == true;

    public void SetArchived(Guid id, bool archived) => throw new NotImplementedException();

    /// <summary>For authenticators whose link time Vault could not learn, such as typed secrets.</summary>
    public void StartTradeHold(Guid id) => throw new NotImplementedException();

    public void SetSession(WebSession? session, Guid id) => throw new NotImplementedException();

    public bool Add(Account account) => throw new NotImplementedException();

    public void Delete(Account account) => throw new NotImplementedException();
}
