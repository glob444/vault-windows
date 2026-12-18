using System.IO;
using System.Text;
using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;

namespace Vault.App.Tests.Model;

/// <summary>Port of Tests/VaultAppTests/VaultModelTests.swift, test for test.</summary>
[Collection(WpfCollection.Name)]
public sealed class VaultModelTests
{
    [Fact]
    public void TestFailedInstalledReadbackKeepsModelAndDiskOnPreviousVersion() => AppTest.Run(() =>
    {
        using var root = new TempDirectory();
        var store = new VaultStore(root.Path);
        var key = SymmetricKey.Generate();
        var account = new Account { DisplayName = "Fixture", Login = "fixture", Password = "original" };
        var document = new VaultDocument { Accounts = [account] };
        store.Save(document, key);
        var original = File.ReadAllBytes(store.DocumentURL);
        var target = store.DocumentURL;
        // Every other file is read as the store reads it (the staged file is still open for writing then).
        var read = store.FileWriter.Read;
        store.FileWriter.Read = url => url == target ? [] : read(url);
        using var model = new VaultModel(store, key, document, Path.Combine(root.Path, "inbox"));
        var proposed = document with { Accounts = document.Accounts.SetItem(0, document.Accounts[0] with { Password = "unsaved change" }) };
        Assert.False(model.Persist(proposed));
        Assert.Equal("original", model.Accounts[0].Password);
        Assert.Equal(VaultStoreError.WriteVerificationFailed.Message, model.ErrorMessage);
        Assert.Equal(original, File.ReadAllBytes(target));
        Assert.Equal("original", store.Load(key).Accounts[0].Password);
    });

    [Fact]
    public void TestFilteredAccountsFollowSortPreference() => AppTest.Run(() =>
    {
        using var root = new TempDirectory();
        var older = new Account { DisplayName = "Alpha", Login = "alpha", CreatedAt = DateTimeOffset.FromUnixTimeSeconds(1_000) };
        var newer = new Account { DisplayName = "Zulu", Login = "zulu", CreatedAt = DateTimeOffset.FromUnixTimeSeconds(2_000) };
        var document = new VaultDocument { Accounts = [older, newer] };
        string[] Names(VaultPreferencesAccountSort sort)
        {
            var preferences = new VaultPreferences { AccountSort = sort };
            using var model = new VaultModel(new VaultStore(root.Path), SymmetricKey.Generate(), document,
                Path.Combine(root.Path, "inbox"), preferences: preferences);
            return [.. model.FilteredAccounts.Select(account => account.DisplayName)];
        }
        Assert.Equal(new[] { "Alpha", "Zulu" }, Names(VaultPreferencesAccountSort.Name));
        Assert.Equal(new[] { "Zulu", "Alpha" }, Names(VaultPreferencesAccountSort.Newest));
        Assert.Equal(new[] { "Alpha", "Zulu" }, Names(VaultPreferencesAccountSort.Oldest));
    });

    [Fact]
    public void TestListFiltersKeepAListedSelectionAndSurviveGroupRemoval() => AppTest.Run(() =>
    {
        var runners = new Group { Name = "Runners", ColorHex = "#1F3A5F" };
        var spare = new Group { Name = "Spare", ColorHex = "#8E8E93" };
        var alpha = new Account { DisplayName = "Alpha", Login = "alpha", GroupID = runners.Id };
        var bravo = new Account { DisplayName = "Bravo", Login = "bravo" };
        var old = new Account { DisplayName = "Old", Login = "old", GroupID = runners.Id, Archived = true };
        WithModel([runners, spare], [alpha, bravo, old], (model, _, _) =>
        {
            Assert.Equal(2, model.AccountCount(null));
            Assert.Equal(1, model.AccountCount(runners.Id));
            Assert.Equal(0, model.AccountCount(spare.Id));
            Assert.Equal(1, model.ArchivedCount);

            model.SelectedID = bravo.Id;
            model.ShowList(new VaultModel.ListFilter.Group(null));
            Assert.Equal(bravo.Id, model.SelectedID); // a still-listed selection stays
            model.ShowList(new VaultModel.ListFilter.Group(runners.Id));
            Assert.Equal(new VaultModel.ListFilter.Group(runners.Id), model.CurrentListFilter);
            Assert.Equal(alpha.Id, model.SelectedID); // Bravo isn't a Runner, so the first Runner is picked
            model.ShowList(new VaultModel.ListFilter.Group(null));
            Assert.Equal(alpha.Id, model.SelectedID);

            model.ShowList(new VaultModel.ListFilter.Archived());
            Assert.Equal(new VaultModel.ListFilter.Archived(), model.CurrentListFilter);
            Assert.Null(model.FilterGroupID);
            Assert.Equal(old.Id, model.SelectedID);

            model.ShowList(new VaultModel.ListFilter.Group(spare.Id));
            Assert.Null(model.SelectedID); // an empty group selects nothing
            model.UpdateGroups([runners]);
            Assert.Equal(new VaultModel.ListFilter.Group(null), model.CurrentListFilter); // removing the shown group falls back to All
            Assert.Equal(model.FilteredAccounts.First?.Id, model.SelectedID);
            Assert.NotNull(model.SelectedID);

            model.ShowList(new VaultModel.ListFilter.Deleted());
            Assert.Equal(new VaultModel.ListFilter.Deleted(), model.CurrentListFilter);
            Assert.Null(model.SelectedID);
        });
    });

