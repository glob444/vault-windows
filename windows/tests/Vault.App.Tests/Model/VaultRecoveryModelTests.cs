using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;

namespace Vault.App.Tests.Model;

/// <summary>Port of Tests/VaultAppTests/VaultRecoveryModelTests.swift, test for test.</summary>
[Collection(WpfCollection.Name)]
public sealed class VaultRecoveryModelTests
{
    /// <summary>
    /// Swift's <c>Fixture</c>. The key store of the test is <see cref="SavedKey"/>; the recovery functions
    /// hand out copies of it, because VaultRecovery erases every key it is given.
    /// </summary>
    private sealed class Fixture : IDisposable
    {
        private readonly TempDirectory root = new();
        private readonly List<VaultModel> models = [];

        public string Root => root.Path;

        public VaultStore Store => new(Path.Combine(root.Path, "Store"));

        public string Inbox => Path.Combine(root.Path, "Inbox");

        public SymmetricKey? SavedKey { get; private set; } = SymmetricKey.Generate();

        public int Creates { get; private set; }

        public int Deletes { get; private set; }

        public int Authentications { get; private set; }

        public VaultRecoveryKeys Keys => new(
            load: () => SavedKey is { } saved ? (new SymmetricKey(saved.Span), KeyProtection.LoginKeychain) : null,
            create: () =>
            {
                Creates += 1;
                SavedKey?.Dispose();
                SavedKey = SymmetricKey.Generate();
                return (new SymmetricKey(SavedKey.Span), KeyProtection.LoginKeychain);
            },
            delete: () =>
            {
                Deletes += 1;
                SavedKey?.Dispose();
                SavedKey = null;
            });

        public void Seed() =>
            Store.Save(new VaultDocument { Accounts = [new Account { DisplayName = "Old", Login = "old" }] }, SavedKey!);

        public VaultModel Model(bool authenticated, Action? preflight = null) => Track(new VaultModel(Store, null, null, Inbox,
            authenticate: _ =>
            {
                Authentications += 1;
                return Task.FromResult(authenticated);
            },
            recoveryKeys: Keys, recoveryPreflight: preflight));

        public VaultModel Track(VaultModel model)
        {
            models.Add(model);
            return model;
        }

        public static ArchiveRestore Archive() => new(new ExportBundle
        {
            ExportedAt = DateTimeOffset.UtcNow,
            Accounts =
            [
                new ExportedAccount
                {
                    DisplayName = "Recovered", Login = "recovered", Password = "saved", SteamID = null, Group = null,
                    Archived = false, Fields = [], Notes = "", MaFileJSON = null, Attachments = [],
                },
            ],
        });

        public void Dispose()
        {
            try
            {
                foreach (var model in models) model.Dispose();
            }
            finally
            {
                SavedKey?.Dispose();
                SavedKey = null;
                root.Dispose();
            }
        }
    }

    [Fact]
    public void TestTypedConfirmationIsRequiredBeforeAuthenticationOrMutation() => AppTest.RunAsync(async () =>
    {
        using var f = new Fixture();
        f.Seed();
        var model = f.Model(authenticated: true);
        var before = File.ReadAllBytes(f.Store.DocumentURL);
        foreach (var word in new[] { "", "reset", "RESTORE" })
        {
            var error = await Assert.ThrowsAsync<VaultRecoveryError>(() => model.PerformRecoveryAsync(null, word)); // "Reset was allowed"
            Assert.Equal(VaultRecoveryError.ConfirmationRequired, error);
        }
        Assert.Equal(0, f.Authentications);
        Assert.Equal(0, f.Deletes);
        Assert.Equal(before, File.ReadAllBytes(f.Store.DocumentURL));
    });

    [Fact]
    public void TestAuthenticationCancellationCannotRestoreOrReset() => AppTest.RunAsync(async () =>
    {
        using var f = new Fixture();
        f.Seed();
        var model = f.Model(authenticated: false);
        var before = File.ReadAllBytes(f.Store.DocumentURL);
        foreach (var archive in new[] { null, Fixture.Archive() })
        {
            var error = await Assert.ThrowsAsync<VaultRecoveryError>(
                () => model.PerformRecoveryAsync(archive, archive is null ? "RESET" : "RESTORE")); // "Allowed"
            Assert.Equal(VaultRecoveryError.AuthenticationRequired, error);
        }
        Assert.Equal(0, f.Deletes);
        Assert.Equal(0, f.Creates);
        Assert.Equal(before, File.ReadAllBytes(f.Store.DocumentURL));
        Assert.False(model.RecoveryBusy);
    });

