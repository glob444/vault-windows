using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Vault.Core;

// Port of Sources/VaultCore/Exporter.swift.

/// <summary>
/// What an exported account looks like outside the vault: everything a person
/// (or another authenticator) needs to take the account elsewhere.
/// </summary>
public sealed record ExportedAccount
{
    [JsonPropertyName("displayName")] public required string DisplayName { get; init; }
    [JsonPropertyName("login")] public required string Login { get; init; }
    [JsonPropertyName("password")] public required string Password { get; init; }
    [JsonPropertyName("steamID")] public string? SteamID { get; init; }
    [JsonPropertyName("group")] public string? Group { get; init; }
    [JsonPropertyName("archived")] public required bool Archived { get; init; }
    [JsonPropertyName("fields")] public required ValueList<Field> Fields { get; init; }
    [JsonPropertyName("notes")] public required string Notes { get; init; }
    [JsonPropertyName("maFileJSON")] public string? MaFileJSON { get; init; }
    [JsonPropertyName("attachments")] public required ValueList<ExportedAttachment> Attachments { get; init; }

    /// <summary>Never prints the password or secrets (a record's generated <c>ToString</c> would).</summary>
    public override string ToString() => "<ExportedAccount: redacted>";
}

public sealed record ExportedAttachment
{
    [JsonPropertyName("filename")] public required string Filename { get; init; }
    [JsonPropertyName("label")] public required string Label { get; init; }
    [JsonPropertyName("base64")] public required string Base64 { get; init; }

    /// <summary>Never prints the contents.</summary>
    public override string ToString() => "<ExportedAttachment: redacted>";
}

public sealed record ExportBundle
{
    [JsonPropertyName("format")] public string Format { get; init; } = "vault-export";
    /// <summary>Swift <c>Int</c> (64-bit).</summary>
    [JsonPropertyName("version")] public long Version { get; init; } = 1;
    [JsonPropertyName("exportedAt")] public required DateTimeOffset ExportedAt { get; init; }
    [JsonPropertyName("accounts")] public required ValueList<ExportedAccount> Accounts { get; init; }

    /// <summary>Never prints the accounts.</summary>
    public override string ToString() => "<ExportBundle: redacted>";
}

/// <summary>Swift's <c>enum ExportFormat { case quickInfo(fields:), readableFolder, encryptedArchive(passphrase:) }</c>.</summary>
public abstract record ExportFormat
{
    private ExportFormat() { }

    public sealed record QuickInfo(ValueSet<QuickExportField> Fields) : ExportFormat;

    /// <summary>A dated folder with one sub-folder per account: account.json, &lt;login&gt;.maFile, attachments/.</summary>
    public sealed record ReadableFolder : ExportFormat;

    /// <summary>One <c>.vaultexport</c> file sealed with a key derived from the passphrase.</summary>
    public sealed record EncryptedArchive(string Passphrase) : ExportFormat
    {
        /// <summary>Never prints the passphrase (a record's generated <c>ToString</c> would).</summary>
        public override string ToString() => "<EncryptedArchive: redacted>";
    }
}

/// <summary>Port of Swift's <c>enum ExportError: Error, LocalizedError, Equatable</c>.</summary>
public sealed class ExportError : Exception, IEquatable<ExportError>
{
    public enum Case { EmptyPassphrase, NothingToExport, NoFieldsSelected, NothingToCopy, BadArchive, WrongPassphrase }

    public Case Kind { get; }

    private ExportError(Case kind) { Kind = kind; }

    public static ExportError EmptyPassphrase => new(Case.EmptyPassphrase);
    public static ExportError NothingToExport => new(Case.NothingToExport);
    public static ExportError NoFieldsSelected => new(Case.NoFieldsSelected);
    public static ExportError NothingToCopy => new(Case.NothingToCopy);
    public static ExportError BadArchive => new(Case.BadArchive);
    public static ExportError WrongPassphrase => new(Case.WrongPassphrase);

