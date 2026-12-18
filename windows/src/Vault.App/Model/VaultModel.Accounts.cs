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

    public void ToggleSection(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (IsSearching) return;
        // Pruning against every group keeps the state of groups that are empty right now.
        var collapsed = Preferences.CollapsedSections.Intersection(SectionIDs);
        collapsed = collapsed.Contains(id) ? collapsed.Remove(id) : collapsed.Insert(id);
        Preferences = Preferences with { CollapsedSections = collapsed };
    }

    public void SetAllSectionsCollapsed(bool collapsed)
    {
        if (IsSearching) return;
        Preferences = Preferences with { CollapsedSections = collapsed ? SectionIDs : ValueSet<string>.Empty };
    }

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
    public void ShowList(ListFilter filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        _ = FlushAllHistory();
        DeletedFilter = filter is ListFilter.Deleted;
        ArchivedFilter = filter is ListFilter.Archived;
        FavoritesFilter = filter is ListFilter.Favorites;
        UngroupedFilter = filter is ListFilter.Ungrouped;
        CustomersFilter = filter is ListFilter.Customers;
        FilterGroupID = filter is ListFilter.Group byGroup ? byGroup.Id : null;
        if (CustomersFilter && SelectedCustomerID is null) SelectedCustomerID = FilteredCustomers.First?.Id;
        KeepSelectionListed();
    }

    public void KeepSelectionListed()
    {
        var listed = DeletedFilter ? FilteredDeletedEntries.Map(entry => entry.AccountID) : FilteredAccounts.Map(account => account.Id);
        if (SelectedID is { } id && listed.Contains(id)) return;
        SelectedID = listed.IsEmpty ? null : listed[0];
    }

    /// <summary>Live (not archived) accounts in a group; null counts every live account.</summary>
    public int AccountCount(Guid? inGroup) =>
        Accounts.Count(account => !account.Archived && (inGroup is null || account.GroupID == inGroup));

    public int ArchivedCount => Accounts.Count(account => account.Archived);

    /// <summary>Live (not archived) starred accounts.</summary>
    public int FavoritesCount => Accounts.Count(account => !account.Archived && account.IsFavorite);

    /// <summary>Stars or unstars an account. Not an edit: no history entry and no "last edited" change.</summary>
    public void ToggleFavorite(Guid id)
    {
        if (!Unlocked || Document is not { } doc) return;
        var i = doc.Accounts.FirstIndex(account => account.Id == id);
        if (i < 0) return;
        var starred = doc.Accounts[i];
        doc = doc with { Accounts = doc.Accounts.SetItem(i, starred with { Favorite = starred.IsFavorite ? null : true }) };
        if (!Persist(doc)) return;
        if (FavoritesFilter) KeepSelectionListed();
    }

    /// <summary>
    /// Opens the existing Confirmations window for one account. Opening it is the only
    /// thing that checks Steam, and only for this account (see ConfirmationsView).
    /// </summary>
    public void OpenConfirmations(Guid id, OpenWindowAction openWindow)
    {
        ArgumentNullException.ThrowIfNull(openWindow);
        SelectedID = id;
        openWindow(WindowID.Confirmations, id);
        Windows.Activate();
    }

    public Account? LoginConflict(string login, Guid? excluding = null)
    {
        ArgumentNullException.ThrowIfNull(login);
        var wanted = login.TrimmingWhitespaceAndNewlines();
        if (wanted.Length == 0) return null;
        return Accounts.FirstOrDefault(account =>
            account.Id != excluding && AccountImporter.SameIgnoringCase(account.Login.TrimmingWhitespaceAndNewlines(), wanted));
    }

    public void WarnAboutDuplicateLogins()
    {
        if (didWarnAboutDuplicateLogins) return;
        // Dictionary(grouping:): the accounts of one login stay in document order.
        var byLogin = new Dictionary<string, List<Account>>(StringComparer.Ordinal);
        foreach (var account in Accounts)
        {
            var login = ModelText.Lowercased(account.Login.TrimmingWhitespaceAndNewlines());
            if (!byLogin.TryGetValue(login, out var sameLogin)) byLogin[login] = sameLogin = [];
            sameLogin.Add(account);
        }
        var duplicates = byLogin.Where(pair => pair.Key.Length != 0 && pair.Value.Count > 1)
            .OrderBy(pair => pair.Key, StringComparer.Ordinal).ToList();
        if (duplicates.Count == 0) return;
        didWarnAboutDuplicateLogins = true;
        ErrorMessage = "Duplicate logins found: " + string.Join("; ", duplicates.Select(pair =>
            $"{pair.Key} (" + string.Join(", ", pair.Value.Select(account => account.DisplayName)) + ")"))
            + ". Rename the conflicting logins before importing. No accounts were merged.";
    }

    public Group? GroupFor(Account account) => Groups.FirstOrDefault(group => group.Id == account.GroupID);

    public int SecondsRemaining => SteamGuard.SecondsRemaining(Now);

    public string? Code(Account account) => GuardClock.Code(account);

    public void Copy(Account account)
    {
        ArgumentNullException.ThrowIfNull(account);
        SelectedID = account.Id;
        if (IsArchived(account.Id) || Code(account) is not { } code) return;
        // Windows: the clipboard can be held by another program. Then nothing was copied and nothing says "Copied".
        if (!TryCopyText(code)) return;
        var id = account.Id;
        CopiedID = id;
        _ = VaultTask.Run(async cancellation =>
        {
            await Task.Delay(TimeSpan.FromSeconds(1.5), cancellation);
            if (CopiedID == id) CopiedID = null;
        });
    }

    public void CopyText(string text) => _ = TryCopyText(text);

    /// <summary>
    /// Swift's <c>copyText</c>. An NSPasteboard write cannot fail; the Windows clipboard can be held open by
    /// another program, and then nothing is copied: the user is told and false is returned.
    /// </summary>
    private bool TryCopyText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (Pasteboard.SetString(text) is not { } changeCount)
        {
            ErrorMessage = "Could not copy: another program is using the clipboard. Try again.";
            return false;
        }
        Security.Copied(changeCount);
        return true;
    }

    public void Update(Account account)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (Document is not { } doc) return;
        var i = doc.Accounts.FirstIndex(candidate => candidate.Id == account.Id);
        if (i < 0) return;
        var previous = doc.Accounts[i];
        var a = account with
        {
            UpdatedAt = previous.UpdatedAt,
            WebSession = previous.WebSession,   // sessions change only through signIn/signOut
            SteamDetailsLastSavedAt = previous.SteamDetailsLastSavedAt,
            SteamDetailsSummary = previous.SteamDetailsSummary,
            SteamRegistration = previous.SteamRegistration,
            SteamGuardSetup = previous.SteamGuardSetup,
            CargoGrant = previous.CargoGrant,
            GuardAddedAt = previous.GuardAddedAt,
            Favorite = previous.Favorite,   // stars change only through toggleFavorite
        };
        if (a == previous) return;
        if (LoginConflict(account.Login, excluding: account.Id) is { } conflict)
        {
            ErrorMessage = $"An account with login {account.Login} already exists ({conflict.DisplayName})";
            return;
        }
        a = a with { UpdatedAt = DateTimeOffset.UtcNow };
        if (a.Login != previous.Login || a.SteamID != previous.SteamID || a.Password != previous.Password ||
            a.GuardSecrets != previous.GuardSecrets || (a.Archived && !previous.Archived))
        {
            Browser.Revoke(a.Id);
            BackpackUtility.Cancel(a.Id, clear: true);
        }
        doc = doc with { Accounts = doc.Accounts.SetItem(i, a) };
        if (Persist(doc))
        {
            ScheduleHistory(previous);
            if (previous.Login != a.Login) MoveFolderAfterLoginChange(previous, a);
        }
    }

    /// <summary>Archived accounts are out of use (unused or banned): Vault keeps them read-only until restored.</summary>
    public bool IsArchived(Guid id) => Accounts.FirstOrDefault(account => account.Id == id)?.Archived == true;

    public void SetArchived(Guid id, bool archived)
    {
        if (!Unlocked || Accounts.FirstOrDefault(candidate => candidate.Id == id) is not { } account || account.Archived == archived) return;
        account = account with { Archived = archived };
        Update(account);
        if (IsArchived(id) != archived) return;
        if (archived)
        {
            CargoSelection = CargoSelection.Remove(id);
            Confirmations = Confirmations.Remove(id);
            ConfirmationErrors = ConfirmationErrors.Remove(id);
            if (SelectedID == id && !ArchivedFilter) SelectedID = FilteredAccounts.First?.Id;
            StatusMessage = $"Archived {account.DisplayName}";
        }
        else
        {
            ArchivedFilter = false;
            DeletedFilter = false;
            FavoritesFilter = false;
            UngroupedFilter = false;
            CustomersFilter = false;
            FilterGroupID = null;
            SearchText = "";
            SelectedID = id;
            StatusMessage = $"Restored {account.DisplayName}";
        }
    }

    /// <summary>For authenticators whose link time Vault could not learn, such as typed secrets.</summary>
    public void StartTradeHold(Guid id)
    {
        if (Document is not { } doc) return;
        var i = doc.Accounts.FirstIndex(account => account.Id == id);
        if (i < 0 || !doc.Accounts[i].HasGuard || doc.Accounts[i].Archived) return;
        doc = doc with { Accounts = doc.Accounts.SetItem(i, doc.Accounts[i] with { GuardAddedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow }) };
        _ = Persist(doc);
    }

    public void SetSession(WebSession? session, Guid id)
    {
        if (Document is not { } doc) return;
        var i = doc.Accounts.FirstIndex(account => account.Id == id);
        if (i < 0) return;
        if (doc.Accounts[i].WebSession == session) return;
        doc = doc with { Accounts = doc.Accounts.SetItem(i, doc.Accounts[i] with { WebSession = session, UpdatedAt = DateTimeOffset.UtcNow }) };
        _ = Persist(doc);
    }

    public bool Add(Account account)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (Document is not { } doc) return false;
        if (LoginConflict(account.Login) is { } conflict)
        {
            ErrorMessage = $"An account with login {account.Login} already exists ({conflict.DisplayName})";
            return false;
        }
        if (doc.Accounts.Any(candidate => candidate.Id == account.Id))
        {
            ErrorMessage = "This account already exists in Vault.";
            return false;
        }
        doc = doc with { Accounts = doc.Accounts.Add(account) };
        var entry = new HistoryEntry { AccountID = account.Id, Kind = HistoryKind.Created, Summary = "Account created" };
        if (!Persist(doc, [entry])) return false;
        SelectedID = account.Id;
        return true;
    }

    public void Delete(Account account)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (!ConsumeAuthorization(new HistoryAction.Delete(account.Id)) || !FlushHistory(account.Id)) return;
        if (Document is not { } doc || doc.Accounts.FirstOrDefault(candidate => candidate.Id == account.Id) is not { } current) return;
        var groupName = GroupFor(current)?.Name ?? "no group";
        var entry = new HistoryEntry { AccountID = current.Id, Kind = HistoryKind.Deleted, Summary = $"Deleted from {groupName}", Before = current };
        doc = doc with { Accounts = doc.Accounts.RemoveAll(candidate => candidate.Id == account.Id) };
        if (!Persist(doc, [entry])) return;
        Browser.Revoke(account.Id);
        BackpackUtility.Cancel(account.Id, clear: true);
        Confirmations = Confirmations.Remove(account.Id);
        ConfirmationErrors = ConfirmationErrors.Remove(account.Id);
        if (SelectedID == account.Id) SelectedID = FilteredAccounts.First?.Id;
    }
}
