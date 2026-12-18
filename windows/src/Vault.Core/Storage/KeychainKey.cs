using System.ComponentModel;
using System.Globalization;
using System.Text;

namespace Vault.Core;

// Port of Sources/VaultCore/KeychainKey.swift.
//
// On the Mac the master key is a generic-password Keychain item. On Windows it is a generic
// credential in Windows Credential Manager (Platform/CredentialStore), stored for this user on
// this PC only. The Mac has two Keychains and the Swift code tries both: the data-protection
// Keychain, whose items can carry an access-control list (Touch ID or the password is asked for
// by the system), and the login Keychain, which cannot (Vault asks by itself). Credential Manager
// is one store without per-item access control. So on Windows the "data-protection" half of every
// call answers "not implemented", exactly as it answers "missing entitlement" for an ad hoc build
// on the Mac, and the code below takes the path the Swift code takes there: a plain item,
// KeyProtection.LoginKeychain, and the app (VaultSecurity) asks for Windows Hello or the Windows
// password before it asks for the key. Nothing in the control flow was changed for that.

public enum KeyProtection
{
    /// <summary>
    /// Item guarded by an access-control list: reading it requires the system's own user-presence check.
    /// Windows Credential Manager has no such items; the live client never reports this value.
    /// </summary>
    UserPresence,
    /// <summary>Plain Credential Manager entry; Vault gates access with its own Windows Hello prompt.</summary>
    LoginKeychain,
}

/// <summary>
/// The <c>OSStatus</c> values the Swift code and its tests name, with Apple's numbers, plus what
/// each one is on Windows. A status above zero is a Windows error code that has no counterpart
/// here (<see cref="PlatformException"/>'s <c>NativeErrorCode</c>), passed on unchanged.
/// </summary>
public static class KeychainStatus
{
    /// <summary><c>errSecSuccess</c>.</summary>
    public const int Success = 0;
    /// <summary><c>errSecItemNotFound</c>: Credential Manager has no entry of that name (<c>ERROR_NOT_FOUND</c>).</summary>
    public const int ItemNotFound = -25300;
    /// <summary><c>errSecDuplicateItem</c>: an entry of that name already exists; it is never replaced.</summary>
    public const int DuplicateItem = -25299;
    /// <summary>
    /// <c>errSecUserCanceled</c>: the user dismissed the system's prompt. Cannot come from Credential
    /// Manager, which never prompts; the app's own Windows Hello check may report it with this status.
    /// </summary>
    public const int UserCanceled = -128;
    /// <summary><c>errSecAuthFailed</c>: the user failed the system's prompt. Cannot come from Credential Manager, as above.</summary>
    public const int AuthFailed = -25293;
    /// <summary><c>errSecInteractionNotAllowed</c>: a prompt was needed but could not be shown. Cannot come from Credential Manager, as above.</summary>
    public const int InteractionNotAllowed = -25308;
    /// <summary>
    /// <c>errSecNotAvailable</c>: there is no store to ask. On Windows: this logon session has no
    /// credential set (<c>ERROR_NO_SUCH_LOGON_SESSION</c>, for example a network or service logon).
    /// </summary>
    public const int NotAvailable = -25291;
    /// <summary><c>errSecMissingEntitlement</c>: the data-protection Keychain is closed to this build. Never produced on Windows.</summary>
    public const int MissingEntitlement = -34018;
    /// <summary><c>errSecUnimplemented</c>: what the Windows client answers for the data-protection Keychain, which does not exist here.</summary>
    public const int Unimplemented = -4;
    /// <summary><c>errSecParam</c>: a malformed request, or a name or key that Credential Manager cannot hold.</summary>
    public const int Param = -50;

    internal const int ErrorNoSuchLogonSession = 1312;
}

public sealed class KeychainError : Exception
{
    public int Status { get; }

    public KeychainError(int status) { Status = status; }

