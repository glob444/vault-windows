using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vault.Core;

// Port of Sources/VaultCore/SDAImport.swift. CommonCrypto becomes System.Security.Cryptography with the
// same parameters: PBKDF2-HMAC-SHA1 (Rfc2898DeriveBytes.Pbkdf2) and AES-256-CBC with PKCS7 padding.
//
// Windows SDA (Jessecar96's, which the mac port copies) writes manifest.json and the maFiles as UTF-8
// without a byte-order mark, but users edit them in Notepad or rewrite them with PowerShell. manifest.json
// goes through VaultJson, which accepts a mark, UTF-16 (with or without a mark), UTF-32 and CRLF line
// breaks, as Foundation does. The maFiles go through AccountImporter.Utf8WithoutByteOrderMark: a
// deliberate Windows difference from the Swift original, explained at the top of AccountImporter.cs, so
// that a marked or UTF-16 maFile, plain or encrypted, reads like the same file in plain UTF-8. File names are looked up as the manifest spells them; Windows file names are
// case-insensitive, as on a default macOS volume.

/// <summary>
/// Reads a Steam Desktop Authenticator maFiles folder (the SDA mac port and
/// upstream SDA share the layout): <c>manifest.json</c> next to one <c>*.maFile</c> per
/// account. When the store is encrypted every maFile is base64 AES-256-CBC
/// ciphertext, keyed by PBKDF2-HMAC-SHA1 over the user's passkey with a
/// per-entry salt and IV recorded in the manifest.
/// </summary>
public sealed record SDAManifest
{
    /// <summary>Swift's hand-written <c>init(from:)</c> and <c>encode(to:)</c> live in <see cref="SDAManifestEntryConverter"/>.</summary>
    [JsonConverter(typeof(SDAManifestEntryConverter))]
    public sealed record Entry
    {
        [JsonPropertyName("filename")] public required string Filename { get; init; }
        [JsonPropertyName("steamid")] public string? SteamID { get; init; }
        [JsonPropertyName("encryption_iv")] public string? EncryptionIV { get; init; }
        [JsonPropertyName("encryption_salt")] public string? EncryptionSalt { get; init; }

        public Entry() { }

        [SetsRequiredMembers]
        public Entry(string filename, string? steamID = null, string? encryptionIV = null, string? encryptionSalt = null)
        {
            Filename = filename; SteamID = steamID; EncryptionIV = encryptionIV; EncryptionSalt = encryptionSalt;
        }
    }

    // Swift's init(from:) reads both keys with `decodeIfPresent(...) ?? default`; the synthesized encode writes both.
    [JsonPropertyName("encrypted"), SwiftDefault] public bool Encrypted { get; init; }
    [JsonPropertyName("entries"), SwiftDefault] public ValueList<Entry> Entries { get; init; } = ValueList<Entry>.Empty;

    public SDAManifest() { }

    public SDAManifest(bool encrypted, ValueList<Entry> entries) { Encrypted = encrypted; Entries = entries; }

    public static SDAManifest Parse(ReadOnlySpan<byte> data)
    {
        try { return VaultJson.Decode<SDAManifest>(data); }
        catch (JsonException) { throw SDAImportError.BadManifest; }
    }
}

/// <summary>Swift's <c>SDAManifest.Entry.init(from:)</c> and <c>encode(to:)</c>, step by step.</summary>
internal sealed class SDAManifestEntryConverter : JsonConverter<SDAManifest.Entry>
{
    public override SDAManifest.Entry Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var c = ModelJson.KeyedContainer(ref reader, "Entry");
        var filename = ModelJson.Decode<string>(c, "filename", options);
        // SDA writes steamid as a number; some forks write a string.
        var steamID = ModelJson.TryDecodeValue<ulong>(c, "steamid", options) is { } n
            ? n.ToString(CultureInfo.InvariantCulture)
            : ModelJson.TryDecode<string>(c, "steamid", options);
        var encryptionIV = ModelJson.DecodeIfPresent<string>(c, "encryption_iv", options);
        var encryptionSalt = ModelJson.DecodeIfPresent<string>(c, "encryption_salt", options);
        return new SDAManifest.Entry(filename, steamID, encryptionIV, encryptionSalt);
    }

    public override void Write(Utf8JsonWriter writer, SDAManifest.Entry value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        ModelJson.Encode(writer, "filename", value.Filename, options);
        if (value.SteamID is { } s && SwiftNumber.ParseUInt64(s) is { } n) ModelJson.Encode(writer, "steamid", n, options);
        else if (value.SteamID is { } text) ModelJson.Encode(writer, "steamid", text, options);
        if (value.EncryptionIV is { } iv) ModelJson.Encode(writer, "encryption_iv", iv, options);
        if (value.EncryptionSalt is { } salt) ModelJson.Encode(writer, "encryption_salt", salt, options);
        writer.WriteEndObject();
    }
}