    /// <summary>Swift's <c>errorDescription</c>.</summary>
    public override string Message => Kind switch
    {
        Case.EmptyPassphrase => "Choose a passphrase for the encrypted archive.",
        Case.NothingToExport => "No accounts selected.",
        Case.NoFieldsSelected => "Select at least one item to export.",
        Case.NothingToCopy => "No saved values in the selected items.",
        Case.BadArchive => "This is not a Vault export archive.",
        _ => "Wrong passphrase, or the archive was altered.",
    };

    public bool Equals(ExportError? other) => other is not null && other.Kind == Kind;
    public override bool Equals(object? obj) => Equals(obj as ExportError);
    public override int GetHashCode() => (int)Kind;
    public static bool operator ==(ExportError? left, ExportError? right) => left is null ? right is null : left.Equals(right);
    public static bool operator !=(ExportError? left, ExportError? right) => !(left == right);
}

/// <remarks>
/// The exporter uses the key it is given and never disposes it: the key belongs to the caller
/// (the unlocked vault), as a Swift <c>SymmetricKey</c> value would.
/// <para>
/// Besides <see cref="ExportError"/>, the methods throw what the store and the file system
/// report: <see cref="VaultStoreError"/>, <see cref="PlatformException"/>, <see cref="IOException"/>
/// and <see cref="UnauthorizedAccessException"/> (Swift throws <c>POSIXError</c> and
/// <c>CocoaError</c> in the same places).
/// </para>
/// </remarks>
public sealed partial class Exporter
{
    public static ReadOnlySpan<byte> ArchiveMagic => "VLTX"u8;
    public const byte ArchiveVersion = 1;
    public const uint Pbkdf2Iterations = 600_000;

    private const int SaltLength = 16;

    internal VaultStore Store { get; }
    internal SymmetricKey Key { get; }

    public Exporter(VaultStore store, SymmetricKey key)
    {
        Store = store;
        Key = key;
    }

    // MARK: Building the bundle

    public ExportBundle Bundle(VaultDocument document, IReadOnlyList<Account> accounts, bool includeAttachments, DateTimeOffset? now = null)
    {
        if (accounts.Count == 0) throw ExportError.NothingToExport;
        // Dictionary(uniqueKeysWithValues:) stops the program when two groups share an id; here that is an ArgumentException.
        var groupNames = document.Groups.ToDictionary(group => group.Id, group => group.Name);
        var output = new List<ExportedAccount>(accounts.Count);
        foreach (var a in accounts)
        {
            var atts = new List<ExportedAttachment>();
            if (includeAttachments)
            {
                foreach (var att in a.Attachments)
                {
                    var data = Store.LoadAttachment(att.Id, Key);
                    atts.Add(new ExportedAttachment { Filename = att.Filename, Label = att.Label, Base64 = Convert.ToBase64String(data) });
                }
            }
            output.Add(new ExportedAccount
            {
                DisplayName = a.DisplayName, Login = a.Login, Password = a.Password, SteamID = a.SteamID,
                Group = a.GroupID is { } groupID && groupNames.TryGetValue(groupID, out var groupName) ? groupName : null,
                Archived = a.Archived, Fields = a.Fields, Notes = a.Notes,
                MaFileJSON = a.GuardSecrets is { } secrets ? MaFileJSON(a, secrets) : null, Attachments = atts.ToValueList(),
            });
        }
        return new ExportBundle { ExportedAt = now ?? DateTimeOffset.UtcNow, Accounts = output.ToValueList() };
    }

    /// <summary>The stored maFile verbatim when we have it; otherwise the minimum SDA needs.</summary>
    internal static string? MaFileJSON(Account account, GuardSecrets secrets)
    {
        if (secrets.MaFileJSON is { Length: > 0 } raw) return raw;
        var dict = new JsonObject
        {
            ["account_name"] = account.Login,
            ["shared_secret"] = secrets.SharedSecret,
            ["identity_secret"] = secrets.IdentitySecret,
            ["fully_enrolled"] = true,
        };
        if (secrets.RevocationCode is { } r) dict["revocation_code"] = r;
        if (secrets.DeviceID is { } d) dict["device_id"] = d;
        if (account.SteamID is { } s) dict["Session"] = new JsonObject { ["SteamID"] = s };
        // JSONSerialization with [.prettyPrinted, .sortedKeys]. The Objective-C serializer orders keys
        // without regard to case ("Session" between "revocation_code" and "shared_secret"), which is
        // the kernel's LegacyFoundation order. Readers (SDA, MaFile.Parse) do not depend on the order.
        return VaultJson.SerializeToString(dict, sortedKeys: true, prettyPrinted: true, keyOrder: JsonKeyOrder.LegacyFoundation);
    }