    [Fact]
    public void TestSidebarSectionsFollowGroupOrderAndFoldWithoutHidingAccounts() => AppTest.Run(() =>
    {
        var runners = new Group { Name = "Runners", ColorHex = "#1F3A5F" };
        var main = new Group { Name = "Main", ColorHex = "#5E5CE6" };
        var empty = new Group { Name = "Empty", ColorHex = "#34C759" };
        var zed = new Account { DisplayName = "Zed", Login = "zed", GroupID = runners.Id };
        var ann = new Account { DisplayName = "Ann", Login = "ann", GroupID = runners.Id };
        var mia = new Account { DisplayName = "Mia", Login = "mia", GroupID = main.Id };
        var loose = new Account { DisplayName = "Loose", Login = "loose" };
        var orphan = new Account { DisplayName = "Orphan", Login = "orphan", GroupID = Guid.NewGuid() };
        var gone = new Account { DisplayName = "Gone", Login = "gone", GroupID = runners.Id, Archived = true };
        WithModel([runners, main, empty], [loose, mia, zed, orphan, ann, gone], (model, _, _) =>
        {
            try
            {
                Assert.Equal(new[] { "Runners", "Main", "Ungrouped" }, Titles(model)); // empty groups are hidden, ungrouped comes last
                Assert.Equal(new[] { "Ann", "Zed" }, Names(model.AccountSections[0].Accounts));
                Assert.Equal(new[] { "Loose", "Orphan" }, Names(model.AccountSections[2].Accounts)); // an unknown group counts as ungrouped
                Assert.Equal(new[] { "Ann", "Zed", "Mia", "Loose", "Orphan" }, Names(model.FilteredAccounts)); // list order matches the sections
                Assert.True(model.ShowsSectionHeaders);

                var runnersSection = model.AccountSections[0];
                model.ToggleSection(runnersSection.Id);
                Assert.True(model.IsCollapsed(runnersSection));
                Assert.Equal(5, model.FilteredAccounts.Count); // folded accounts stay listed, so selection and empty state hold
                model.SelectedID = zed.Id;
                model.KeepSelectionListed();
                Assert.Equal(zed.Id, model.SelectedID);

                model.SearchText = "zed";
                Assert.False(model.IsCollapsed(runnersSection)); // a search shows every match
                model.ToggleSection(runnersSection.Id);
                model.SetAllSectionsCollapsed(false);
                model.SearchText = "";
                Assert.True(model.IsCollapsed(runnersSection)); // folding is inert while searching

                model.SetAllSectionsCollapsed(true);
                Assert.True(model.AllSectionsCollapsed);
                Assert.True(model.Preferences.CollapsedSections.Contains(empty.Id.UuidString())); // groups that are empty now stay folded too
                model.SetAllSectionsCollapsed(false);
                Assert.True(model.Preferences.CollapsedSections.IsEmpty);

                model.ToggleSection(empty.Id.UuidString());
                model.UpdateGroups([runners, main]);
                model.ToggleSection(main.Id.UuidString());
                Assert.Equal(new[] { main.Id.UuidString() }.ToValueSet(), model.Preferences.CollapsedSections); // removed groups are pruned on the next fold

                model.ShowList(new VaultModel.ListFilter.Archived());
                Assert.True(model.AccountSections.IsEmpty);
                Assert.Equal(new[] { "Gone" }, Names(model.FilteredAccounts));
            }
            finally
            {
                UserDefaults.Standard.RemoveObject("VaultPreferences");
            }
        });
        WithModel([], [new Account { DisplayName = "Solo", Login = "solo" }], (model, _, _) =>
        {
            Assert.False(model.ShowsSectionHeaders); // no groups in use means a plain list
        });
    });

    [Fact]
    public void TestTradeHoldStartSurvivesEditorSavesAndRefreshesTheList() => AppTest.Run(() =>
    {
        const string secret = "AAECAwQFBgcICQoLDA0ODxAREhM=";
        var guarded = new Account { DisplayName = "Alpha", Login = "alpha", GuardSecrets = new GuardSecrets { SharedSecret = secret, IdentitySecret = secret } };
        var plain = new Account { DisplayName = "Bravo", Login = "bravo" };
        WithModel([guarded, plain], (model, _, _) =>
        {
            Assert.True(model.TradeHoldStarts.IsEmpty);
            model.StartTradeHold(plain.Id);
            Assert.Null(Find(model, plain.Id)?.GuardAddedAt);
            model.StartTradeHold(guarded.Id);
            var start = Assert.NotNull(Find(model, guarded.Id)?.GuardAddedAt);
            Assert.True(model.TradeHoldStarts.TryGetValue(guarded.Id, out var shown));
            Assert.Equal(start, shown);
            // An editor holding the older copy must not wipe the stamp.
            var stale = guarded with { Notes = "edited" };
            model.Update(stale);
            Assert.Equal("edited", Find(model, guarded.Id)?.Notes);
            Assert.Equal(start, Find(model, guarded.Id)?.GuardAddedAt);
        });
    });