/// <summary>Port of Swift's <c>enum SDAImportError: LocalizedError, Equatable</c>.</summary>
public sealed class SDAImportError : Exception, IEquatable<SDAImportError>
{
    public enum Case { FolderNotFound, BadManifest, MissingFile, NotEncryptedEntry, WrongPasskey, Corrupt }

    public Case Kind { get; }
    /// <summary>The file name of <c>.missingFile</c>, <c>.notEncryptedEntry</c> and <c>.corrupt</c>; null otherwise.</summary>
    public string? Filename { get; }

    private SDAImportError(Case kind, string? filename = null) { Kind = kind; Filename = filename; }

    public static SDAImportError FolderNotFound => new(Case.FolderNotFound);
    public static SDAImportError BadManifest => new(Case.BadManifest);
    public static SDAImportError MissingFile(string filename) => new(Case.MissingFile, filename);
    public static SDAImportError NotEncryptedEntry(string filename) => new(Case.NotEncryptedEntry, filename);
    public static SDAImportError WrongPasskey => new(Case.WrongPasskey);
    public static SDAImportError Corrupt(string filename) => new(Case.Corrupt, filename);

    /// <summary>Swift's <c>errorDescription</c>.</summary>
    public override string Message => Kind switch
    {
        Case.FolderNotFound => "No SDA maFiles folder was found.",
        Case.BadManifest => "manifest.json could not be read.",
        Case.MissingFile => $"{Filename} is listed in the manifest but missing.",
        Case.NotEncryptedEntry => $"{Filename} has no encryption salt or IV in the manifest.",
        Case.WrongPasskey => "Wrong passkey.",
        _ => $"{Filename} could not be decrypted.",
    };

    public bool Equals(SDAImportError? other) => other is not null && other.Kind == Kind && other.Filename == Filename;
    public override bool Equals(object? obj) => Equals(obj as SDAImportError);
    public override int GetHashCode() => HashCode.Combine(Kind, Filename);
    public static bool operator ==(SDAImportError? left, SDAImportError? right) => left is null ? right is null : left.Equals(right);
    public static bool operator !=(SDAImportError? left, SDAImportError? right) => !(left == right);
}

/// <summary>
/// SDA's FileEncryptor scheme: PBKDF2-HMAC-SHA1, 50 000 rounds, 32-byte key,
/// AES-256-CBC with PKCS7 padding. No authentication tag, so a wrong passkey is
/// detected by the padding check and by whether the result parses as JSON.
/// <para>
/// The Swift code erases nothing here. This port also erases its own temporary copies of the passkey
/// bytes, the derived key and the cipher's work buffer; buffers it returns belong to the caller.
/// </para>
/// </summary>
public static class SDACrypto
{
    public const uint Iterations = 50_000;
    public const int SaltLength = 8;
    public const int IvLength = 16;
    public const int KeyLength = 32;