    // MARK: Writing

    /// <summary>Writes the export under <paramref name="destination"/> and returns the folder or file created.</summary>
    public string Export(VaultDocument document, IReadOnlyList<Account> accounts, string destination, ExportFormat format,
                         bool includeAttachments, DateTimeOffset? now = null)
    {
        var date = now ?? DateTimeOffset.UtcNow;
        if (format is ExportFormat.QuickInfo quick)
        {
            return WriteQuickInfo(accounts, quick.Fields, destination, date);
        }
        var bundle = Bundle(document, accounts, includeAttachments, date);
        var stamp = DateStamp(date);
        switch (format)
        {
            case ExportFormat.ReadableFolder:
                var folder = UniqueURL(Path.Combine(destination, $"Vault Export {stamp}"));
                WriteReadableFolder(bundle, folder);
                return folder;
            case ExportFormat.EncryptedArchive archive:
                if (archive.Passphrase.Length == 0) throw ExportError.EmptyPassphrase;
                var file = UniqueURL(Path.Combine(destination, $"Vault Export {stamp}.vaultexport"));
                var data = SealArchive(bundle, archive.Passphrase);
                WriteAtomically(data, file, currentUserOnly: false);
                return file;
            default:
                // Swift: preconditionFailure("Handled before building the full bundle").
                throw new ArgumentOutOfRangeException(nameof(format));
        }
    }

    internal static void WriteReadableFolder(ExportBundle bundle, string folder)
    {
        _ = Directory.CreateDirectory(folder);
        // Lines end with "\n" on both systems; the text is written as UTF-8 without a byte-order mark.
        var readme =
            $"Vault export, {SwiftDate.Iso8601(bundle.ExportedAt)}\n" +
            "One folder per account. account.json holds login, password, notes and details.\n" +
            "<login>.maFile is the Steam Guard file for Steam Desktop Authenticator.\n" +
            "This folder is NOT encrypted. Keep the drive somewhere safe.";
        WriteAtomically(Utf8.GetBytes(readme), Path.Combine(folder, "README.txt"), currentUserOnly: false);
        foreach (var acct in bundle.Accounts)
        {
            var dir = UniqueURL(Path.Combine(folder, SafeName(acct.Login)));
            _ = Directory.CreateDirectory(dir);
            var copy = acct with { MaFileJSON = null, Attachments = [] };
            // JSONEncoder with [.prettyPrinted, .sortedKeys] and .iso8601 dates.
            File.WriteAllBytes(Path.Combine(dir, "account.json"),
                VaultJson.Encode(copy, JsonDateStrategy.Iso8601, sortedKeys: true, prettyPrinted: true));
            if (acct.MaFileJSON is { } ma)
            {
                File.WriteAllBytes(Path.Combine(dir, $"{SafeName(acct.Login)}.maFile"), Utf8.GetBytes(ma));
            }
            if (!acct.Attachments.IsEmpty)
            {
                var attDir = Path.Combine(dir, "attachments");
                _ = Directory.CreateDirectory(attDir);
                foreach (var att in acct.Attachments)
                {
                    var url = UniqueURL(Path.Combine(attDir, SafeName(att.Filename)));
                    File.WriteAllBytes(url, SwiftBase64.Decode(att.Base64) ?? []);
                }
            }
        }
    }

    // MARK: Passphrase archive

    /// <summary>"VLTX" + version + 16-byte salt + iterations (UInt32 big-endian) + ChaChaPoly combined box.</summary>
    public static byte[] SealArchive(ExportBundle bundle, string passphrase, uint iterations = Pbkdf2Iterations) =>
        SealArchive(bundle, passphrase, iterations, salt: default, nonce: default);

