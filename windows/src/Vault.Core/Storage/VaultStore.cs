using System.Globalization;
using System.Security.Cryptography;

namespace Vault.Core;

// Port of Sources/VaultCore/VaultStore.swift.

/// <summary>Port of Swift's <c>enum VaultStoreError: Error, LocalizedError, Equatable</c>.</summary>
public sealed class VaultStoreError : Exception, IEquatable<VaultStoreError>
{
    public enum Case { BadMagic, TooShort, AuthenticationFailed, UnsupportedVersion, WriteVerificationFailed, WriteRecoveryFailed }

    public Case Kind { get; }
    /// <summary>The payload of <c>.unsupportedVersion(version)</c>; 0 otherwise.</summary>
    public byte Version { get; }

    private VaultStoreError(Case kind, byte version = 0) { Kind = kind; Version = version; }

    public static VaultStoreError BadMagic => new(Case.BadMagic);
    public static VaultStoreError TooShort => new(Case.TooShort);
    public static VaultStoreError AuthenticationFailed => new(Case.AuthenticationFailed);
    public static VaultStoreError UnsupportedVersion(byte version) => new(Case.UnsupportedVersion, version);
    public static VaultStoreError WriteVerificationFailed => new(Case.WriteVerificationFailed);
    public static VaultStoreError WriteRecoveryFailed => new(Case.WriteRecoveryFailed);

    /// <summary>Swift's <c>errorDescription</c>.</summary>
    public override string Message => Kind switch
    {
        Case.BadMagic => "This is not a Vault file.",
        Case.TooShort => "The Vault file is truncated.",
        Case.AuthenticationFailed => "The Vault file could not be decrypted. Wrong key or the file was altered.",
        Case.UnsupportedVersion => string.Create(CultureInfo.InvariantCulture, $"Vault file version {Version} is not supported."),
        Case.WriteVerificationFailed => "Vault could not verify the encrypted file after writing it. The save was not accepted.",
        _ => "Vault could not complete the save or confirm restoration of the previous file. Stop editing and preserve the Vault folder, including hidden recovery files, before restoring a backup.",
    };

    public bool Equals(VaultStoreError? other) => other is not null && other.Kind == Kind && other.Version == Version;
    public override bool Equals(object? obj) => Equals(obj as VaultStoreError);
    public override int GetHashCode() => HashCode.Combine(Kind, Version);
    public static bool operator ==(VaultStoreError? left, VaultStoreError? right) => left is null ? right is null : left.Equals(right);
    public static bool operator !=(VaultStoreError? left, VaultStoreError? right) => !(left == right);
}

/// <summary>
/// Encrypted on-disk store. One document file plus one blob per attachment,
/// all sealed with ChaCha20-Poly1305 under the same 256-bit key.
/// <para>
/// File layout: "VLT" + version byte (1) + 12-byte nonce + ciphertext + 16-byte tag.
/// Writes go to a temp file then rename, so a crash never leaves a half-written vault.
/// </para>
/// </summary>
/// <remarks>
/// Besides <see cref="VaultStoreError"/>, the methods throw what the file system reports:
/// <see cref="PlatformException"/> from the atomic writer, and <see cref="IOException"/> or
/// <see cref="UnauthorizedAccessException"/> from reading, listing and creating folders (Swift
/// throws <c>POSIXError</c> and <c>CocoaError</c> in the same places). A document that decrypts
/// but does not decode throws <see cref="System.Text.Json.JsonException"/>.
/// </remarks>
public sealed partial class VaultStore
{
    public static ReadOnlySpan<byte> Magic => "VLT"u8;
    public const byte FormatVersion = 1;

    public string Directory { get; }
    /// <summary>Swift's <c>var fileWriter</c>. Each store has its own, so a test changes one store only.</summary>
    internal AtomicFileWriter FileWriter { get; set; } = new();
    public string DocumentURL => Path.Combine(Directory, "vault.bin");
    public string HistoryURL => Path.Combine(Directory, "history.bin");
    public string AttachmentsDirectory => Path.Combine(Directory, "attachments");
    public string BackupsDirectory => Path.Combine(Directory, "backups");