    [Fact]
    public void TestArchivedAccountsAreReadOnlyUntilRestored() => AppTest.Run(() =>
    {
        var runners = new Group { Name = "Runners", ColorHex = "#1F3A5F" };
        const string secret = "AAECAwQFBgcICQoLDA0ODxAREhM=";
        var alpha = new Account
        {
            DisplayName = "Alpha", Login = "alpha",
            GuardSecrets = new GuardSecrets { SharedSecret = secret, IdentitySecret = secret }, GroupID = runners.Id,
        };
        var bravo = new Account { DisplayName = "Bravo", Login = "bravo" };
        WithModel([runners], [alpha, bravo], (model, _, _) =>
        {
            model.ShowList(new VaultModel.ListFilter.Group(runners.Id));
            model.SelectedID = alpha.Id;
            model.SetArchived(alpha.Id, true);
            Assert.True(model.IsArchived(alpha.Id));
            Assert.NotEqual(alpha.Id, model.SelectedID); // the archived account leaves the live list, like a deleted one
            Assert.Equal(1, model.AccountCount(null));

            model.ShowList(new VaultModel.ListFilter.Archived());
            Assert.Equal(alpha.Id, model.SelectedID);
            model.Copy(alpha);
            Assert.Equal(alpha.Id, model.SelectedID); // clicking an archived row still selects it
            Assert.Null(model.CopiedID); // but never copies its code
            model.StartTradeHold(alpha.Id);
            Assert.Null(Find(model, alpha.Id)?.GuardAddedAt);
            model.SignIn(alpha);
            Assert.False(model.SigningIn.Contains(alpha.Id));

            model.SetArchived(alpha.Id, false);
            Assert.False(model.IsArchived(alpha.Id));
            Assert.Equal(new VaultModel.ListFilter.Group(null), model.CurrentListFilter); // restore lands in All accounts
            Assert.Equal(alpha.Id, model.SelectedID);
            Assert.Equal(alpha.GuardSecrets, Find(model, alpha.Id)?.GuardSecrets); // nothing is lost
        });
    });

    [Fact]
    public void TestDraggingAnAccountSetsCustomOrderAndMovesItIntoTheDropGroup() => AppTest.Run(() =>
    {
        var runners = new Group { Name = "Runners", ColorHex = "#1F3A5F", GrantsEngineAccess = true };
        var main = new Group { Name = "Main", ColorHex = "#5E5CE6" };
        var charlie = new Account { DisplayName = "Charlie", Login = "charlie", GroupID = main.Id };
        var alpha = new Account { DisplayName = "Alpha", Login = "alpha", GroupID = main.Id };
        var bravo = new Account { DisplayName = "Bravo", Login = "bravo", GroupID = main.Id };
        var zed = new Account { DisplayName = "Zed", Login = "zed", GroupID = runners.Id };
        var loose = new Account { DisplayName = "Loose", Login = "loose" };
        WithModel([runners, main], [charlie, alpha, bravo, zed, loose], (model, _, _) =>
        {
            try
            {
                model.Preferences = model.Preferences with { AccountSort = VaultPreferencesAccountSort.Name };
                string[][] SectionNames() => [.. model.AccountSections.Select(section => Names(section.Accounts))];
                Assert.Equal(new[] { new[] { "Zed" }, ["Alpha", "Bravo", "Charlie"], ["Loose"] }, SectionNames());

                // Within a group: the on-screen order is kept and only Charlie moves.
                model.MoveAccount(charlie.Id, new VaultModel.AccountDropTarget.Account(alpha.Id, After: false));
                Assert.Equal(VaultPreferencesAccountSort.Custom, model.Preferences.AccountSort);
                Assert.Equal(new[] { new[] { "Zed" }, ["Charlie", "Alpha", "Bravo"], ["Loose"] }, SectionNames());
                Assert.True(model.History?.Entries.IsEmpty ?? false); // reordering alone writes no history

                // Onto another group's row: joins that group, recorded in history.
                model.MoveAccount(bravo.Id, new VaultModel.AccountDropTarget.Account(zed.Id, After: true));
                Assert.Equal(new[] { new[] { "Zed", "Bravo" }, ["Charlie", "Alpha"], ["Loose"] }, SectionNames());
                Assert.Equal(runners.Id, Find(model, bravo.Id)?.GroupID);
                Assert.Equal(new[] { bravo.Id }, model.History?.Entries.Select(entry => entry.AccountID).ToArray());

                // Onto a header: top of that group. Ungrouped clears the group.
                model.MoveAccount(loose.Id, new VaultModel.AccountDropTarget.Section(main.Id));
                Assert.Equal(new[] { new[] { "Zed", "Bravo" }, ["Loose", "Charlie", "Alpha"] }, SectionNames());
                model.MoveAccount(alpha.Id, new VaultModel.AccountDropTarget.Section(null));
                Assert.Equal(new[] { new[] { "Zed", "Bravo" }, ["Loose", "Charlie"], ["Alpha"] }, SectionNames());
                Assert.Null(Find(model, alpha.Id)?.GroupID);

                // The order lives in the vault itself, so it survives a restart and reaches other sort choices unharmed.
                Assert.Equal(new[] { "Loose", "Charlie", "Zed", "Bravo", "Alpha" }, model.Document is { } saved ? Names(saved.Accounts) : null);

                // No reordering while a search shows part of the list.
                model.SearchText = "a";
                model.MoveAccount(alpha.Id, new VaultModel.AccountDropTarget.Section(main.Id));
                Assert.Null(Find(model, alpha.Id)?.GroupID);
            }
            finally
            {
                // Windows: the preference written above must not reach the next test (Swift's suite leaves it behind).
                UserDefaults.Standard.RemoveObject("VaultPreferences");
            }
        });
    });

