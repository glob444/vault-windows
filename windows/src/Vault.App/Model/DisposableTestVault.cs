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
    public static VaultModel ForApplication() => throw new NotImplementedException();

#if DEBUG
    private static VaultModel PersistentTestVault() => throw new NotImplementedException();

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

    private static VaultModel DisposableTestVault() => throw new NotImplementedException();

    /// <summary>Generated placeholder accounts spread over the default groups, for checking the grouped sidebar.</summary>
    private static ValueList<Account> DemoSectionAccounts(ValueList<Group> groups) => throw new NotImplementedException();
#endif
}
