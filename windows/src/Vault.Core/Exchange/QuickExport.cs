using System.Text;

namespace Vault.Core;

// Port of Sources/VaultCore/QuickExport.swift.

public enum QuickExportField
{
    Login, Password, SteamID, TradeURL, ApiKey, ProfileURL, BackpackAPIKey, BackpackAccessToken, WalletCodes, GameKeys,
    SharedSecret, IdentitySecret, RevocationCode, DeviceID, MaFile,
}

public static class QuickExportFieldExtensions
{
    public static string Id(this QuickExportField field) => field.RawValue();

    public static string Title(this QuickExportField field) => field switch
    {
        QuickExportField.Login => "Login",
        QuickExportField.Password => "Password",
        QuickExportField.SteamID => "SteamID64",
        QuickExportField.TradeURL => SteamDetail.TradeURL.Label(),
        QuickExportField.ApiKey => SteamDetail.ApiKey.Label(),
        QuickExportField.ProfileURL => SteamDetail.ProfileURL.Label(),
        QuickExportField.BackpackAPIKey => SteamDetail.BackpackAPIKey.Label(),
        QuickExportField.BackpackAccessToken => SteamDetail.BackpackAccessToken.Label(),
        QuickExportField.WalletCodes => "Wallet codes",
        QuickExportField.GameKeys => "Game keys",
        QuickExportField.SharedSecret => "Shared secret",
        QuickExportField.IdentitySecret => "Identity secret",
        QuickExportField.RevocationCode => "Revocation code",
        QuickExportField.DeviceID => "Device ID",
        QuickExportField.MaFile => "maFile",
        _ => throw new ArgumentOutOfRangeException(nameof(field), field, null),
    };

    /// <summary>Swift's <c>value(for:)</c>: the saved value, or null when there is none or it is empty.</summary>
    public static string? Value(this QuickExportField field, Account account)
    {
        string? value;
        switch (field)
        {
            case QuickExportField.Login: value = account.Login; break;
            case QuickExportField.Password: value = account.Password; break;
            case QuickExportField.SteamID: value = account.SteamID; break;
            case QuickExportField.TradeURL: value = SavedDetail(SteamDetail.TradeURL, account); break;
            case QuickExportField.ApiKey: value = SavedDetail(SteamDetail.ApiKey, account); break;
            case QuickExportField.ProfileURL: value = SavedDetail(SteamDetail.ProfileURL, account); break;
            case QuickExportField.BackpackAPIKey: value = SavedDetail(SteamDetail.BackpackAPIKey, account); break;
            case QuickExportField.BackpackAccessToken: value = SavedDetail(SteamDetail.BackpackAccessToken, account); break;
            case QuickExportField.WalletCodes:
            case QuickExportField.GameKeys:
                var codes = SavedCodes(field, account);
                value = codes.Count == 0 ? null : string.Join("\n", codes.Select(code => code.Value));
                break;
            case QuickExportField.SharedSecret: value = account.GuardSecrets?.SharedSecret; break;
            case QuickExportField.IdentitySecret: value = account.GuardSecrets?.IdentitySecret; break;
            case QuickExportField.RevocationCode: value = account.GuardSecrets?.RevocationCode; break;
            case QuickExportField.DeviceID: value = account.GuardSecrets?.DeviceID; break;
            case QuickExportField.MaFile: value = account.GuardSecrets is { } secrets ? Exporter.MaFileJSON(account, secrets) : null; break;
            default: throw new ArgumentOutOfRangeException(nameof(field), field, null);
        }
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static string? SavedDetail(SteamDetail detail, Account account) =>
        account.Fields.FirstOrDefault(field => detail.Matches(field) && field.Value.TrimmingWhitespaceAndNewlines().Length != 0)?.Value;

    /// <summary>The redeemed wallet codes (or game keys) of an account that have a value, in the account's order.</summary>
    internal static List<Field> SavedCodes(QuickExportField field, Account account)
    {
        var detail = field == QuickExportField.GameKeys ? SteamDetail.GameKey : SteamDetail.WalletCode;
        return [.. account.Fields.Where(code => detail.Matches(code) && code.Value.TrimmingWhitespaceAndNewlines().Length != 0)];
    }
}

public sealed partial class Exporter
{
    /// <summary>
    /// A single value stays paste-ready (including raw maFile JSON). Multiple
    /// fields/accounts are labeled so their values cannot be confused.
    /// </summary>
    public static string QuickInfoClipboard(IReadOnlyList<Account> accounts, ValueSet<QuickExportField> fields)
    {
        if (accounts.Count == 0) throw ExportError.NothingToExport;
        if (fields.IsEmpty) throw ExportError.NoFieldsSelected;
        var ordered = SwiftEnum.AllCases<QuickExportField>().Where(fields.Contains).ToList();
        if (!accounts.Any(account => ordered.Any(field => field.Value(account) is not null)))
        {
            throw ExportError.NothingToCopy;
        }
        if (accounts.Count == 1 && ordered.Count == 1)
        {
            // Swift force-unwraps: the check above found a value, and it is this one.
            return ordered[0].Value(accounts[0])!;
        }
        return string.Join("\n\n", accounts.Select(account =>
        {
            var values = string.Join("\n", ordered.Select(field => $"{field.Title()}: {field.Value(account) ?? "Not saved"}"));
            if (accounts.Count <= 1) return values;
            var name = account.Login.Length == 0 ? account.DisplayName : account.Login;
            return $"Account: {name}\n{values}";
        }));
    }