    [Fact]
    public void TestDraggingGroupsReordersThemAndUngroupedStaysLast() => AppTest.Run(() =>
    {
        var a = new Group { Name = "A", ColorHex = "#111111" };
        var b = new Group { Name = "B", ColorHex = "#222222" };
        var c = new Group { Name = "C", ColorHex = "#333333" };
        WithModel([a, b, c], [new Account { DisplayName = "One", Login = "one", GroupID = a.Id }], (model, _, _) =>
        {
            string[] GroupNames() => [.. model.Groups.Select(group => group.Name)];
            model.MoveGroup(c.Id, a.Id, after: false);
            Assert.Equal(new[] { "C", "A", "B" }, GroupNames());
            model.MoveGroup(c.Id, b.Id, after: true);
            Assert.Equal(new[] { "A", "B", "C" }, GroupNames());
            model.MoveGroup(a.Id, null, after: false);
            Assert.Equal(new[] { "B", "C", "A" }, GroupNames());
            model.MoveGroup(a.Id, a.Id, after: true);
            Assert.Equal(new[] { "B", "C", "A" }, GroupNames());
            Assert.True(model.History?.Entries.IsEmpty ?? false);
        });
    });

    [Fact]
    public void TestGroupLogoIsSavedAndOldGroupsDecodeWithoutOne() => AppTest.Run(() =>
    {
        var main = new Group { Name = "Main", ColorHex = "#5E5CE6" };
        WithModel([main], [], (model, _, _) =>
        {
            model.SetGroupLogo(main.Id, GroupLogo.Clover);
            Assert.Equal(GroupLogo.Clover, model.Groups.First?.LogoSVG);
            // Swift: NSImage(data:) is not nil. The Windows counterpart is the renderer the sidebar uses.
            Assert.NotNull(GroupLogoCache.Image(GroupLogo.Clover)); // the built-in logo renders
            model.SetGroupLogo(main.Id, null);
            Assert.Null(model.Groups.First?.LogoSVG);
        });
        const string old = """{"id":"6F1C2C0E-9B53-4C3B-9B0B-2D6C7E1F0A11","name":"Main","colorHex":"#5E5CE6","grantsEngineAccess":false}""";
        var decoded = VaultJson.Decode<Group>(old);
        Assert.Null(decoded.LogoSVG);
        _ = Assert.Throws<GroupLogo.ImportError>(() => GroupLogo.Markup("hello"u8));
        _ = Assert.Throws<GroupLogo.ImportError>(() => GroupLogo.Markup(new byte[GroupLogo.MaxBytes + 1]));
        Assert.Equal("<svg/>", GroupLogo.Markup(" <svg/> "u8));
    });

    /// <summary>Swift's <c>withModel(groups:accounts:_:)</c>: the store is <c>root\store</c>, the inbox <c>root\inbox</c>.</summary>
    private static void WithModel(ValueList<Group> groups, ValueList<Account> accounts, Action<VaultModel, string, SymmetricKey> body)
    {
        using var root = new TempDirectory();
        // The model owns the key and erases it when it is disposed; until then the test may use it too.
        var key = SymmetricKey.Generate();
        var store = new VaultStore(Path.Combine(root.Path, "store"));
        var document = new VaultDocument { Groups = groups, Accounts = accounts };
        store.Save(document, key);
        using var model = new VaultModel(store, key, document, Path.Combine(root.Path, "inbox"));
        body(model, root.Path, key);
    }

    private static void WithModel(ValueList<Account> accounts, Action<VaultModel, string, SymmetricKey> body) =>
        WithModel(Group.Defaults, accounts, body);

    private static string WriteFile(string name, byte[] data, string root)
    {
        var url = Path.Combine(root, name);
        File.WriteAllBytes(url, data);
        return url;
    }

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static byte[] MaFile(string login, string shared = "AAECAwQFBgcICQoLDA0ODxAREhM=") => Utf8(
        "{\"account_name\":\"" + login + "\",\"shared_secret\":\"" + shared +
        "\",\"identity_secret\":\"yMfGxcTDwsHAv769vLu6ubi3trU=\",\"Session\":{\"SteamID\":\"76561198000000001\"}}");

    private static Account? Find(VaultModel model, Guid id) => model.Accounts.FirstOrDefault(account => account.Id == id);

    private static string[] Names(IEnumerable<Account> accounts) => [.. accounts.Select(account => account.DisplayName)];

    private static string[] Titles(VaultModel model) => [.. model.AccountSections.Select(section => section.Title)];