    /// <summary>
    /// <see cref="SealArchive(ExportBundle, string, uint)"/> with a chosen salt and nonce, for test
    /// vectors only. A nonce must never be used twice with one key; production code always takes
    /// the random ones.
    /// </summary>
    internal static byte[] SealArchive(ExportBundle bundle, string passphrase, uint iterations, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> nonce)
    {
        if (!salt.IsEmpty && salt.Length != SaltLength) throw new ArgumentException("The salt of an archive is 16 bytes.", nameof(salt));
        // JSONEncoder with .iso8601 dates and no output formatting. Swift leaves the order of the keys
        // open (it changes from run to run); here it is the order of declaration. A reader on either
        // system takes any order.
        var plain = VaultJson.Encode(bundle, JsonDateStrategy.Iso8601);
        try
        {
            Span<byte> saltBytes = stackalloc byte[SaltLength];
            if (salt.IsEmpty) RandomNumberGenerator.Fill(saltBytes);
            else salt.CopyTo(saltBytes);
            using var key = DeriveKey(passphrase, saltBytes, iterations);
            var box = ChaChaPoly.Seal(plain, key, nonce: nonce);
            var output = new byte[checked(ArchiveMagic.Length + 1 + SaltLength + 4 + box.Length)];
            ArchiveMagic.CopyTo(output);
            var offset = ArchiveMagic.Length;
            output[offset] = ArchiveVersion;
            offset += 1;
            saltBytes.CopyTo(output.AsSpan(offset));
            offset += SaltLength;
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(offset), iterations);
            offset += 4;
            box.CopyTo(output.AsSpan(offset)); // nonce (12) + ciphertext + tag (16)
            return output;
        }
        finally
        {
            // The JSON holds every password and secret of the export. (Swift leaves this to the allocator.)
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public static ExportBundle OpenArchive(ReadOnlySpan<byte> data, string passphrase)
    {
        var headerLen = ArchiveMagic.Length + 1 + SaltLength + 4;
        if (!(data.Length > headerLen + 28 && data[..ArchiveMagic.Length].SequenceEqual(ArchiveMagic) && data[ArchiveMagic.Length] == ArchiveVersion))
        {
            throw ExportError.BadArchive;
        }
        var offset = ArchiveMagic.Length + 1;
        var salt = data.Slice(offset, SaltLength);
        offset += SaltLength;
        var iterations = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
        offset += 4;
        // The unauthenticated header must not request unbounded work when an
        // archive is selected in the app. Current exports use 600,000 rounds.
        if (!(iterations > 0 && iterations <= 5_000_000)) throw ExportError.BadArchive;
        using var key = DeriveKey(passphrase, salt, iterations);
        byte[] plain;
        try
        {
            plain = ChaChaPoly.Open(data[offset..], key);
        }
        catch (CryptographicException)
        {
            // Swift's catch-all around SealedBox(combined:) and ChaChaPoly.open.
            throw ExportError.WrongPassphrase;
        }
        try
        {
            return VaultJson.Decode<ExportBundle>(plain, JsonDateStrategy.Iso8601);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>
    /// PBKDF2 with HMAC-SHA-256 over the UTF-8 bytes of the passphrase exactly as typed (Swift's
    /// <c>Array(passphrase.utf8)</c>: no Unicode normalisation, no trimming), giving 32 bytes.
    /// The passphrase bytes and the derived bytes live in pinned buffers and are erased here; the
    /// caller disposes the returned key.
    /// </summary>
    internal static SymmetricKey DeriveKey(string passphrase, ReadOnlySpan<byte> salt, uint iterations)
    {
        if (passphrase.Length == 0) throw ExportError.EmptyPassphrase;
        // A string from a Windows text box could hold half of a surrogate pair, which a Swift string
        // cannot. It becomes U+FFFD (EF BF BD), which is what Swift makes of such text from NSString.
        var pass = GC.AllocateUninitializedArray<byte>(Utf8.GetByteCount(passphrase), pinned: true);
        var derived = GC.AllocateUninitializedArray<byte>(32, pinned: true);
        try
        {
            _ = Utf8.GetBytes(passphrase, pass);
            // CCKeyDerivationPBKDF refuses zero rounds (kCCParamError), and the Swift code reports
            // every failure of the derivation as a bad archive.
            if (iterations == 0) throw ExportError.BadArchive;
            Pbkdf2(pass, salt, iterations, derived);
            return new SymmetricKey(derived);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pass);
            CryptographicOperations.ZeroMemory(derived);
        }
    }

    /// <summary>
    /// <c>CCKeyDerivationPBKDF(kCCPBKDF2, ..., kCCPRFHmacAlgSHA256, rounds, out, 32)</c>. .NET counts
    /// rounds in a signed integer; the upper half of Swift's <c>UInt32</c> range (which no archive
    /// that Vault opens can ask for) is computed by <see cref="Pbkdf2Block"/>.
    /// </summary>
    private static void Pbkdf2(ReadOnlySpan<byte> password, ReadOnlySpan<byte> salt, uint iterations, Span<byte> destination)
    {
        if (iterations <= int.MaxValue)
        {
            Rfc2898DeriveBytes.Pbkdf2(password, salt, destination, (int)iterations, HashAlgorithmName.SHA256);
        }
        else
        {
            Pbkdf2Block(password, salt, iterations, destination);
        }
    }

    /// <summary>The first block of PBKDF2-HMAC-SHA-256 (RFC 8018, section 5.2), which is all a 32-byte key needs.</summary>
    internal static void Pbkdf2Block(ReadOnlySpan<byte> password, ReadOnlySpan<byte> salt, uint iterations, Span<byte> destination)
    {
        if (destination.Length != 32) throw new ArgumentException("One block of HMAC-SHA-256 is 32 bytes.", nameof(destination));
        ArgumentOutOfRangeException.ThrowIfZero(iterations);
        var block = GC.AllocateUninitializedArray<byte>(32, pinned: true);
        var sum = GC.AllocateUninitializedArray<byte>(32, pinned: true);
        try
        {
            using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, password);
            Span<byte> index = [0, 0, 0, 1];
            hmac.AppendData(salt);
            hmac.AppendData(index);
            _ = hmac.GetHashAndReset(block);
            block.CopyTo(sum, 0);
            for (uint round = 1; round < iterations; round++)
            {
                hmac.AppendData(block);
                _ = hmac.GetHashAndReset(block);
                for (var i = 0; i < sum.Length; i++) sum[i] ^= block[i];
            }
            sum.CopyTo(destination);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(block);
            CryptographicOperations.ZeroMemory(sum);
        }
    }

    // MARK: Helpers

    /// <summary><c>DateFormatter</c> with <c>en_US_POSIX</c> and "yyyy-MM-dd": the date in the PC's time zone.</summary>
    internal static string DateStamp(DateTimeOffset date) =>
        date.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>
    /// A file or folder name made from an account's login, display name or attachment name.
    /// <para>
    /// First what Swift does: each of <c>/ : \ ? % * | " &lt; &gt;</c> and each control character
    /// (<c>CharacterSet.controlCharacters</c>: Unicode categories Cc and Cf) becomes "_", and an empty
    /// name becomes "account". That already removes every character Windows forbids.
    /// </para>
    /// <para>
    /// Then what only Windows needs, so that a name can never make an export fail or land on
    /// another account's file. A name that is valid on Windows is left exactly as the Mac writes it.
    /// </para>
    /// <list type="bullet">
    /// <item>Half of a surrogate pair (which a Swift string cannot hold) becomes "_".</item>
    /// <item>Windows silently drops dots and spaces at the end of a name ("a." and "a" would be one
    /// file, and "." and ".." are the folder and its parent): each of them becomes "_".</item>
    /// <item>CON, PRN, AUX, NUL, COM0 to COM9, LPT0 to LPT9 (and their forms with a superscript
    /// digit, CONIN$ and CONOUT$), alone or before a dot, in any case, are devices, not files: such
    /// a name gets "_" in front.</item>
    /// <item>A name longer than 240 UTF-16 units is cut to 240 (keeping a short extension), which
    /// leaves room for " 999" and ".maFile" inside the 255 that Windows allows. The Mac fails for
    /// such a name.</item>
    /// </list>
    /// <para>
    /// Windows compares names without regard to case; <see cref="UniqueURL"/> asks the file system,
    /// so "Alice" and "alice" get "alice" and "Alice 2".
    /// </para>
    /// </summary>
    internal static string SafeName(string s)
    {
        var text = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                var category = CharUnicodeInfo.GetUnicodeCategory(char.ConvertToUtf32(c, s[i + 1]));
                _ = category is UnicodeCategory.Control or UnicodeCategory.Format ? text.Append('_') : text.Append(c).Append(s[i + 1]);
                i++;
            }
            else if (char.IsSurrogate(c))
            {
                _ = text.Append('_');
            }
            else if (c is '/' or ':' or '\\' or '?' or '%' or '*' or '|' or '"' or '<' or '>'
                     || CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.Format)
            {
                _ = text.Append('_');
            }
            else
            {
                _ = text.Append(c);
            }
        }
        var cleaned = text.Length == 0 ? "account" : text.ToString();