    /// <summary>
    /// Only the chosen fields enter this output; it never builds a full bundle
    /// or decrypts attachments. maFiles remain separate, compatible SDA files.
    /// </summary>
    public static string QuickInfoText(Account account, ValueSet<QuickExportField> fields) =>
        string.Join("\n", SwiftEnum.AllCases<QuickExportField>()
            .Where(field => fields.Contains(field) && field != QuickExportField.MaFile)
            .Select(field =>
            {
                if (field is QuickExportField.WalletCodes or QuickExportField.GameKeys)
                {
                    var codes = QuickExportFieldExtensions.SavedCodes(field, account);
                    if (codes.Count != 0) return string.Join("\n", codes.Select(code => $"{code.Label}: {code.Value}"));
                }
                return $"{field.Title()}: {field.Value(account) ?? "Not saved"}";
            })) + "\n";

    internal static string WriteQuickInfo(IReadOnlyList<Account> accounts, ValueSet<QuickExportField> fields, string destination, DateTimeOffset now) =>
        WriteQuickInfo(accounts, fields, destination, now, RestrictsAccess(destination));

    /// <param name="currentUserOnly">
    /// Whether the folder and its files get the Windows form of <c>0o700</c>/<c>0o600</c>; see
    /// <see cref="RestrictsAccess"/>, which decides it for every caller but a test.
    /// </param>
    internal static string WriteQuickInfo(IReadOnlyList<Account> accounts, ValueSet<QuickExportField> fields, string destination, DateTimeOffset now,
                                          bool currentUserOnly)
    {
        if (accounts.Count == 0) throw ExportError.NothingToExport;
        if (fields.IsEmpty) throw ExportError.NoFieldsSelected;
        var folder = UniqueURL(Path.Combine(destination, $"Vault Quick Export {DateStamp(now)}"));
        CreatePrivateDirectory(folder, currentUserOnly);
        try
        {
            var missingMaFiles = new List<string>();
            foreach (var account in accounts)
            {
                var name = SafeName(account.Login.Length == 0 ? account.DisplayName : account.Login);
                if (!fields.Subtracting([QuickExportField.MaFile]).IsEmpty)
                {
                    WritePrivate(Utf8.GetBytes(QuickInfoText(account, fields)), UniqueURL(Path.Combine(folder, name + ".txt")), currentUserOnly);
                }
                if (fields.Contains(QuickExportField.MaFile))
                {
                    if (QuickExportField.MaFile.Value(account) is { } raw)
                    {
                        WritePrivate(Utf8.GetBytes(raw), UniqueURL(Path.Combine(folder, name + ".maFile")), currentUserOnly);
                    }
                    else
                    {
                        missingMaFiles.Add(account.Login.Length == 0 ? account.DisplayName : account.Login);
                    }
                }
            }
            if (missingMaFiles.Count != 0)
            {
                var text = new StringBuilder("maFile not saved for:\n").AppendJoin('\n', missingMaFiles).Append('\n').ToString();
                WritePrivate(Utf8.GetBytes(text), UniqueURL(Path.Combine(folder, "Missing maFiles.txt")), currentUserOnly);
            }
            return folder;
        }
        catch
        {
            // try? fm.removeItem(at: folder): the folder is this export's own (see CreatePrivateDirectory).
            ExchangeSupport.TryRemoveItem(folder);
            throw;
        }
    }

    /// <summary>
    /// <c>fm.createDirectory(at:withIntermediateDirectories: false, attributes: [.posixPermissions: 0o700])</c>:
    /// the parent must exist and the name must be free, or the call fails and nothing is created.
    /// <para>
    /// .NET cannot say whether it created a folder or found one. So the folder is made under a
    /// random name next to the final one (where it also gets its access list) and then renamed
    /// without replacing: a folder that somebody else created under the final name in the meantime
    /// is never mistaken for this export's own, which matters because a failed export removes its folder.
    /// </para>
    /// </summary>
    private static void CreatePrivateDirectory(string folder, bool currentUserOnly)
    {
        var parent = ExchangeSupport.Parent(folder);
        if (!Directory.Exists(parent)) throw new DirectoryNotFoundException("The folder to export into does not exist.");
        var staged = Path.Combine(parent, $".vault-export-{Guid.NewGuid():N}");
        _ = Directory.CreateDirectory(staged);
        try
        {
            if (currentUserOnly) PlatformFiles.RestrictToCurrentUser(staged);
            ExchangeSupport.RetryWhileBusy(RenameRetryMilliseconds, () => PlatformFiles.RenameNoReplace(staged, folder));
        }
        catch
        {
            ExchangeSupport.TryRemoveItem(staged);
            throw;
        }
    }

    /// <summary>
    /// Swift writes the file atomically and then sets mode <c>0o600</c>. Here the file is private
    /// from the moment it is created (see <see cref="WriteAtomically"/>).
    /// </summary>
    private static void WritePrivate(ReadOnlySpan<byte> data, string url, bool currentUserOnly) =>
        WriteAtomically(data, url, currentUserOnly);
}