    /// <summary>
    /// Swift's <c>errorDescription</c>: <c>SecCopyErrorMessageString(status)</c>, or "Keychain error N".
    /// The texts are macOS's own for these statuses, with "keychain" worded as "Windows Credential
    /// Manager"; a Windows error code shows the text Windows has for it.
    /// </summary>
    public override string Message => Status switch
    {
        KeychainStatus.ItemNotFound => "The specified item could not be found in Windows Credential Manager.",
        KeychainStatus.DuplicateItem => "The specified item already exists in Windows Credential Manager.",
        KeychainStatus.UserCanceled => "User canceled the operation.",
        KeychainStatus.AuthFailed => "The user name or passphrase you entered is not correct.",
        KeychainStatus.InteractionNotAllowed => "User interaction is not allowed.",
        KeychainStatus.NotAvailable => "Windows Credential Manager is not available. You may need to restart your computer.",
        KeychainStatus.MissingEntitlement => "A required entitlement isn't present.",
        KeychainStatus.Unimplemented => "Function or operation not implemented.",
        KeychainStatus.Param => "One or more parameters passed to a function were not valid.",
        > 0 => string.Create(CultureInfo.InvariantCulture, $"{new Win32Exception(Status).Message} (Windows Credential Manager, Windows error {Status})"),
        _ => string.Create(CultureInfo.InvariantCulture, $"Windows Credential Manager error {Status}"),
    };
}

/// <summary>
/// What Swift passes as an authenticated <c>LAContext</c>: the app's proof that the user was just
/// asked for Windows Hello or the Windows password. Credential Manager cannot make use of it
/// (the app checks before it asks for the key); it travels to the <see cref="KeychainClient"/>
/// unchanged, as on the Mac. The app's own type implements this interface; it has no members.
/// </summary>
public interface IUserPresenceContext;

/// <summary>The keys and constant values of the Swift query dictionaries (<c>kSec...</c>), with Apple's own strings.</summary>
internal static class SecItem
{
    public const string Class = "class";
    public const string ClassGenericPassword = "genp";
    public const string AttrService = "svce";
    public const string AttrAccount = "acct";
    public const string AttrLabel = "labl";
    public const string AttrAccessible = "pdmn";
    public const string AttrAccessibleWhenUnlockedThisDeviceOnly = "akpu";
    /// <summary>Present on an item that the system itself guards. The value is <see cref="KeychainAccessControl.UserPresence"/>.</summary>
    public const string AttrAccessControl = "accc";
    /// <summary>A <see cref="bool"/>: true addresses the data-protection Keychain, false the login Keychain.</summary>
    public const string UseDataProtectionKeychain = "nleg";
    /// <summary>An <see cref="IUserPresenceContext"/>.</summary>
    public const string UseAuthenticationContext = "u_AuthCtx";
    public const string ReturnData = "r_Data";
    public const string ReturnAttributes = "r_Attributes";
    public const string MatchLimit = "m_Limit";
    public const string MatchLimitOne = "m_LimitOne";
    /// <summary>
    /// The key bytes. Swift holds them in a <c>Data</c>; here the value is a <see cref="SymmetricKey"/>
    /// (pinned, erasable), so the key is never in an ordinary array or a string.
    /// </summary>
    public const string ValueData = "v_Data";
}

/// <summary>
/// <c>SecAccessControlCreateWithFlags(nil, kSecAttrAccessibleWhenUnlockedThisDeviceOnly, [.userPresence], _)</c>.
/// On Windows it is only a marker in the request: no store here can honour it.
/// </summary>
internal sealed class KeychainAccessControl
{
    public static readonly KeychainAccessControl UserPresence = new();
    private KeychainAccessControl() { }
}