    [Fact]
    public void TestWrongLoginMaFileStaysInFolderAndNamesItsOwner() => AppTest.Run(() =>
    {
        var alice = new Account { DisplayName = "Alice", Login = "alice" };
        var bob = new Account { DisplayName = "Bob", Login = "bob" };
        WithModel([alice, bob], (model, root, key) =>
        {
            var url = WriteFile("bob.maFile", MaFile("bob"), root);
            _ = model.Absorb([url], "alice", alice);
            Assert.Equal([alice, bob], model.Accounts);
            Assert.True(File.Exists(url));
            Assert.True(model.FailedFolderFiles.Contains(url));
            Assert.Contains("it belongs to bob", model.StatusMessage, StringComparison.Ordinal);
            Assert.Contains("Bob's folder", model.StatusMessage, StringComparison.Ordinal);
        });
    });

    [Fact]
    public void TestMatchingLoginIgnoresCase() => AppTest.Run(() =>
    {
        var alice = new Account { DisplayName = "Alice", Login = "Alice" };
        WithModel([alice], (model, root, key) =>
        {
            var url = WriteFile("alice.maFile", MaFile("alice"), root);
            _ = model.Absorb([url], "Alice", alice);
            Assert.False(File.Exists(url));
            var saved = model.Store.Load(key).Accounts[0];
            Assert.Equal(alice.Id, saved.Id);
            Assert.Equal("Alice", saved.Login);
            Assert.NotNull(saved.GuardSecrets);
        });
    });

    [Fact]
    public void TestSecondGuardFileIsKept() => AppTest.Run(() =>
    {
        var alice = new Account
        {
            DisplayName = "Alice", Login = "alice", SteamID = "76561198000000001",
            GuardSecrets = new GuardSecrets { SharedSecret = "old", IdentitySecret = "old" },
        };
        WithModel([alice], (model, root, key) =>
        {
            var url = WriteFile("alice.maFile", MaFile("alice"), root);
            _ = model.Absorb([url], "alice", alice);
            Assert.True(File.Exists(url));
            Assert.Equal([alice], model.Accounts);
            Assert.Contains("already have those values", model.StatusMessage, StringComparison.Ordinal);
        });
    });

    [Fact]
    public void TestNewFolderUsesParsedLoginAndRejectsAnotherLogin() => AppTest.Run(() =>
    {
        WithModel([], (model, root, key) =>
        {
            var alice = WriteFile("alice.maFile", MaFile("alice"), root);
            var bob = WriteFile("bob.txt", Utf8("Login: bob\nPassword: b"), root);
            _ = model.Absorb([alice, bob], "Nickname", null);
            _ = Assert.Single(model.Accounts);
            Assert.Equal("alice", model.Accounts[0].Login);
            Assert.Equal("Nickname", model.Accounts[0].DisplayName);
            Assert.True(model.Accounts[0].Password.Length == 0);
            Assert.False(File.Exists(alice));
            Assert.True(File.Exists(bob));
        });
    });

    [Fact]
    public void TestDuplicateAddAndRenameAreRejectedIncludingArchivedAccounts() => AppTest.Run(() =>
    {
        var alice = new Account { DisplayName = "Alice", Login = "alice", Archived = true };
        var bob = new Account { DisplayName = "Bob", Login = "bob" };
        WithModel([alice, bob], (model, root, key) =>
        {
            Assert.False(model.Add(new Account { DisplayName = "Another Alice", Login = "ALICE" }));
            Assert.Contains("already exists (Alice)", model.ErrorMessage, StringComparison.Ordinal);
            var renamed = bob with { Login = "Alice" };
            model.Update(renamed);
            Assert.Equal([alice, bob], model.Accounts);
            Assert.Equal(new[] { "alice", "bob" }, model.Store.Load(key).Accounts.Select(account => account.Login).ToArray());
        });
    });

    [Fact]
    public void TestLoginConflictIgnoresCaseEmptyLoginsAndOwnID() => AppTest.Run(() =>
    {
        var alice = new Account { DisplayName = "Alice", Login = "alice" };
        var blank = new Account { DisplayName = "Blank", Login = "" };
        WithModel([alice, blank], (model, _, _) =>
        {
            Assert.Equal(alice.Id, model.LoginConflict("ALICE")?.Id);
            Assert.Equal(alice.Id, model.LoginConflict(" alice ")?.Id);
            Assert.Null(model.LoginConflict("Alice", excluding: alice.Id));
            Assert.Null(model.LoginConflict(""));
            Assert.Null(model.LoginConflict("  "));
            Assert.True(model.Add(new Account { DisplayName = "Bob", Login = "bob" }));
            Assert.Equal(3, model.Accounts.Count);
        });
    });

    [Fact]
    public void TestLegacyDuplicateWarningAppearsOnlyOnceAndDoesNotMergeAccounts() => AppTest.Run(() =>
    {
        ValueList<Account> accounts = [new Account { DisplayName = "First", Login = "alice" }, new Account { DisplayName = "Second", Login = "Alice" }];
        WithModel(accounts, (model, root, key) =>
        {
            model.WarnAboutDuplicateLogins();
            Assert.Contains("alice (First, Second)", model.ErrorMessage, StringComparison.Ordinal);
            model.ErrorMessage = null;
            model.WarnAboutDuplicateLogins();
            Assert.Null(model.ErrorMessage);
            var url = WriteFile("alice.txt", Utf8("Login: alice\nPassword: x"), root);
            var summary = model.ImportFiles([url]);
            _ = Assert.Single(summary.Failed);
            Assert.Equal(accounts, model.Accounts);
            _ = model.Absorb([url], "alice", accounts[0]);
            Assert.Equal(accounts, model.Accounts);
            Assert.True(File.Exists(url));
        });
    });

