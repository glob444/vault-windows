using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using Vault.App.Platform;
using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/DisposableTestVault.swift.
public sealed partial class VaultModel
{
    /// <summary>
    /// The production app has no passwordless launch option. Only the separately
    /// identified debug app (AppInfo.Current.IsTestApp) uses its own persistent store and Credential
    /// Manager key. Arguments of the test app: <c>--disposable</c>, <c>--test-seed &lt;file&gt;</c>,
    /// <c>--demo-sections</c>.
    /// </summary>
    public static VaultModel ForApplication()
    {
        if (!AppInfo.Current.IsTestApp) return new VaultModel();
#if DEBUG
        var arguments = Environment.GetCommandLineArgs();
        if (arguments.Contains("--disposable") || arguments.Contains("--test-seed") || arguments.Contains("--demo-sections"))
        {
            return DisposableTestVault();
        }
        return PersistentTestVault();
#else
        // Swift: fatalError. App shows it as "Vault could not start." and quits.
        throw new InvalidOperationException("The test app requires a debug build.");
#endif
    }

#if DEBUG
    private static VaultModel PersistentTestVault()
    {
        var storage = new TestVaultStorage(TestVaultStorage.DefaultRoot);
        var preferences = VaultPreferences.Load() with { KeepInDock = true };
        var profiles = Path.Combine(storage.Store.Directory, "Browser", "Profiles") + Path.DirectorySeparatorChar;
        Action preflight = () => ThrowIfBrowserUsesProfiles(profiles);
        TestVaultStorage.Opened? opened = null;
        string? failure = null;
        try
        {
            // Windows: an interrupted recovery is put right before the store is read (PORTING.md, "Start-up and shutdown").
            _ = RepairInterruptedExchange(storage.Store, storage.AccountsDirectory);
            opened = storage.Open();
        }
        catch (Exception error)
        {
            failure = error.Message;
        }
        VaultModel model;
        if (opened is not null)
        {
            ProtectTestDataFolder(storage.Store);
            // The model owns the key from here on.
            model = new VaultModel(storage.Store, opened.Key, opened.Document, storage.AccountsDirectory, opened.History, preferences,
                authenticate: VaultSecurity.AuthenticateAsync, recoveryKeys: TestVaultKeychain.RecoveryKeys, recoveryPreflight: preflight,
                pasteboard: new SystemPasteboard());
            model.SelectedID = model.FilteredAccounts.First?.Id;
            model.StatusMessage = "Saved test workspace · Accounts stay here across restarts.";
        }
        else
        {
            // Stay locked, using only test paths. An error must never fall back
            // to the real Vault or a fresh disposable workspace.
            model = new VaultModel(storage.Store, key: null, document: null, storage.AccountsDirectory, preferences: preferences,
                authenticate: VaultSecurity.AuthenticateAsync, recoveryKeys: TestVaultKeychain.RecoveryKeys, recoveryPreflight: preflight,
                pasteboard: new SystemPasteboard());
            model.ErrorMessage = $"Could not open Vault Test. {failure} Choose Recover or reset to continue.";
        }
        model.ShowDetails = true;
        model.StartTestSession();
        return model;
    }

    /// <summary>
    /// Windows addition: the store folder now exists, so low-integrity processes are kept out of it
    /// (PORTING.md, "Start-up and shutdown"). A refusal is not an error here: App repeats the call at start
    /// and the model repeats it before it starts a helper or a browser, where it matters.
    /// </summary>
    private static void ProtectTestDataFolder(VaultStore store)
    {
        try { ProtectDataFolder(store.Directory, Path.Combine(store.Directory, "Browser")); }
        catch (PlatformException)
        {
        }
    }

    /// <summary>Swift's <c>private struct TestSeed: Decodable</c>.</summary>
    private sealed record TestSeed
    {
        [System.Text.Json.Serialization.JsonPropertyName("login")] public required string Login { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("password")] public required string Password { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("steamID")] public required string SteamID { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("sharedSecret")] public required string SharedSecret { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("fields")] public ValueList<Field>? Fields { get; init; }

        /// <summary>Never prints the password or the secret (a record's generated <c>ToString</c> would).</summary>
        public override string ToString() => "<TestSeed: redacted>";
    }