/// <summary>Injectable store calls; tests never query or mutate the real master key.</summary>
/// <remarks>
/// A returned item's <see cref="SecItem.ValueData"/> belongs to the caller of <see cref="Copy"/>
/// from then on (it is the key that <see cref="KeychainKey.Load(IUserPresenceContext?)"/> hands out).
/// </remarks>
internal sealed class KeychainClient(
    Func<Dictionary<string, object>, (int Status, Dictionary<string, object>? Item)> copy,
    Func<Dictionary<string, object>, int> add,
    Func<Dictionary<string, object>, int> delete)
{
    public Func<Dictionary<string, object>, (int Status, Dictionary<string, object>? Item)> Copy { get; set; } = copy;
    public Func<Dictionary<string, object>, int> Add { get; set; } = add;
    public Func<Dictionary<string, object>, int> Delete { get; set; } = delete;

    /// <summary>Windows Credential Manager. See the note at the top of this file.</summary>
    public static readonly KeychainClient Live = new(
        copy: query =>
        {
            if (AddressesDataProtection(query)) return (KeychainStatus.Unimplemented, null);
            if (Identity(query) is not { } identity) return (KeychainStatus.Param, null);
            var (service, account) = identity;
            try
            {
                // The bytes Credential Manager returns are in a pinned array; they are copied into
                // the key's own pinned buffer and erased when `stored` is disposed.
                using var stored = CredentialStore.Read(KeychainKey.CredentialTarget(service, account));
                if (stored is null) return (KeychainStatus.ItemNotFound, null);
                var item = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    [SecItem.AttrService] = service,
                    [SecItem.AttrAccount] = account,
                    [SecItem.ValueData] = new SymmetricKey(stored.Secret),
                };
                return (KeychainStatus.Success, item);
            }
            catch (PlatformException error) { return (Status(error), null); }
            catch (ArgumentException) { return (KeychainStatus.Param, null); }
        },
        add: item =>
        {
            if (AddressesDataProtection(item)) return KeychainStatus.Unimplemented;
            if (Identity(item) is not { } identity || !item.TryGetValue(SecItem.ValueData, out var value) || value is not SymmetricKey key)
                return KeychainStatus.Param;
            var (service, account) = identity;
            try
            {
                // kSecAttrAccessibleWhenUnlockedThisDeviceOnly: CredentialStore always writes with
                // CRED_PERSIST_LOCAL_MACHINE (this PC only, never roamed), and Windows can decrypt
                // the entry only while the user is signed in. `overwrite: false` is SecItemAdd:
                // an existing entry is never replaced. The key bytes go straight from the pinned
                // buffer to Windows. The account and the label are only shown next to the entry
                // (the entry's identity is its target name), so they are cut to what fits.
                CredentialStore.Write(KeychainKey.CredentialTarget(service, account), key.Span,
                    userName: Shown(account, CredentialStore.MaximumUserNameLength),
                    comment: Shown(item.TryGetValue(SecItem.AttrLabel, out var label) ? label as string : null, CredentialStore.MaximumCommentLength),
                    overwrite: false);
                return KeychainStatus.Success;
            }
            catch (PlatformException error) { return Status(error); }
            catch (ArgumentException) { return KeychainStatus.Param; }
        },
        delete: query =>
        {
            if (AddressesDataProtection(query)) return KeychainStatus.Unimplemented;
            if (Identity(query) is not { } identity) return KeychainStatus.Param;
            var (service, account) = identity;
            try
            {
                return CredentialStore.Delete(KeychainKey.CredentialTarget(service, account)) ? KeychainStatus.Success : KeychainStatus.ItemNotFound;
            }
            catch (PlatformException error) { return Status(error); }
            catch (ArgumentException) { return KeychainStatus.Param; }
        });

    private static bool AddressesDataProtection(Dictionary<string, object> query) =>
        query.TryGetValue(SecItem.UseDataProtectionKeychain, out var value) && value is true;

    private static (string Service, string Account)? Identity(Dictionary<string, object> query) =>
        query.TryGetValue(SecItem.Class, out var kind) && kind is SecItem.ClassGenericPassword
        && query.TryGetValue(SecItem.AttrService, out var service) && service is string serviceName
        && query.TryGetValue(SecItem.AttrAccount, out var account) && account is string accountName
            ? (serviceName, accountName)
            : null;

    /// <summary>
    /// A text for Credential Manager's "user name" or comment field: without NUL characters, which
    /// the field cannot hold, and no longer than the field (never cutting a character in two).
    /// The Keychain takes any string for these; Windows would refuse the whole entry.
    /// </summary>
    private static string? Shown(string? text, int maximum)
    {
        if (text is null) return null;
        if (text.Contains('\0', StringComparison.Ordinal)) text = text.Replace("\0", "", StringComparison.Ordinal);
        if (text.Length <= maximum) return text;
        var length = char.IsHighSurrogate(text[maximum - 1]) ? maximum - 1 : maximum;
        return text[..length];
    }

    /// <summary>The Windows error as the status the Swift code distinguishes, where there is one.</summary>
    private static int Status(PlatformException error)
    {
        if (error.IsAlreadyExists) return KeychainStatus.DuplicateItem;
        if (error.IsNotFound) return KeychainStatus.ItemNotFound;
        if (error.NativeErrorCode == KeychainStatus.ErrorNoSuchLogonSession) return KeychainStatus.NotAvailable;
        // Never zero or below: an unknown failure must not read as success or as one of the statuses above.
        return error.NativeErrorCode > 0 ? error.NativeErrorCode : KeychainStatus.Param;
    }
}