    /// <summary>
    /// PBKDF2-HMAC-SHA1 over the UTF-8 bytes of <paramref name="passkey"/>. Swift stops the process
    /// (<c>precondition</c>) if CommonCrypto fails; .NET throws <see cref="CryptographicException"/> instead.
    /// </summary>
    public static byte[] DeriveKey(string passkey, ReadOnlySpan<byte> salt)
    {
        var pass = GC.AllocateUninitializedArray<byte>(Encoding.UTF8.GetByteCount(passkey), pinned: true);
        var key = GC.AllocateUninitializedArray<byte>(KeyLength, pinned: true);
        try
        {
            _ = Encoding.UTF8.GetBytes(passkey, pass);
            Rfc2898DeriveBytes.Pbkdf2(pass, salt, key, (int)Iterations, HashAlgorithmName.SHA1);
            return key;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(key);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pass);
        }
    }

    public static byte[] Decrypt(ReadOnlySpan<byte> ciphertext, string passkey, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> iv)
    {
        var key = DeriveKey(passkey, salt);
        try { return Aes(Direction.Decrypt, ciphertext, key, iv); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    /// <summary>Used by tests and by anyone who wants to write an SDA-compatible store.</summary>
    public static byte[] Encrypt(ReadOnlySpan<byte> plaintext, string passkey, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> iv)
    {
        var key = DeriveKey(passkey, salt);
        try { return Aes(Direction.Encrypt, plaintext, key, iv); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal enum Direction { Encrypt, Decrypt }

    /// <summary>CCCrypt with kCCAlgorithmAES and kCCOptionPKCS7Padding (CBC). Every failure is <c>.wrongPasskey</c>, as in Swift.</summary>
    private static byte[] Aes(Direction dir, ReadOnlySpan<byte> input, byte[] key, ReadOnlySpan<byte> iv)
    {
        if (iv.Length != IvLength || key.Length != KeyLength) throw SDAImportError.WrongPasskey;
        var outCapacity = input.Length + IvLength;
        var @out = GC.AllocateUninitializedArray<byte>(outCapacity, pinned: true);
        try
        {
            using var aes = System.Security.Cryptography.Aes.Create();
            aes.SetKey(key);
            int moved;
            var done = dir == Direction.Encrypt
                ? aes.TryEncryptCbc(input, iv, @out, out moved, PaddingMode.PKCS7)
                : aes.TryDecryptCbc(input, iv, @out, out moved, PaddingMode.PKCS7);
            if (!done) throw SDAImportError.WrongPasskey;
            var result = GC.AllocateUninitializedArray<byte>(moved, pinned: true);
            @out.AsSpan(0, moved).CopyTo(result);
            return result;
        }
        catch (CryptographicException)
        {
            throw SDAImportError.WrongPasskey;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(@out);
        }
    }
}

/// <summary>
/// A maFiles folder on disk, read lazily so the passkey is only needed when
/// the store is actually encrypted.
/// </summary>
public sealed partial class SDAStore
{
    /// <summary>The folder as given (Swift's <c>directory: URL</c>).</summary>
    public string Directory { get; }
    public SDAManifest Manifest { get; }

    /// <summary>
    /// Where SDA keeps its store. The Swift original returns the one place the SDA mac port uses,
    /// <c>~/Library/Application Support/sda-mac/maFiles</c>. SDA for Windows has no fixed place: it keeps
    /// <c>maFiles</c> next to its .exe, wherever the user unpacked it, which is nearly always the Desktop, the
    /// Downloads folder or Documents. So this looks, in this order, in the Desktop, Downloads, Documents and
    /// the profile folder (%USERPROFILE%) itself, first for <c>maFiles</c> directly inside, then for
    /// <c>&lt;folder&gt;\maFiles</c> one level down (folders in ordinal order), and returns the first one that
    /// holds a manifest.json. When none does it returns <c>Desktop\maFiles</c>, for which <see cref="Exists"/> is
    /// false, so the caller falls back to asking for the folder, as the Mac app does when the sda-mac store
    /// is missing. Each call searches again (a few directory listings); callers that ask often should cache.
    /// </summary>
    public static string DefaultDirectory => FindDefaultDirectory(DefaultSearchRoots());

    /// <summary>Swift's <c>exists(at: url = defaultDirectory)</c>. <c>fileExists(atPath:)</c> is also true for a directory.</summary>
    public static bool Exists(string? url = null) => Path.Exists(Path.Join(url ?? DefaultDirectory, "manifest.json"));

    /// <summary>The known folders searched by <see cref="DefaultDirectory"/>, in order, without duplicates.</summary>
    internal static List<string> DefaultSearchRoots()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            KnownDownloadsFolder() ?? (profile.Length == 0 ? "" : Path.Join(profile, "Downloads")),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            profile,
        };
        var roots = new List<string>();
        foreach (var candidate in candidates)
        {
            if (candidate.Length != 0 && !roots.Contains(candidate, StringComparer.OrdinalIgnoreCase)) roots.Add(candidate);
        }
        return roots;
    }

    /// <summary>The search behind <see cref="DefaultDirectory"/>, over the given roots.</summary>
    internal static string FindDefaultDirectory(IReadOnlyList<string> roots)
    {
        foreach (var root in roots)
        {
            var direct = Path.Join(root, "maFiles");
            if (Exists(direct)) return direct;
            string[] children;
            try { children = System.IO.Directory.GetDirectories(root); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
            Array.Sort(children, StringComparer.Ordinal);
            foreach (var child in children)
            {
                var candidate = Path.Join(child, "maFiles");
                if (Exists(candidate)) return candidate;
            }
        }
        var fallback = roots.Count != 0 ? roots[0] : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Join(fallback, "maFiles");
    }

    /// <summary>
    /// Opens <paramref name="directory"/>. A folder of plain maFiles without a manifest is also
    /// accepted and treated as unencrypted.
    /// </summary>
    public SDAStore(string directory)
    {
        if (!System.IO.Directory.Exists(directory)) throw SDAImportError.FolderNotFound;
        Directory = directory;
        var manifestURL = Path.Join(directory, "manifest.json");
        if (ReadFile(manifestURL) is { } data)
        {
            Manifest = SDAManifest.Parse(data);
        }
        else
        {
            string[] items;
            try { items = System.IO.Directory.GetFileSystemEntries(directory); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { items = []; }
            var entries = items
                .Select(Path.GetFileName)
                .OfType<string>()
                .Where(name => ModelText.Lowercased(PathExtension(name)) == "mafile")
                .Select(name => new SDAManifest.Entry(name))
                .OrderBy(entry => entry.Filename, StringComparer.Ordinal)
                .ToValueList();
            Manifest = new SDAManifest(encrypted: false, entries: entries);
        }
    }

    public bool IsEncrypted => Manifest.Encrypted;
    public int Count => Manifest.Entries.Count;

    /// <summary>Decrypted (or plain) maFile JSON for one manifest entry. Throws <see cref="SDAImportError"/> only.</summary>
    public byte[] MaFileData(SDAManifest.Entry entry, string? passkey)
    {
        // `directory.appendingPathComponent(entry.filename)`: joined, never replaced by a rooted name.
        var url = Path.Join(Directory, entry.Filename);
        if (ReadFile(url) is not { } raw) throw SDAImportError.MissingFile(entry.Filename);
        // Windows difference (see the top of AccountImporter.cs): a byte-order mark is dropped and UTF-16 becomes
        // UTF-8, so a plain maFile comes back as UTF-8 without a mark, and an encrypted one's base64 text decodes.
        var content = AccountImporter.Utf8WithoutByteOrderMark(raw);
        if (!Manifest.Encrypted) return content.ToArray();
        if (entry.EncryptionIV is not { } ivB64 || entry.EncryptionSalt is not { } saltB64
            || SwiftBase64.Decode(ivB64) is not { } iv || SwiftBase64.Decode(saltB64) is not { } salt)
        {
            throw SDAImportError.NotEncryptedEntry(entry.Filename);
        }
        // Swift keeps a byte-order mark as U+FEFF, which is not whitespace, and so reports such a file as `.corrupt`;
        // here the mark is already gone. A file that is still not UTF-8 is `.corrupt`, as in Swift.
        if (ModelText.DecodeUtf8(content) is not { } text || SwiftBase64.Decode(text.TrimmingWhitespaceAndNewlines()) is not { } ciphertext)
        {
            throw SDAImportError.Corrupt(entry.Filename);
        }
        byte[] plain;
        try { plain = SDACrypto.Decrypt(ciphertext, passkey ?? "", salt, iv); }
        catch (Exception error) when (error is SDAImportError or CryptographicException) { throw SDAImportError.WrongPasskey; }
        // No MAC in the format: a wrong passkey that survives the padding check yields garbage.
        try { _ = VaultJson.Parse(plain); }
        catch (JsonException)
        {
            CryptographicOperations.ZeroMemory(plain);
            throw SDAImportError.WrongPasskey;
        }
        return plain;
    }

    /// <summary>Checks the passkey against the first entry without decrypting everything.</summary>
    public bool Verify(string passkey)
    {
        if (!Manifest.Encrypted || Manifest.Entries.Count == 0) return true;
        try
        {
            CryptographicOperations.ZeroMemory(MaFileData(Manifest.Entries[0], passkey));
            return true;
        }
        catch (SDAImportError)
        {
            return false;
        }
    }

    /// <summary><c>try? Data(contentsOf:)</c>: null when the file is missing, unreadable, a folder, or the name is not a valid path.</summary>
    private static byte[]? ReadFile(string path)
    {
        try { return File.ReadAllBytes(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>
    /// <c>URL.pathExtension</c> of a file name: the text after the last dot, or "" when there is no dot or the
    /// only dot starts the name (".maFile" is a hidden file without an extension, unlike .NET's GetExtension).
    /// </summary>
    internal static string PathExtension(string name)
    {
        var dot = name.LastIndexOf('.');
        return dot <= 0 ? "" : name[(dot + 1)..];
    }

    /// <summary>The Downloads known folder (it can be moved, so it is not always %USERPROFILE%\Downloads).</summary>
    private static string? KnownDownloadsFolder()
    {
        var downloads = new Guid("374DE290-123F-4565-9164-39C4925E467B"); // FOLDERID_Downloads
        if (SHGetKnownFolderPath(downloads, 0, IntPtr.Zero, out var path) != 0)
        {
            Marshal.FreeCoTaskMem(path);
            return null;
        }
        try { return Marshal.PtrToStringUni(path); }
        finally { Marshal.FreeCoTaskMem(path); }
    }

    [LibraryImport("shell32.dll")]
    private static partial int SHGetKnownFolderPath(in Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);
}
