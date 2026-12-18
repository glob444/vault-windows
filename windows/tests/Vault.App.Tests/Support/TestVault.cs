using System.IO;
using Vault.App.Platform;
using Vault.Core;

namespace Vault.App.Tests.Support;

/// <summary>A folder under the system's temporary folder that is deleted on Dispose (Vault.Core.Tests has the same class).</summary>
public sealed class TempDirectory : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vault-app-test-" + Guid.NewGuid().ToString("N"));

    public TempDirectory() => Directory.CreateDirectory(Path);

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>
/// An isolated <see cref="VaultModel"/> for a test, set up as the Swift tests do it: a new temporary folder
/// as the store, a new random key, <c>&lt;folder&gt;\inbox</c> as the accounts folder, a clipboard in memory.
/// It never touches <c>%LOCALAPPDATA%\Vault</c>, the Credential Manager, the registry, the real clipboard
/// or the network. Create it on the UI thread (inside <see cref="AppTest.Run(Action)"/>) and dispose it there.
/// </summary>
/// <example>
/// <code>
/// AppTest.Run(() =>
/// {
///     using var vault = new TestVault(new VaultDocument { Accounts = [TestVault.Account("Main")] });
///     vault.Model.SearchText = "ma";
///     Assert.Single(vault.Model.FilteredAccounts);
/// });
/// </code>
/// </example>
public sealed class TestVault : IDisposable
{
    private readonly TempDirectory root = new();

    /// <param name="document">The vault's content; an empty vault when null. Ignored when <paramref name="locked"/>.</param>
    /// <param name="locked">True for a model without key and document (Swift: <c>key: nil, document: nil</c>).</param>
    public TestVault(VaultDocument? document = null, bool locked = false, HistoryDocument? history = null,
        VaultPreferences? preferences = null, Func<string, Task<bool>>? authenticate = null,
        VaultRecoveryKeys? recoveryKeys = null, Action? recoveryPreflight = null)
    {
        StaTest.Dispatcher.VerifyAccess();
        Store = new VaultStore(root.Path);
        AccountsDirectory = System.IO.Path.Combine(root.Path, "inbox");
        Pasteboard = new MemoryPasteboard();
        // The model owns the key and erases it when it is disposed.
        Model = new VaultModel(Store, locked ? null : SymmetricKey.Generate(), locked ? null : document ?? new VaultDocument(),
            AccountsDirectory, history, preferences, authenticate, recoveryKeys, recoveryPreflight, Pasteboard);
    }

    /// <summary>The temporary folder: the store's folder.</summary>
    public string Root => root.Path;

    public VaultStore Store { get; }

    public string AccountsDirectory { get; }

    /// <summary>The model's clipboard (<c>NSPasteboard</c> of the test).</summary>
    public MemoryPasteboard Pasteboard { get; }

    public VaultModel Model { get; }

    /// <summary>An account for a test. With <paramref name="guard"/> it has Steam Guard secrets (twenty bytes of 1, as the Swift fixtures).</summary>
    public static Account Account(string displayName = "Fixture", string? login = null, bool guard = false, Guid? groupID = null) => new()
    {
        DisplayName = displayName,
        Login = login ?? displayName.ToLowerInvariant().Replace(' ', '_'),
        GroupID = groupID,
        GuardSecrets = guard ? GuardSecrets() : null,
    };

    /// <summary>Steam Guard secrets for a test: both are twenty bytes of <paramref name="fill"/>, base64.</summary>
    public static GuardSecrets GuardSecrets(byte fill = 1)
    {
        var secret = Convert.ToBase64String(Enumerable.Repeat(fill, 20).ToArray());
        return new GuardSecrets { SharedSecret = secret, IdentitySecret = secret };
    }

    public void Dispose()
    {
        try { Model.Dispose(); }
        finally { root.Dispose(); }
    }
}