/// <summary>A namespaced 256-bit key in Windows Credential Manager. Defaults preserve Vault's existing identity.</summary>
public sealed class KeychainKey
{
    public const string DefaultService = "local.vault";
    public const string DefaultAccount = "master-key";
    public string Service { get; }
    public string Account { get; }

    /// <summary>
    /// Vault's own key. Swift's static <c>KeychainKey.load()</c>, <c>create()</c> and <c>delete()</c> are
    /// <c>KeychainKey.Default.Load()</c>, <c>.Create()</c> and <c>.Delete()</c>: C# cannot give a static
    /// and an instance method the same name and parameters.
    /// </summary>
    public static KeychainKey Default { get; } = new();

    public KeychainKey(string service = DefaultService, string account = DefaultAccount)
    {
        Service = service;
        Account = account;
    }

    /// <summary>
    /// The name of the Credential Manager entry for a service and an account: the two joined by
    /// "/", for example <c>local.vault/master-key</c>. Windows compares these names without regard
    /// to case and the Keychain compares exactly, so every character other than a lower-case ASCII
    /// letter, a digit, ".", "-" and "_" is written as "%" and the two lower-case hex digits of
    /// each of its UTF-8 bytes. Different (service, account) pairs can therefore never share an entry.
    /// </summary>
    internal static string CredentialTarget(string service, string account)
    {
        var target = new StringBuilder(service.Length + account.Length + 1);
        Escape(service);
        _ = target.Append('/');
        Escape(account);
        return target.ToString();

        void Escape(string text)
        {
            Span<byte> utf8 = stackalloc byte[4];
            foreach (var rune in text.EnumerateRunes())
            {
                if (rune.IsAscii && (char)rune.Value is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '-' or '_')
                {
                    _ = target.Append((char)rune.Value);
                    continue;
                }
                var count = rune.EncodeToUtf8(utf8);
                for (var i = 0; i < count; i++) _ = target.Append('%').Append(utf8[i].ToString("x2", CultureInfo.InvariantCulture));
            }
        }
    }

    /// <summary>
    /// Returns the key if one exists. The caller owns the returned key and disposes it when done.
    /// Windows never prompts here; <paramref name="context"/> is what the app obtained from its own check.
    /// </summary>
    public (SymmetricKey Key, KeyProtection Protection)? Load(IUserPresenceContext? context = null) =>
        Load(context, KeychainClient.Live);

    private Dictionary<string, object> Identity(bool dataProtection) => new(StringComparer.Ordinal)
    {
        [SecItem.Class] = SecItem.ClassGenericPassword,
        [SecItem.AttrService] = Service,
        [SecItem.AttrAccount] = Account,
        [SecItem.UseDataProtectionKeychain] = dataProtection,
    };