    [Fact]
    public void TestNewNicknameFolderCannotCreateDuplicateLogin() => AppTest.Run(() =>
    {
        var alice = new Account { DisplayName = "Alice", Login = "alice" };
        WithModel([alice], (model, root, key) =>
        {
            var url = WriteFile("alice.maFile", MaFile("alice"), root);
            _ = model.Absorb([url], "Nickname", null);
            Assert.Equal([alice], model.Accounts);
            Assert.True(File.Exists(url));
            Assert.Contains("already belongs to Alice", model.StatusMessage, StringComparison.Ordinal);
        });
    });

    [Fact]
    public void TestSelectedAccountRefreshesAfterImportAndUnchangedUpdateDoesNotSave() => AppTest.Run(() =>
    {
        var alice = new Account { DisplayName = "Alice", Login = "alice", UpdatedAt = DateTimeOffset.FromUnixTimeSeconds(100) };
        WithModel([alice], (model, root, key) =>
        {
            model.SelectedID = alice.Id;
            var tick = model.AccountsChangedTick;
            var url = WriteFile("alice.txt", Utf8("Login: alice\nPassword: x\nPhone: 123"), root);
            Assert.Equal(1, model.ImportFiles([url]).Updated);
            var fresh = Assert.IsType<Account>(model.Selected);
            Assert.Equal("x", fresh.Password);
            Assert.Equal("123", fresh.Fields.First?.Value);
            Assert.True(model.AccountsChangedTick > tick);
            var afterImport = model.AccountsChangedTick;
            var stored = File.ReadAllBytes(model.Store.DocumentURL);
            var copy = fresh with { UpdatedAt = SwiftDate.DistantPast };
            model.Update(copy);
            Assert.Equal(fresh.UpdatedAt, model.Selected?.UpdatedAt);
            Assert.Equal(afterImport, model.AccountsChangedTick);
            Assert.Equal(stored, File.ReadAllBytes(model.Store.DocumentURL));
            copy = copy with { Notes = "Typed after the editor reloaded" };
            model.Update(copy);
            Assert.Equal("x", model.Store.Load(key).Accounts[0].Password);
            Assert.Equal(fresh.Fields, model.Selected?.Fields);
        });
    });

    [Fact]
    public void TestModelMutationsNotifyEditorsAndPreserveCurrentSession() => AppTest.Run(() =>
    {
        var alice = new Account { DisplayName = "Alice", Login = "alice" };
        WithModel([alice], (model, root, key) =>
        {
            model.SelectedID = alice.Id;
            var tick = model.AccountsChangedTick;
            var session = new WebSession { SteamID = "76561198000000001", AccessToken = "access", RefreshToken = "refresh" };
            model.SetSession(session, alice.Id);
            Assert.True(model.AccountsChangedTick > tick);
            tick = model.AccountsChangedTick;
            model.Update(alice); // a stale session alone must not trigger a save
            Assert.Equal(session, model.Selected?.WebSession);
            Assert.Equal(tick, model.AccountsChangedTick);
            var archived = Assert.IsType<Account>(model.Selected) with { Archived = true };
            model.Update(archived);
            Assert.True(model.AccountsChangedTick > tick);
            tick = model.AccountsChangedTick;
            model.UpdateGroups([]);
            Assert.True(model.AccountsChangedTick > tick);
            tick = model.AccountsChangedTick;
            var url = WriteFile("alice.txt", Utf8("Login: alice\nPhone: 123"), root);
            _ = model.Absorb([url], "alice", alice);
            Assert.True(model.AccountsChangedTick > tick);
            tick = model.AccountsChangedTick;
            Assert.Equal(1, model.ImportMaFileData([("bob.maFile", MaFile("bob"))]).Imported);
            Assert.True(model.AccountsChangedTick > tick);
        });
    });

    [Fact]
    public void TestRenameRemovesEmptyOldFolder() => AppTest.Run(() =>
    {
        var alice = new Account { DisplayName = "Alice", Login = "alice" };
        WithModel([alice], (model, root, key) =>
        {
            var source = model.Folder(alice);
            _ = Directory.CreateDirectory(source);
            var renamed = alice with { Login = "newalice" };
            model.Update(renamed);
            Assert.False(Directory.Exists(source));
            Assert.Equal("newalice", model.Store.Load(key).Accounts[0].Login);
        });
    });

    [Fact]
    public void TestRenameMovesNonemptyFolderAndClearsSkippedPaths() => AppTest.Run(() =>
    {
        var alice = new Account { DisplayName = "Alice", Login = "alice" };
        WithModel([alice], (model, _, _) =>
        {
            var source = model.Folder(alice);
            _ = Directory.CreateDirectory(source);
            var payload = Utf8("keep these bytes");
            var url = WriteFile("pending.txt", payload, source);
            model.FailedFolderFiles = model.FailedFolderFiles.Insert(url);
            var renamed = alice with { Login = "newalice" };
            model.Update(renamed);
            Assert.False(Directory.Exists(source));
            Assert.Equal(payload, File.ReadAllBytes(Path.Combine(model.Folder(renamed), "pending.txt")));
            Assert.False(model.FailedFolderFiles.Contains(url));
        });
    });