        // Windows only from here.
        if (cleaned.Length > MaximumNameLength)
        {
            var (stem, extension) = SplitPathExtension(cleaned);
            var suffix = extension.Length is > 0 and <= 16 ? "." + extension : "";
            cleaned = Truncated(suffix.Length == 0 ? cleaned : stem, MaximumNameLength - suffix.Length) + suffix;
        }
        cleaned = WithoutTrailingDotsAndSpaces(cleaned);
        var firstDot = cleaned.IndexOf('.', StringComparison.Ordinal);
        var device = (firstDot < 0 ? cleaned : cleaned[..firstDot]).TrimEnd(' ');
        if (!ReservedDeviceNames.Contains(device)) return cleaned;
        // With "_" in front the name is no device any more, whatever follows.
        return WithoutTrailingDotsAndSpaces(Truncated("_" + cleaned, MaximumNameLength));
    }

    /// <summary>The first <paramref name="length"/> UTF-16 units, or one fewer when that would cut a surrogate pair in half.</summary>
    private static string Truncated(string text, int length)
    {
        if (text.Length <= length) return text;
        return char.IsHighSurrogate(text[length - 1]) ? text[..(length - 1)] : text[..length];
    }

    private static string WithoutTrailingDotsAndSpaces(string text)
    {
        var end = text.Length;
        while (end > 0 && text[end - 1] is '.' or ' ') end--;
        return end == text.Length ? text : text[..end] + new string('_', text.Length - end);
    }

    private const int MaximumNameLength = 240;

    private static readonly HashSet<string> ReservedDeviceNames = CreateReservedDeviceNames();

    private static HashSet<string> CreateReservedDeviceNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$" };
        foreach (var port in (string[])["COM", "LPT"])
        {
            foreach (var digit in "0123456789\u00B9\u00B2\u00B3") _ = names.Add(port + digit); // and the superscript digits 1, 2, 3
        }
        return names;
    }

    /// <summary>
    /// Appends " 2", " 3"... when the path already exists. Any file, folder or link with the name
    /// counts, whatever the case of its letters.
    /// </summary>
    /// <remarks>
    /// Swift stops at " 999" and then returns the taken path, which the caller overwrites or writes
    /// into. Here the count goes on, so that no export ever lands on an existing item.
    /// </remarks>
    internal static string UniqueURL(string url)
    {
        if (!NameIsTaken(url)) return url;
        var (@base, ext) = SplitPathExtension(Path.GetFileName(url));
        var dir = Path.GetDirectoryName(url) ?? "";
        for (var n = 2; n < int.MaxValue; n++)
        {
            var name = string.Create(CultureInfo.InvariantCulture, $"{@base} {n}");
            var candidate = Path.Combine(dir, ext.Length == 0 ? name : name + "." + ext);
            if (!NameIsTaken(candidate)) return candidate;
        }
        return url;
    }

    /// <summary>
    /// <c>fm.fileExists(atPath:)</c>, except that a link whose target is missing counts as taken too
    /// (nothing is ever written through somebody's link). When Windows cannot tell, the answer is
    /// "free", as in Swift, and the write that follows reports the real error.
    /// </summary>
    private static bool NameIsTaken(string path)
    {
        try { return PlatformFiles.GetKind(path) != PathKind.Missing; }
        catch (PlatformException) { return false; }
    }

    /// <summary>
    /// <c>url.deletingPathExtension().lastPathComponent</c> and <c>url.pathExtension</c> of a name.
    /// Foundation sees no extension when the name ends with a dot, when its only dot is the first
    /// character (".profile"), or when the text after the last dot contains a space or a
    /// direction mark ("report.final draft").
    /// </summary>
    internal static (string Base, string Extension) SplitPathExtension(string name)
    {
        var lastDot = name.LastIndexOf('.');
        if (lastDot <= 0 || lastDot == name.Length - 1) return (name, "");
        var extension = name[(lastDot + 1)..];
        foreach (var c in extension)
        {
            if (c is ' ' or '/' or '\u061C' or '\u200E' or '\u200F' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069')) return (name, "");
        }
        return (name[..lastDot], extension);
    }

    // MARK: Files (Windows)

    /// <summary>UTF-8 without a byte-order mark: <c>Data(text.utf8)</c>.</summary>
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// <c>data.write(to:options: .atomic)</c>: the bytes are written to a temporary file in the same
    /// folder and flushed to the drive, then that file takes the name (replacing a file that has it).
    /// A crash leaves the temporary file or the whole file, never part of one under the final name.
    /// Unlike <see cref="AtomicFileWriter"/> this works on FAT and exFAT (USB sticks), which have no
    /// hard links.
    /// </summary>
    /// <param name="currentUserOnly">
    /// True creates the file with an access list that names the current user alone: Swift's
    /// <c>setAttributes([.posixPermissions: 0o600])</c>, but from the first moment of the file.
    /// </param>
    private static void WriteAtomically(ReadOnlySpan<byte> data, string url, bool currentUserOnly)
    {
        var staged = Path.Combine(ExchangeSupport.Parent(url), $".vault-export-{Guid.NewGuid():N}.tmp");
        var installed = false;
        try
        {
            using (var descriptor = PlatformFiles.CreateExclusive(staged, currentUserOnly))
            {
                PlatformFiles.Write(descriptor, data);
                PlatformFiles.Flush(descriptor);
            }
            ExchangeSupport.RetryWhileBusy(RenameRetryMilliseconds, () => PlatformFiles.Rename(staged, url));
            installed = true;
        }
        finally
        {
            if (!installed) ExchangeSupport.TryRemoveItem(staged);
        }
    }

    private const int RenameRetryMilliseconds = 2000;

    /// <summary>
    /// Whether an export to <paramref name="destination"/> gets the Windows form of Swift's
    /// <c>0o700</c>/<c>0o600</c> permissions (an access list that names the current user alone).
    /// <para>
    /// It does on a disk built into the PC whose file system keeps access lists (NTFS, ReFS). It
    /// does not on a USB stick or disk, a memory card or a network share: such a list would name an
    /// account that exists on this PC only, and the export could not be read on the PC the drive is
    /// carried to. On the Mac the result is the same: external volumes ignore ownership by default
    /// and FAT volumes have no permissions, so <c>0o600</c> has no effect there either.
    /// </para>
    /// </summary>
    internal static bool RestrictsAccess(string destination)
    {
        if (PlatformSystem.GetDriveKind(destination) != DriveKind.Fixed) return false;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(destination));
            if (string.IsNullOrEmpty(root)) return false;
            var format = new DriveInfo(root).DriveFormat;
            return string.Equals(format, "NTFS", StringComparison.OrdinalIgnoreCase) || string.Equals(format, "ReFS", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }
}