    public VaultStore(string directory)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        Directory = directory;
    }

    /// <summary>Default location: %LOCALAPPDATA%\Vault (on the Mac, ~/Library/Application Support/Vault).</summary>
    public static VaultStore DefaultLocation()
    {
        var @base = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        // An account without a profile has no such folder; never fall back to a path relative to the current folder.
        if (@base.Length == 0) throw new DirectoryNotFoundException("This Windows account has no local application data folder.");
        return new VaultStore(Path.Combine(@base, "Vault"));
    }

    public bool Exists => FileExists(DocumentURL);

    // MARK: Sealing

    public static byte[] Seal(ReadOnlySpan<byte> plaintext, SymmetricKey key) => Seal(plaintext, key, nonce: default);

    /// <summary>
    /// <see cref="Seal(ReadOnlySpan{byte}, SymmetricKey)"/> with a chosen nonce, for test vectors only.
    /// A nonce must never be used twice with one key; production code always takes the random one.
    /// </summary>
    internal static byte[] Seal(ReadOnlySpan<byte> plaintext, SymmetricKey key, ReadOnlySpan<byte> nonce)
    {
        var box = ChaChaPoly.Seal(plaintext, key, nonce: nonce);
        var output = new byte[Magic.Length + 1 + box.Length];
        Magic.CopyTo(output);
        output[Magic.Length] = FormatVersion;
        box.CopyTo(output.AsSpan(Magic.Length + 1)); // nonce (12) + ciphertext + tag (16)
        return output;
    }

    public static byte[] Open(ReadOnlySpan<byte> blob, SymmetricKey key)
    {
        if (blob.Length < Magic.Length + 1 + 12 + 16) throw VaultStoreError.TooShort;
        if (!blob[..Magic.Length].SequenceEqual(Magic)) throw VaultStoreError.BadMagic;
        var version = blob[Magic.Length];
        if (version != FormatVersion) throw VaultStoreError.UnsupportedVersion(version);
        var body = blob[(Magic.Length + 1)..];
        try
        {
            return ChaChaPoly.Open(body, key);
        }
        catch (CryptographicException)
        {
            // Swift's catch-all around SealedBox(combined:) and ChaChaPoly.open: a wrong key, a key of
            // the wrong size, and altered bytes are all the same answer.
            throw VaultStoreError.AuthenticationFailed;
        }
    }

    // MARK: Document

    public VaultDocument Load(SymmetricKey key)
    {
        var blob = ReadFile(DocumentURL);
        return Decode<VaultDocument>(Open(blob, key));
    }

    public void Save(VaultDocument document, SymmetricKey key)
    {
        var sealedBytes = SealJson(document, key);
        IReadOnlyList<string> obsolete = Exists ? BackUp(DocumentURL, keeping: 10) : [];
        WriteAtomically(sealedBytes, DocumentURL);
        // Retention is maintenance after a successful commit. Failed saves
        // must not rotate out prior versions, nor turn a good save into failure.
        foreach (var old in obsolete) TryRemoveItem(old);
    }

    public HistoryDocument LoadHistory(SymmetricKey key)
    {
        if (!FileExists(HistoryURL)) return new HistoryDocument();
        return Decode<HistoryDocument>(Open(ReadFile(HistoryURL), key));
    }

    public void SaveHistory(HistoryDocument history, SymmetricKey key)
    {
        var sealedBytes = SealJson(history, key);
        IReadOnlyList<string> obsolete = FileExists(HistoryURL) ? BackUp(HistoryURL, keeping: 3) : [];
        WriteAtomically(sealedBytes, HistoryURL);
        foreach (var old in obsolete) TryRemoveItem(old);
    }

    /// <summary>
    /// Copy encrypted bytes before replacement. Any backup failure leaves the
    /// current vault intact. Monotonic timestamps also handle rapid saves and
    /// a system clock that has moved backwards.
    /// </summary>
    /// <returns>The backups that are now beyond the newest <paramref name="keeping"/>, for the caller to remove after its own write.</returns>
    internal IReadOnlyList<string> BackUp(string source, int keeping)
    {
        var prefix = Path.GetFileNameWithoutExtension(source) + "-";
        AtomicFileWriter.CreateDirectory(BackupsDirectory);
        var backups = System.IO.Directory.EnumerateFileSystemEntries(BackupsDirectory)
            .Where(url =>
            {
                // A backup is <prefix><stamp>.bin, a plain file and not a link. Nothing else is counted or pruned.
                if (BackupDate(Path.GetFileName(url), prefix) is null) return false;
                try { return PlatformFiles.GetKind(url) == PathKind.File; }
                catch (PlatformException) { return false; }
            })
            .OrderByDescending(url => Path.GetFileName(url), StringComparer.Ordinal)
            .ToList();
        var latest = backups.Count > 0 ? BackupDate(Path.GetFileName(backups[0]), prefix) ?? SwiftDate.DistantPast : SwiftDate.DistantPast;
        // Leave two milliseconds to avoid rounding back to the previous name.
        // (Swift: latest.addingTimeInterval(0.002); in ticks here, so that the sum is exact.)
        const long twoMilliseconds = 2 * TimeSpan.TicksPerMillisecond;
        // .NET's calendar ends with the year 9999; a backup named for its last instant leaves no later name.
        if (latest.UtcTicks > DateTimeOffset.MaxValue.UtcTicks - twoMilliseconds) throw new IOException("A backup is dated at the end of the calendar.");
        var now = DateTimeOffset.UtcNow;
        var next = latest.AddTicks(twoMilliseconds);
        var date = now > next ? now : next;
        var backup = Path.Combine(BackupsDirectory, $"{prefix}{BackupStamp(date)}.bin");
        WriteAtomically(ReadFile(source), backup);
        return [.. backups.Skip(keeping - 1)];
    }

    // MARK: Backup names (Windows)

    // Swift names a backup <prefix><ISO 8601 time with milliseconds>.bin, for example
    // "vault-2026-12-17T09:30:15.123Z.bin". Windows does not allow ":" in a file name, so here the
    // colons are hyphens, the same substitution VaultRecovery.swift makes for its folder names:
    //
    //     vault-2026-12-17T09-30-15.123Z.bin        yyyy-MM-ddTHH-mm-ss.fffZ, always UTC, always 24 characters
    //
    // The text has a fixed width, so names sort in time order, as in Swift. Only a name whose stamp
    // is exactly what BackupStamp writes for some time is a backup; anything else in the folder
    // ("vault-manual.bin", a Mac-style name, a copy with " (2)" in it) is left alone.
    private const string BackupStampFormat = "yyyy-MM-dd'T'HH-mm-ss.fff'Z'";

    /// <summary>The time part of a backup's file name. Milliseconds, rounded down, UTC.</summary>
    internal static string BackupStamp(DateTimeOffset date)
    {
        var utc = date.UtcTicks;
        return new DateTimeOffset(utc - (utc % TimeSpan.TicksPerMillisecond), TimeSpan.Zero).ToString(BackupStampFormat, CultureInfo.InvariantCulture);
    }

    /// <summary>Reads back what <see cref="BackupStamp"/> wrote. Null for any other text.</summary>
    internal static DateTimeOffset? ParseBackupStamp(string stamp)
    {
        if (stamp.Length != 24) return null;
        foreach (var c in stamp)
        {
            if (!(char.IsAsciiDigit(c) || c is '-' or 'T' or '.' or 'Z')) return null;
        }
        if (!DateTimeOffset.TryParseExact(stamp, BackupStampFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date))
        {
            return null;
        }
        return string.Equals(BackupStamp(date), stamp, StringComparison.Ordinal) ? date : null;
    }

    /// <summary>The time in a backup's file name <c>&lt;prefix&gt;&lt;stamp&gt;.bin</c>, or null when the name is not a backup's.</summary>
    internal static DateTimeOffset? BackupDate(string name, string prefix)
    {
        const string extension = ".bin";
        if (!name.StartsWith(prefix, StringComparison.Ordinal) || !name.EndsWith(extension, StringComparison.Ordinal)
            || name.Length < prefix.Length + extension.Length)
        {
            return null;
        }
        return ParseBackupStamp(name[prefix.Length..^extension.Length]);
    }

    // MARK: Attachments

    public void SaveAttachment(ReadOnlySpan<byte> data, Guid id, SymmetricKey key) =>
        WriteAtomically(Seal(data, key), AttachmentURL(id));

    public byte[] LoadAttachment(Guid id, SymmetricKey key) =>
        Open(ReadFile(AttachmentURL(id)), key);

    public void DeleteAttachment(Guid id)
    {
        var url = AttachmentURL(id);
        if (FileExists(url)) AtomicFileWriter.RemoveItem(url);
    }

    private string AttachmentURL(Guid id) => Path.Combine(AttachmentsDirectory, id.UuidString() + ".bin");

    // MARK: Files

    internal void WriteAtomically(ReadOnlySpan<byte> data, string url) => FileWriter.Write(data, url);

    /// <summary>
    /// <c>JSONEncoder</c> with <c>.iso8601</c> dates and <c>.sortedKeys</c>, then <see cref="Seal(ReadOnlySpan{byte}, SymmetricKey)"/>.
    /// The plaintext buffer is erased once it is sealed.
    /// </summary>
    private static byte[] SealJson<T>(T value, SymmetricKey key)
    {
        var plain = VaultJson.Encode(value, JsonDateStrategy.Iso8601, sortedKeys: true);
        try { return Seal(plain, key); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    /// <summary><c>JSONDecoder</c> with <c>.iso8601</c> dates. The plaintext buffer is erased once it is decoded.</summary>
    private static T Decode<T>(byte[] plain)
    {
        try { return VaultJson.Decode<T>(plain, JsonDateStrategy.Iso8601); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    /// <summary>
    /// <c>Data(contentsOf:)</c>. The file is opened so that it can be renamed over and deleted
    /// while it is being read; an ordinary .NET read would make a save in another thread or
    /// process fail (Platform/README.md, "Rename and open files").
    /// </summary>
    internal static byte[] ReadFile(string url)
    {
        using var stream = new FileStream(url, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1, FileOptions.SequentialScan);
        var length = stream.Length;
        if (length > Array.MaxLength) throw new IOException("The file is too large.");
        var bytes = GC.AllocateUninitializedArray<byte>((int)length);
        var read = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        // Vault's files are replaced, never changed in place, so the length holds. Be exact all the same.
        if (read < bytes.Length) return bytes[..read];
        if (stream.ReadByte() < 0) return bytes;
        using var rest = new MemoryStream();
        rest.Write(bytes);
        stream.Position = bytes.Length;
        stream.CopyTo(rest);
        return rest.ToArray();
    }

    /// <summary>
    /// <c>FileManager.default.fileExists(atPath:)</c>: true for a file or a folder, links followed
    /// (a link whose target is missing does not exist), false when it cannot be determined.
    /// </summary>
    internal static bool FileExists(string url)
    {
        try
        {
            switch (PlatformFiles.GetKind(url))
            {
                case PathKind.Missing: return false;
                case PathKind.ReparsePoint:
                    _ = PlatformFiles.ResolveFinalPath(url);
                    return true;
                default: return true;
            }
        }
        catch (PlatformException)
        {
            return false;
        }
    }

    /// <summary><c>try? FileManager.default.removeItem(at:)</c> for a backup that rotated out.</summary>
    private static void TryRemoveItem(string url)
    {
        try
        {
            AtomicFileWriter.RemoveItem(url, retry: false);
        }
        catch (Exception error) when (error is PlatformException or IOException or UnauthorizedAccessException)
        {
            // Left for the next save: it is beyond the newest ones again then, and removed.
        }
    }
}