    [Fact]
    public void TestSuccessfulRestoreLeavesModelLockedAndDoesNotDeleteKey() => AppTest.RunAsync(async () =>
    {
        using var f = new Fixture();
        f.Seed();
        var model = f.Model(authenticated: true);
        _ = await model.PerformRecoveryAsync(Fixture.Archive(), "RESTORE");
        Assert.Equal(1, f.Authentications);
        Assert.Equal(0, f.Deletes);
        Assert.False(model.Unlocked);
        Assert.Null(model.Key);
        Assert.Null(model.Document);
        Assert.True(model.StatusMessage?.Contains("Restored 1", StringComparison.Ordinal) == true);
        Assert.Equal("recovered", f.Store.Load(f.SavedKey!).Accounts.First?.Login);
    });

    [Fact]
    public void TestSuccessfulResetRequiresFreshAuthenticationEachTime() => AppTest.RunAsync(async () =>
    {
        using var f = new Fixture();
        f.Seed();
        var model = f.Model(authenticated: true);
        _ = await model.PerformRecoveryAsync(null, "RESET");
        _ = await model.PerformRecoveryAsync(null, "RESET");
        Assert.Equal(2, f.Authentications);
        Assert.Equal(2, f.Deletes);
        Assert.Equal(2, f.Creates);
        Assert.False(model.Unlocked);
        Assert.True(f.Store.Load(f.SavedKey!).Accounts.IsEmpty);
    });

    [Fact]
    public void TestBusyBrowserPreventsFilesystemAndKeychainChanges() => AppTest.RunAsync(async () =>
    {
        using var f = new Fixture();
        f.Seed();
        var before = File.ReadAllBytes(f.Store.DocumentURL);
        var model = f.Model(authenticated: true, preflight: () => throw VaultRecoveryError.Busy);
        var error = await Assert.ThrowsAsync<VaultRecoveryError>(() => model.PerformRecoveryAsync(null, "RESET")); // "Allowed"
        Assert.Equal(VaultRecoveryError.Busy, error);
        Assert.Equal(0, f.Deletes);
        Assert.Equal(before, File.ReadAllBytes(f.Store.DocumentURL));
    });

    [Fact]
    public void TestLockDuringAuthenticationInvalidatesRecovery() => AppTest.RunAsync(async () =>
    {
        using var f = new Fixture();
        f.Seed();
        VaultModel model = null!;
        model = f.Track(new VaultModel(f.Store, null, null, f.Inbox,
            authenticate: _ =>
            {
                model.Lock();
                return Task.FromResult(true);
            },
            recoveryKeys: f.Keys));
        var error = await Assert.ThrowsAsync<VaultRecoveryError>(() => model.PerformRecoveryAsync(null, "RESET")); // "Allowed"
        Assert.Equal(VaultRecoveryError.AuthenticationRequired, error);
        Assert.Equal(0, f.Deletes);
    });

    [Fact]
    public void TestIsolatedTestModelHasNoProductionRecoveryKeys() => AppTest.Run(() =>
    {
        using var f = new Fixture();
        var model = f.Track(new VaultModel(f.Store, null, null, f.Inbox));
        Assert.False(model.RecoveryAvailable);
        model.BeginRecovery();
        Assert.False(model.ShowingRecovery);
    });

    /// <summary>
    /// Writes pictures of the recovery views only when <c>VAULT_RECOVERY_SNAPSHOT_DIR</c> names a folder,
    /// as in Swift. The harness window takes the size of the view and is drawn after the dispatcher has
    /// been drained (Swift sleeps 150 ms and then asks for the fitting size).
    /// </summary>
    [Fact]
    public void TestRecoveryDialogSnapshots() => AppTest.Run(() =>
    {
        if (Environment.GetEnvironmentVariable("VAULT_RECOVERY_SNAPSHOT_DIR") is not { Length: > 0 } destination) return;
        _ = Directory.CreateDirectory(destination);
        using var other = new Fixture();
        var model = other.Model(authenticated: false);
        (string Name, Func<FrameworkElement> View)[] states =
        [
            ("locked", () => new LockedView { Width = 300, Height = 460 }),
            ("archive", () => new VaultRecoverySheet()),
            ("archive-ready", () => new VaultRecoverySheet(archive: Fixture.Archive())),
            ("reset", () => new VaultRecoverySheet(initialReset: true)),
        ];
        foreach (var (name, view) in states)
        {
            ViewHarness.Run(view, model, host =>
            {
                host.Drain();
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(ViewHarness.Picture(host.View, 1)));
                using var stream = File.Create(Path.Combine(destination, name + ".png"));
                encoder.Save(stream);
            }, dark: true);
        }
    });
}
