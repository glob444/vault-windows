using System.IO;
using Vault.App.Design;
using Vault.App.Tests.Support;
using Vault.Core;

namespace Vault.App.Tests.Model;

/// <summary>
/// What the app skeleton already does for real: the isolated model that every test builds on, the two
/// Windows duties of whoever opens the store folder, and the pure parts of the start-up code.
/// </summary>
[Collection(WpfCollection.Name)]
public sealed class VaultModelSkeletonTests
{
    [Fact]
    public void AnIsolatedModelIsUnlockedWithItsDocument() => AppTest.Run(() =>
    {
        var main = TestVault.Account("Main");
        var second = TestVault.Account("Second");
        using var vault = new TestVault(new VaultDocument { Accounts = [main, second] });
        var model = vault.Model;

        Assert.True(model.Unlocked);
        Assert.Equal([main, second], model.Accounts);
        Assert.Equal(2, model.FilteredAccounts.Count);
        Assert.False(model.IsSearching);
        Assert.NotNull(model.History);
        Assert.Same(vault.Pasteboard, model.Pasteboard);
        Assert.Same(NoAppWindows.Instance, model.Windows);

        model.SearchText = "  MAI ";
        Assert.True(model.IsSearching);
        Assert.Equal([main], model.FilteredAccounts);
    });

    [Fact]
    public void ALockedModelHasNoAccounts() => AppTest.Run(() =>
    {
        using var vault = new TestVault(locked: true);
        Assert.False(vault.Model.Unlocked);
        Assert.Empty(vault.Model.Accounts);
        Assert.Null(vault.Model.History);
    });

    [Fact]
    public void DisposeTwiceIsHarmless() => AppTest.Run(() =>
    {
        var vault = new TestVault();
        vault.Model.Dispose();
        vault.Dispose();
    });

    [Fact]
    public void ProtectDataFolderKeepsLowIntegrityProcessesOutExceptFromTheBrowserFolder() => AppTest.Run(() =>
    {
        using var vault = new TestVault();
        var model = vault.Model;
        var inside = Path.Combine(vault.Root, "inside.txt");
        File.WriteAllText(inside, "x");
        _ = Directory.CreateDirectory(model.BrowserDirectory);
        Assert.Equal(Path.Combine(vault.Root, "Browser"), model.BrowserDirectory);

        model.ProtectDataFolder();
        model.ProtectDataFolder();

        Assert.True(PlatformFiles.IsLowIntegrityAccessDenied(vault.Root));
        Assert.True(PlatformFiles.IsLowIntegrityAccessDenied(inside));
        Assert.False(PlatformFiles.IsLowIntegrityAccessDenied(model.BrowserDirectory));
    });

    [Fact]
    public void ProtectDataFolderDoesNothingBeforeTheStoreFolderExists()
    {
        using var temp = new TempDirectory();
        var missing = temp.File("not-there");
        VaultModel.ProtectDataFolder(missing, Path.Combine(missing, "Browser"));
        Assert.False(Directory.Exists(missing));
    }

    [Fact]
    public void RepairDoesNothingWhenNoRecoveryWasInterrupted() => AppTest.Run(() =>
    {
        using var vault = new TestVault();
        Assert.Equal(VaultRecovery.RepairOutcome.NotNeeded, vault.Model.RepairInterruptedExchange().Outcome);
    });

    [Fact]
    public void PreferencesAreKeptOutsideTheStoreFolder()
    {
        Assert.Equal(@"C:\Users\someone\AppData\Roaming\Vault\preferences.json", App.PreferencesFile(false, @"C:\Users\someone\AppData\Roaming"));
        Assert.Equal(@"C:\Users\someone\AppData\Roaming\Vault Test\preferences.json", App.PreferencesFile(true, @"C:\Users\someone\AppData\Roaming"));
        _ = Assert.Throws<DirectoryNotFoundException>(() => App.PreferencesFile(false, ""));
    }

    [Fact]
    public void TheSavedAppearanceChoosesThePalette()
    {
        Assert.Equal(AppearanceMode.System, App.AppearanceOf(new VaultPreferences()));
        Assert.Equal(AppearanceMode.Light, App.AppearanceOf(new VaultPreferences { Appearance = VaultPreferencesAppearance.Light }));
        Assert.Equal(AppearanceMode.Dark, App.AppearanceOf(new VaultPreferences { Appearance = VaultPreferencesAppearance.Dark }));
    }

    [Fact]
    public void AFailureIsDescribedByItsMessageAndAnUnportedPartNamesItself()
    {
        Assert.Equal("The disk is full.", App.Describe(new IOException("The disk is full.")));
        Assert.Equal("inner", App.Describe(new AggregateException(new InvalidOperationException("inner"))));

        var unported = Record.Exception(NotPortedYet);
        Assert.NotNull(unported);
        Assert.Equal($"This part of Vault is not finished yet ({nameof(VaultModelSkeletonTests)}.{nameof(NotPortedYet)}).", App.Describe(unported));

        Assert.True(App.IsFatal(new OutOfMemoryException()));
        Assert.False(App.IsFatal(new InvalidOperationException()));
    }

    private static void NotPortedYet() => throw new NotImplementedException();
}