    [Fact]
    public void TestRenameDoesNotOverwriteAnExistingDestinationFolder() => AppTest.Run(() =>
    {
        var alice = new Account { DisplayName = "Alice", Login = "alice" };
        WithModel([alice], (model, _, _) =>
        {
            var renamed = alice with { Login = "newalice" };
            foreach (var account in new[] { alice, renamed })
            {
                _ = Directory.CreateDirectory(model.Folder(account));
                File.WriteAllBytes(Path.Combine(model.Folder(account), "pending.txt"), Utf8(account.Login));
            }
            model.Update(renamed);
            foreach (var account in new[] { alice, renamed })
            {
                Assert.Equal(Utf8(account.Login), File.ReadAllBytes(Path.Combine(model.Folder(account), "pending.txt")));
            }
            Assert.Contains("already exists", model.StatusMessage, StringComparison.Ordinal);
        });
    });

    [Fact]
    public void TestFolderMatchingUsesIdentifiersAndRejectsAmbiguousSanitizedNames() => AppTest.Run(() =>
    {
        var alice = new Account { DisplayName = "Nickname", Login = "alice", SteamID = "76561198000000001" };
        var blank = new Account { DisplayName = "Another Nickname", Login = "" };
        var first = new Account { DisplayName = "First", Login = "a/b" };
        var second = new Account { DisplayName = "Second", Login = "a:b" };
        WithModel([alice, blank, first, second], (model, _, _) =>
        {
            Assert.True(model.AccountsMatchingFolder("Nickname").IsEmpty);
            Assert.True(model.AccountsMatchingFolder("Another Nickname").IsEmpty);
            Assert.Equal(new[] { alice.Id }, model.AccountsMatchingFolder("ALICE").Select(account => account.Id).ToArray());
            Assert.Equal(new[] { alice.Id }, model.AccountsMatchingFolder("76561198000000001").Select(account => account.Id).ToArray());
            Assert.Equal(new[] { blank.Id }, model.AccountsMatchingFolder(VaultModel.FolderName(blank)).Select(account => account.Id).ToArray());
            var source = model.Folder(first);
            _ = Directory.CreateDirectory(source);
            var url = WriteFile("wallet.txt", Utf8("wallet-code"), source);
            File.SetLastWriteTimeUtc(url, DateTime.UtcNow.AddSeconds(-10));
            model.ScanAccountFolders();
            Assert.True(File.Exists(url));
            Assert.True(model.Accounts.All(account => account.Fields.IsEmpty));
            Assert.Contains("multiple accounts match", model.StatusMessage, StringComparison.Ordinal);
            var renamed = first with { Login = "newlogin" };
            model.Update(renamed);
            Assert.True(File.Exists(url));
        });
    });

    [Fact]
    public void TestFailedAddUpdateAndImportDoNotPublishUnsavedChanges() => AppTest.Run(() =>
    {
        var alice = new Account { DisplayName = "Alice", Login = "alice" };
        WithModel([alice], (model, root, key) =>
        {
            File.WriteAllBytes(model.Store.BackupsDirectory, Utf8("blocked"));
            var tick = model.AccountsChangedTick;
            Assert.False(model.Add(new Account { DisplayName = "Bob", Login = "bob" }));
            var changed = alice with { Password = "new" };
            model.Update(changed);
            var url = WriteFile("alice.txt", Utf8("Login: alice\nPassword: x"), root);
            var summary = model.ImportFiles([url]);
            Assert.Equal(0, summary.Imported);
            Assert.Equal(0, summary.Updated);
            Assert.False(summary.Failed.IsEmpty);
            var sda = model.ImportMaFileData([("bob.maFile", MaFile("bob"))]);
            Assert.Equal(0, sda.Imported);
            Assert.False(sda.Failed.IsEmpty);
            Assert.Equal([alice], model.Accounts);
            Assert.Equal(tick, model.AccountsChangedTick);
            Assert.Equal("", model.Store.Load(key).Accounts[0].Password);
            Assert.True(File.Exists(url));
        });
    });

    [Fact]
    public void TestSkippedImportsDoNotWriteOrRotateBackups() => AppTest.Run(() =>
    {
        var alice = new Account { DisplayName = "Alice", Login = "alice", Password = "x" };
        WithModel([alice], (model, root, key) =>
        {
            var original = File.ReadAllBytes(model.Store.DocumentURL);
            var url = WriteFile("alice.txt", Utf8("Login: alice\nPassword: y"), root);
            Assert.Equal(1, model.ImportFiles([url]).Skipped);
            Assert.Equal(original, File.ReadAllBytes(model.Store.DocumentURL));
            Assert.False(Path.Exists(model.Store.BackupsDirectory));
        });
    });