    private static VaultModel DisposableTestVault()
    {
        var root = Path.Combine(Path.GetTempPath(), "vault-test-" + Guid.NewGuid().UuidString());
        var store = new VaultStore(Path.Combine(root, "Store"));
        var key = SymmetricKey.Generate(256);
        var document = new VaultDocument();
        var seedFailed = false;
        var arguments = Environment.GetCommandLineArgs();
        var index = Array.IndexOf(arguments, "--test-seed");
        if (index >= 0 && index + 1 < arguments.Length)
        {
            try
            {
                document = document with { Accounts = [ReadTestSeed(arguments[index + 1], Path.GetTempPath())] };
            }
            catch (Exception)
            {
                // Swift: catch { seedFailed = true }. Whatever went wrong, the test vault stays empty.
                seedFailed = true;
            }
        }
        if (arguments.Contains("--demo-sections"))
        {
            document = document with { Accounts = document.Accounts.AddRange(DemoSectionAccounts(document.Groups)) };
        }
        var preferences = new VaultPreferences { KeepInDock = true, CopyCodeOnClick = false };
        // The model owns the key from here on.
        var model = new VaultModel(store, key, document, Path.Combine(root, "Accounts"), preferences: preferences,
            pasteboard: new SystemPasteboard());
        try
        {
            // Mode 0700: the folder belongs to the user alone.
            AtomicFileWriter.CreateDirectory(root);
            store.Save(document, key);
            ProtectTestDataFolder(store);
        }
        catch (Exception)
        {
            model.ErrorMessage = "Could not create the disposable test workspace.";
        }
        model.SelectedID = document.Accounts.First?.Id;
        model.ShowDetails = true;
        model.StatusMessage = seedFailed
            ? "Test seed could not be loaded. The test vault is empty."
            : "Disposable passwordless test vault. Your real Vault is not connected.";
        model.StartTestSession(disposable: true);
        return model;
    }

    /// <summary>
    /// The account of <c>--test-seed &lt;file&gt;</c>. The file must be a plain file (not a link) that belongs
    /// to the current user, smaller than 64 KiB, and inside <paramref name="temporaryDirectory"/> once every
    /// link in both paths is resolved; it is deleted after it was read, whatever it held. Throws for
    /// anything else, and then the file is left alone.
    /// </summary>
    /// <remarks>
    /// Swift also requires mode 0600. Windows has no file mode: per PORTING.md ("Windows in place of
    /// macOS") the check is the owner and "a plain file, not a link".
    /// </remarks>
    internal static Account ReadTestSeed(string path, string temporaryDirectory)
    {
        var url = Path.GetFullPath(path);
        if (PlatformFiles.GetKind(url) != PathKind.File ||
            !PlatformFiles.IsOwnedByCurrentUser(url) ||
            new FileInfo(url).Length >= 65536 ||
            !PlatformFiles.ResolveFinalPath(url).StartsWith(
                Path.TrimEndingDirectorySeparator(PlatformFiles.ResolveFinalPath(temporaryDirectory)) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException("The test seed file is not acceptable.");
        }
        TestSeed seed;
        try
        {
            seed = VaultJson.Decode<TestSeed>(VaultStore.ReadFile(url));
        }
        finally
        {
            // Swift: defer { try? FileManager.default.removeItem(at: url) }
            ExchangeSupport.TryRemoveItem(url);
        }
        if (!BrowserPagePolicy.ValidAccountName(seed.Login) || !BrowserPagePolicy.ValidSteamID(seed.SteamID) ||
            SwiftBase64.Decode(seed.SharedSecret) is not { Length: > 0 })
        {
            throw new InvalidDataException("The test seed is not valid.");
        }
        var account = new Account
        {
            DisplayName = "Browser test",
            Login = seed.Login,
            Password = seed.Password,
            SteamID = seed.SteamID,
            GuardSecrets = new GuardSecrets { SharedSecret = seed.SharedSecret, IdentitySecret = "" },
        };
        if (seed.Fields is { } fields)
        {
            if (fields.Count > 100 || !fields.All(field => field.Label.CharacterCount() <= 200 && field.Value.CharacterCount() <= 1000))
            {
                throw new InvalidDataException("The test seed is not valid.");
            }
            account = account with { Fields = fields };
        }
        return account with { SteamDetailsOptions = new SteamDetailsOptions { Enabled = true } };
    }

    /// <summary>Generated placeholder accounts spread over the default groups, for checking the grouped sidebar.</summary>
    private static ValueList<Account> DemoSectionAccounts(ValueList<Group> groups)
    {
        (int? Group, int Count)[] layout = [(0, 5), (1, 3), (2, 2), (null, 2)];
        var accounts = new List<Account>();
        foreach (var (group, count) in layout)
        {
            for (var i = 0; i < count; i++)
            {
                var n = accounts.Count + 1;
                var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(20));
                accounts.Add(new Account
                {
                    DisplayName = string.Create(CultureInfo.InvariantCulture, $"Account {n:00}"),
                    Login = string.Create(CultureInfo.InvariantCulture, $"demo{n:00}"),
                    SteamID = (76561198000000100L + n).ToString(CultureInfo.InvariantCulture),
                    GuardSecrets = new GuardSecrets { SharedSecret = secret, IdentitySecret = "" },
                    GroupID = group is { } g && g < groups.Count ? groups[g].Id : null,
                    CreatedAt = DateTimeOffset.UtcNow.AddSeconds(-n * 86_400.0),
                });
            }
        }
        return accounts.ToValueList();
    }
#endif
}
