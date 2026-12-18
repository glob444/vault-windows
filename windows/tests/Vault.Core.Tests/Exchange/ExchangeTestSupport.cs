using System.Text;
using Vault.Core;

namespace Vault.Core.Tests;

/// <summary>What the tests of the Exchange package share.</summary>
internal static class ExchangeTestSupport
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// <c>String(contentsOf:encoding: .utf8)</c>. Nothing is stripped or converted, so a byte-order
    /// mark or a carriage return in the file shows up in the text and fails a comparison.
    /// </summary>
    public static string Text(string path) => StrictUtf8.GetString(StorageTestSupport.Read(path));

    public static byte[] Utf8(string text) => StrictUtf8.GetBytes(text);

    public static byte[] Hex(string hex) => Convert.FromHexString(hex);

    /// <summary>Every file and folder below <paramref name="root"/>, as paths relative to it with "/" between the parts, sorted.</summary>
    public static List<string> Tree(string root) =>
        [.. Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/')).Order(StringComparer.Ordinal)];

    /// <summary>A bundle with one account, for tests that care about the container and not about its contents.</summary>
    public static ExportBundle Bundle(string login = "fixture", ValueList<ExportedAttachment>? attachments = null) => new()
    {
        ExportedAt = DateTimeOffset.FromUnixTimeSeconds(100),
        Accounts =
        [
            new ExportedAccount
            {
                DisplayName = "Fixture", Login = login, Password = "fixture-password", Archived = false,
                Fields = [], Notes = "", Attachments = attachments ?? [],
            },
        ],
    };
}

/// <summary>
/// Swift's <c>VaultRecoveryTests.Fixture</c>: a vault folder and an accounts inbox side by side,
/// with a key that lives in memory instead of the Credential Manager.
/// </summary>
internal sealed class RecoveryFixture : IDisposable
{
    private readonly TempDirectory folder = new();
    private readonly List<SymmetricKey> keys = [];

    public string Root { get; }
    public VaultStore Store => new(Path.Combine(Root, "Vault"));
    public string Inbox => Path.Combine(Root, "Accounts");
    public VaultRecovery Recovery => new(Store, Inbox);
    public SymmetricKey? Key;
    public int Creates;
    public int Deletes;

    // As in Swift, nothing exists until the first save.
    public RecoveryFixture()
    {
        Root = folder.File("vault-recovery-" + Guid.NewGuid().UuidString());
        Key = Track(SymmetricKey.Generate());
    }

    private SymmetricKey Track(SymmetricKey key)
    {
        keys.Add(key);
        return key;
    }

    // A Swift SymmetricKey is a value: what load and create return are copies of the saved key.
    // Here that has to be spelled out, because VaultRecovery erases every key it receives.
    public (SymmetricKey Key, KeyProtection Protection)? Load() =>
        Key is { } key ? (new SymmetricKey(key.Span), KeyProtection.LoginKeychain) : null;

    public (SymmetricKey Key, KeyProtection Protection) Create()
    {
        Creates += 1;
        Key = Track(SymmetricKey.Generate());
        return (new SymmetricKey(Key.Span), KeyProtection.LoginKeychain);
    }

    public void Delete()
    {
        Deletes += 1;
        Key = null;
    }

    public void Seed(bool inbox = true)
    {
        Store.Save(new VaultDocument { Accounts = [new Account { DisplayName = "Before", Login = "before", Password = "old" }] }, Key!);
        if (inbox)
        {
            _ = Directory.CreateDirectory(Inbox);
            StorageTestSupport.Write(Path.Combine(Inbox, "pending.txt"), "pending inbox bytes"u8);
        }
    }

    public ArchiveRestore Archive() => new(new ExportBundle
    {
        ExportedAt = DateTimeOffset.UtcNow,
        Accounts =
        [
            new ExportedAccount
            {
                DisplayName = "Restored", Login = "restored", Password = "recovered", SteamID = null, Group = "Group",
                Archived = false, Fields = [], Notes = "restored notes", MaFileJSON = null,
                Attachments = [new ExportedAttachment { Filename = "proof.txt", Label = "Proof", Base64 = Convert.ToBase64String("proof"u8) }],
            },
        ],
    });

    public VaultRecovery.Result Restore() => Recovery.Restore(Archive(), Load, Create);

    public VaultRecovery.Result Reset() => Recovery.Reset(Load, Create, Delete);

    public void Dispose()
    {
        foreach (var key in keys) key.Dispose();
        folder.Dispose();
    }
}