    [Fact]
    public void TestMultiAccountSheetImportsByLoginAndKeepsOriginalWhenSomeValuesAreSkipped() => AppTest.Run(() =>
    {
        var alice = new Account { DisplayName = "Alice", Login = "alice", Password = "original" };
        WithModel([alice], (model, root, key) =>
        {
            var url = WriteFile("accounts.txt", Utf8("Login: alice\nPassword: replacement\nLogin: bob\nPassword: b"), root);
            _ = model.Absorb([url], "alice", alice);
            Assert.True(File.Exists(url));
            Assert.True(model.FailedFolderFiles.Contains(url));
            Assert.Equal("original", Find(model, alice.Id)?.Password);
            Assert.Equal("b", model.Store.Load(key).Accounts.FirstOrDefault(account => account.Login == "bob")?.Password);
            Assert.Contains("original kept", model.StatusMessage, StringComparison.Ordinal);
        });
    });

    [Fact]
    public void TestAttachmentSaveFailureKeepsFileAndDoesNotAddMetadata() => AppTest.Run(() =>
    {
        var alice = new Account { DisplayName = "Alice", Login = "alice" };
        WithModel([alice], (model, root, key) =>
        {
            File.WriteAllBytes(model.Store.AttachmentsDirectory, Utf8("blocked"));
            byte[] data = [0, 1, 2, 3];
            var url = WriteFile("image.png", data, root);
            _ = model.Absorb([url], "alice", alice);
            Assert.Equal(data, File.ReadAllBytes(url));
            Assert.Equal([alice], model.Accounts);
            Assert.Contains("could not save the attachment", model.StatusMessage, StringComparison.Ordinal);
        });
    });

    [Fact]
    public void TestAbsorbKeepsFileWhenNoValuesWereStored() => AppTest.Run(() =>
    {
        var alice = new Account { DisplayName = "Alice", Login = "alice", Password = "x" };
        WithModel([alice], (model, root, key) =>
        {
            var url = WriteFile("alice.txt", Utf8("Login: alice\nPassword: y"), root);
            var status = model.Absorb([url], "alice", alice);
            Assert.True(File.Exists(url));
            Assert.True(model.FailedFolderFiles.Contains(url));
            Assert.Contains("alice.txt", status, StringComparison.Ordinal);
            Assert.Contains("already have those values", status, StringComparison.Ordinal);
            Assert.Equal([alice], model.Accounts);
            Assert.Equal("x", model.Store.Load(key).Accounts.First?.Password);
        });
    });

    [Fact]
    public void TestAbsorbConsumesOnlySavedFilesInTheBatch() => AppTest.Run(() =>
    {
        var alice = new Account { DisplayName = "Alice", Login = "alice", Password = "x" };
        WithModel([alice], (model, root, key) =>
        {
            var skipped = WriteFile("password.txt", Utf8("Login: alice\nPassword: y"), root);
            var saved = WriteFile("phone.txt", Utf8("Login: alice\nPhone: 123"), root);
            _ = model.Absorb([skipped, saved], "alice", alice);
            Assert.True(File.Exists(skipped));
            Assert.False(File.Exists(saved));
            Assert.Equal("123", model.Store.Load(key).Accounts[0].Fields.First?.Value);
        });
    });

    [Fact]
    public void TestAbsorbKeepsPartiallyMergedFile() => AppTest.Run(() =>
    {
        var alice = new Account { DisplayName = "Alice", Login = "alice", Password = "x" };
        WithModel([alice], (model, root, key) =>
        {
            var url = WriteFile("alice.txt", Utf8("Login: alice\nPassword: y\nPhone: 123"), root);
            _ = model.Absorb([url], "alice", alice);
            Assert.True(File.Exists(url));
            Assert.Equal("x", model.Accounts[0].Password);
            Assert.Equal("123", model.Accounts[0].Fields.First?.Value);
        });
    });

    [Fact]
    public void TestAttachmentIsEncryptedBeforeOriginalIsRemoved() => AppTest.Run(() =>
    {
        var alice = new Account { DisplayName = "Alice", Login = "alice" };
        WithModel([alice], (model, root, key) =>
        {
            byte[] data = [0, 1, 2, 3, 4];
            var url = WriteFile("image.png", data, root);
            _ = model.Absorb([url], "alice", alice);
            Assert.False(File.Exists(url));
            var attachment = Assert.IsType<Attachment>(model.Store.Load(key).Accounts[0].Attachments.First);
            Assert.Equal(data, model.Store.LoadAttachment(attachment.Id, key));
            File.WriteAllBytes(url, data);
            _ = model.Absorb([url], "alice", alice);
            Assert.True(File.Exists(url));
            _ = Assert.Single(model.Accounts[0].Attachments);
        });
    });

    [Fact]
    public void TestFailedSaveKeepsSourceAndModelUnchanged() => AppTest.Run(() =>
    {
        var alice = new Account { DisplayName = "Alice", Login = "alice" };
        WithModel([alice], (model, root, key) =>
        {
            var url = WriteFile("alice.txt", Utf8("Login: alice\nPassword: x"), root);
            Directory.Delete(model.Store.Directory, recursive: true);
            File.WriteAllBytes(model.Store.Directory, []); // deterministically prevent saving
            _ = model.Absorb([url], "alice", alice);
            Assert.True(File.Exists(url));
            Assert.Equal([alice], model.Accounts);
            Assert.Contains("could not save the vault", model.StatusMessage, StringComparison.Ordinal);
        });
    });
}
