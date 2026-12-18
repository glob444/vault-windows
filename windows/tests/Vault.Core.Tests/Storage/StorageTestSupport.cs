using Vault.Core;

namespace Vault.Core.Tests;

/// <summary>What the Swift storage tests do with <c>Data</c> and <c>FileManager</c>, for the tests in this folder.</summary>
internal static class StorageTestSupport
{
    /// <summary>ERROR_IO_DEVICE: the Windows counterpart of the <c>POSIXError(.EIO)</c> the Swift tests inject.</summary>
    public const int ErrorIoDevice = 1117;

    /// <summary><c>POSIXError(.EIO)</c>.</summary>
    public static PlatformException IoError(string operation = "Injected") => new(operation, ErrorIoDevice);

    /// <summary>
    /// <c>Data(contentsOf:)</c>. Opened the way Vault opens its files, so that a test reader never
    /// blocks the writer under test (File.ReadAllBytes would).
    /// </summary>
    public static byte[] Read(string path) => VaultStore.ReadFile(path);

    /// <summary><c>data.write(to:)</c>.</summary>
    public static void Write(string path, ReadOnlySpan<byte> bytes) => File.WriteAllBytes(path, bytes.ToArray());

    /// <summary><c>FileManager.default.contentsOfDirectory(atPath:)</c>: the names in a folder.</summary>
    public static List<string> Names(string directory) =>
        [.. Directory.EnumerateFileSystemEntries(directory).Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal)];

    /// <summary>The Swift tests' <c>assertNoTemporaryFiles</c>: nothing in the folder is a staged or a rollback file.</summary>
    public static void AssertNoTemporaryFiles(string root) =>
        Assert.DoesNotContain(Names(root), name => name.EndsWith(".tmp", StringComparison.Ordinal) || name.EndsWith(".rollback", StringComparison.Ordinal));

    /// <summary>The same for a whole tree (a store with its backups and attachments).</summary>
    public static void AssertNoTemporaryFilesAnywhere(string root) =>
        Assert.DoesNotContain(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories),
            path => path.EndsWith(".tmp", StringComparison.Ordinal) || path.EndsWith(".rollback", StringComparison.Ordinal));

    /// <summary>
    /// The Windows replacement for <c>posixPermissions == 0o600</c> (file) and <c>0o700</c> (folder):
    /// the user owns it, and the access list names the user and nobody else.
    /// </summary>
    public static bool IsPrivate(string path) => PlatformFiles.IsOwnedByCurrentUser(path) && PlatformFiles.IsRestrictedToCurrentUser(path);

    /// <summary>True when <paramref name="needle"/> occurs in <paramref name="haystack"/> (<c>data.range(of:) != nil</c>).</summary>
    public static bool Contains(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle) => haystack.IndexOf(needle) >= 0;

    public static Account Fixture(string notes) => new() { DisplayName = "Fixture", Login = "fixture", Notes = notes };

    public static VaultDocument Document(string notes) => new() { Accounts = [Fixture(notes)] };
}