    internal (SymmetricKey Key, KeyProtection Protection)? Load(IUserPresenceContext? context, KeychainClient client)
    {
        // Preserve the existing login-Keychain installation. If absent, query
        // the same data-protection store used by access-controlled creation.
        foreach (var dataProtection in (ReadOnlySpan<bool>)[false, true])
        {
            var query = Identity(dataProtection);
            query[SecItem.ReturnData] = true;
            query[SecItem.ReturnAttributes] = true;
            query[SecItem.MatchLimit] = SecItem.MatchLimitOne;
            if (context is not null) query[SecItem.UseAuthenticationContext] = context;
            var (status, dict) = client.Copy(query);
            if (status == KeychainStatus.ItemNotFound) continue;
            if (dataProtection && UnavailableDataProtection(status)) continue;
            if (status != KeychainStatus.Success) throw new KeychainError(status);
            if (dict is null || !dict.TryGetValue(SecItem.ValueData, out var value) || value is not SymmetricKey data || data.BitCount != 256)
            {
                // Bytes of the wrong length are still secret: erase the copy that was read.
                if (dict is not null && dict.TryGetValue(SecItem.ValueData, out var unusable)) (unusable as SymmetricKey)?.Dispose();
                throw VaultStorageError.InvalidKey;
            }
            var protection = dict.ContainsKey(SecItem.AttrAccessControl) ? KeyProtection.UserPresence : KeyProtection.LoginKeychain;
            // Swift copies the Data into a SymmetricKey; here the client's key is that copy already.
            return (data, protection);
        }
        return null;
    }

    private static bool UnavailableDataProtection(int status) =>
        status is KeychainStatus.MissingEntitlement or KeychainStatus.Unimplemented;

    /// <summary>
    /// Creates a fresh key. Tries the access-controlled form first; falls back to a plain
    /// entry when the store does not offer that (always, on Windows; ad hoc builds on the Mac).
    /// </summary>
    public (SymmetricKey Key, KeyProtection Protection) Create(IUserPresenceContext? context = null) =>
        Create(context, KeychainClient.Live);

    internal (SymmetricKey Key, KeyProtection Protection) Create(IUserPresenceContext? context, KeychainClient client)
    {
        // Never create a second key in the other store, even if called outside
        // startup or after a previous initialization failed partway through.
        if (Load(context, client) is { } existing) return existing;
        var key = SymmetricKey.Generate(256);
        try
        {
            // Swift copies the key into a Data for the request. Here the request holds the key
            // itself, so no further copy of the bytes exists in memory.
            var @base = Identity(dataProtection: false);
            @base[SecItem.AttrLabel] = Service == DefaultService && Account == DefaultAccount ? "Vault master key" : $"{Service} / {Account}";
            @base[SecItem.ValueData] = key;
            if (context is not null) @base[SecItem.UseAuthenticationContext] = context;

            // SecAccessControlCreateWithFlags can fail on the Mac (the Swift code then throws its
            // CFError, or errSecParam). The marker that stands for it here cannot.
            var access = KeychainAccessControl.UserPresence;
            var @protected = new Dictionary<string, object>(@base, StringComparer.Ordinal)
            {
                [SecItem.AttrAccessControl] = access,
                [SecItem.UseDataProtectionKeychain] = true,
            };
            var status = client.Add(@protected);
            if (status == KeychainStatus.Success) return (key, KeyProtection.UserPresence);
            // Cancellation, a locked store, and duplicate items are failures,
            // never reasons to silently store a different or weaker key.
            if (!UnavailableDataProtection(status)) throw new KeychainError(status);

            @base[SecItem.AttrAccessible] = SecItem.AttrAccessibleWhenUnlockedThisDeviceOnly;
            status = client.Add(@base);
            if (status != KeychainStatus.Success) throw new KeychainError(status);
            return (key, KeyProtection.LoginKeychain);
        }
        catch
        {
            // The key was not stored: erase it (a Swift SymmetricKey is erased when it goes out of scope).
            key.Dispose();
            throw;
        }
    }

    /// <summary>Removes the key. Only for tests and for a deliberate "erase vault" action.</summary>
    public void Delete() => Delete(KeychainClient.Live);

    internal void Delete(KeychainClient client)
    {
        foreach (var dataProtection in (ReadOnlySpan<bool>)[true, false])
        {
            var status = client.Delete(Identity(dataProtection));
            if (dataProtection && UnavailableDataProtection(status)) continue;
            if (status is not (KeychainStatus.Success or KeychainStatus.ItemNotFound)) throw new KeychainError(status);
        }
    }
}
