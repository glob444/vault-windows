using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Vault.Core;

// Port of Sources/VaultCore/AccountImporter.swift.
//
// String semantics, as in windows/PORTING.md and the Model package: `==`, `hasPrefix`, `contains` with a
// String argument and `components(separatedBy: String)` are ordinal. Everything Swift does Character by
// Character (`count`, `firstIndex(of:)`, `filter`, `prefix(1)`, `contains(" ")`, `isLetter`, `isNumber`)
// goes through ModelText, which works on grapheme clusters exactly like Swift's Character.
//
// Line endings, byte-order marks and encodings (what the Swift code does, reproduced here and pinned
// by AccountImporterTests):
//  - Lines come from `components(separatedBy: .newlines)`, which splits on every single newline
//    character (U+000A-U+000D, U+0085, U+2028, U+2029). "\r\n" therefore yields an empty piece between
//    "\r" and "\n", which is skipped like any blank line, and a lone "\r" also ends a line. No value keeps
//    a trailing "\r".
//  - `String(data:encoding: .utf8)` keeps a UTF-8 byte-order mark as U+FEFF, and `.whitespaces` does not
//    trim it. So the first line of a file saved "UTF-8 with BOM" starts with U+FEFF. `normalize` drops it
//    from a key ("Login: x" still works), but a combine line keeps it in the login, a lone value keeps it,
//    an unknown label keeps it, and a ">>>" section marker on the first line is not recognised.
//  - UTF-16 text (Notepad's "Unicode") contains NUL bytes, so `decodeText` rejects it as binary.
//  - Text that is not valid UTF-8 is read as Windows-1251.

/// <summary>
/// One account's worth of data gathered from any number of files. Everything is
/// optional because sellers ship accounts in wildly different shapes; <see cref="Merge"/>
/// combines partial records for the same login.
/// <para>Swift's mutating <c>merge</c> and <c>addField</c> return the updated copy here.</para>
/// </summary>
public sealed record ImportedAccount
{
    public string Login { get; init; }
    public string? Password { get; init; }
    public string? SteamID { get; init; }
    public string? SharedSecret { get; init; }
    public string? IdentitySecret { get; init; }
    public string? RevocationCode { get; init; }
    public string? DeviceID { get; init; }
    /// <summary>Original maFile JSON if one was among the sources.</summary>
    public string? MaFileJSON { get; init; }
    public ValueList<Field> Fields { get; init; } = ValueList<Field>.Empty;
    public ValueList<string> Sources { get; init; } = ValueList<string>.Empty;

    public ImportedAccount(string login) { Login = login; }

    public bool HasGuard => SharedSecret is not null && IdentitySecret is not null;

    /// <summary>Fills gaps from <paramref name="other"/> without overwriting anything already present.</summary>
    public ImportedAccount Merge(ImportedAccount other)
    {
        var result = this with
        {
            Password = Password ?? other.Password,
            SteamID = SteamID ?? other.SteamID,
            SharedSecret = SharedSecret ?? other.SharedSecret,
            IdentitySecret = IdentitySecret ?? other.IdentitySecret,
            RevocationCode = RevocationCode ?? other.RevocationCode,
            DeviceID = DeviceID ?? other.DeviceID,
            MaFileJSON = MaFileJSON ?? other.MaFileJSON,
        };
        foreach (var f in other.Fields) result = result.AddField(f.Label, f.Value, f.Kind);
        var sources = result.Sources;
        foreach (var s in other.Sources)
        {
            if (!sources.Contains(s)) sources = sources.Add(s);
        }
        return result with { Sources = sources };
    }

    /// <summary>Redeemed codes accumulate by value; other details fill one field per label.</summary>
    public ImportedAccount AddField(string label, string value, FieldKind? kind = null)
    {
        var v = value.TrimmingWhitespaceAndNewlines();
        if (v.Length == 0 || AccountImporter.IsNullish(v)) return this;
        if (AccountImporter.HasEquivalentField(Fields, label, v)) return this;
        return this with { Fields = Fields.Add(new Field { Label = label, Value = v, Kind = kind ?? AccountImporter.Kind(label) }) };
    }

    public GuardSecrets? GuardSecrets
    {
        get
        {
            if (SharedSecret is not { } s || IdentitySecret is not { } i) return null;
            return new GuardSecrets { SharedSecret = s, IdentitySecret = i, RevocationCode = RevocationCode, DeviceID = DeviceID, MaFileJSON = MaFileJSON };
        }
    }

    /// <summary>Never prints the password or secrets (a record's generated <c>ToString</c> would).</summary>
    public override string ToString() => $"<ImportedAccount: {Login}>";
}

/// <summary>
/// Understands the formats accounts arrive in:
/// <list type="bullet">
/// <item>maFile JSON</item>
/// <item>"Steam Combine" lines   login:password:::shared_secret:::identity_secret</item>
/// <item>"Steam Auth" lines      login:password:::shared:::identity::::::steamid::::::trade_url</item>
/// <item>key/value sheets        &lt;Username&gt;: x   Password: y   api key: z ...</item>
/// </list>
/// Anything it does not recognise is left alone; callers decide what to do with
/// leftover files (images, single CD keys) based on folder context.
/// </summary>
public static class AccountImporter
{
    public static List<ImportedAccount> Parse(ReadOnlySpan<byte> data, string filename)
    {
        MaFile? ma;
        try { ma = MaFile.Parse(data); }
        catch (JsonException) { ma = null; }
        if (ma is not null)
        {
            var acc = new ImportedAccount(ma.AccountName)
            {
                SteamID = ma.SteamID,
                SharedSecret = ma.SharedSecret,
                IdentitySecret = ma.IdentitySecret,
                RevocationCode = ma.RevocationCode,
                DeviceID = ma.DeviceID,
                // Null when the maFile is not UTF-8 (a UTF-16 maFile still parses above); a BOM stays as U+FEFF.
                MaFileJSON = ModelText.DecodeUtf8(data),
                Sources = [filename],
            };
            return [acc];
        }
        if (DecodeText(data) is not { } text) return [];
        return ParseText(text, filename);
    }

    public static List<ImportedAccount> ParseText(string text, string filename)
    {
        var results = new List<ImportedAccount>();
        ImportedAccount? sheet = null;      // the key/value account being built
        var lastLabel = "";                 // to tell "Password" under Mail from the Steam password
        var inMailSection = false;

        void FlushSheet()
        {
            if (sheet is { } s && s.Login.Length != 0) results.Add(s);
            sheet = null; lastLabel = ""; inMailSection = false;
        }

        foreach (var rawLine in SplitLines(text))
        {
            var line = ModelText.TrimmingWhitespaces(rawLine);
            if (line.Length == 0) continue;

            if (ParseCombineLine(line) is { } combined)
            {
                var acc = combined with { Sources = [filename] };
                if (sheet is { } s && SameIgnoringCase(s.Login, acc.Login))
                {
                    sheet = s.Merge(acc);
                }
                else
                {
                    results.Add(acc);
                }
                continue;
            }

            if (ParseKeyValue(line) is not { } pair)
            {
                // Section markers in seller sheets.
                var lower = ModelText.Lowercased(line);
                if (lower.Contains("mail", StringComparison.Ordinal) && lower.StartsWith(">>>", StringComparison.Ordinal)) inMailSection = true;
                else if (lower.StartsWith(">>>", StringComparison.Ordinal) && !lower.Contains("mail", StringComparison.Ordinal)) inMailSection = false;
                continue;
            }
            var (key, value) = pair;
            if (IsNullish(value)) { lastLabel = ModelText.Lowercased(key); continue; }

            var k = Normalize(key);
            switch (k)
            {
                case "username" or "login" or "account" or "accountname" or "steamlogin" or "steamaccount":
                    // A second login in the same file starts a second account.
                    if (sheet is { } current && current.Login.Length != 0) FlushSheet();
                    sheet = EnsureSheet(sheet, filename) with { Login = value };
                    break;
                case "nickname":
                    sheet = EnsureSheet(sheet, filename).AddField("Nickname", value, FieldKind.Text);
                    break;
                case "password" or "pass" or "pwd":
                {
                    var s = EnsureSheet(sheet, filename);
                    if (inMailSection || lastLabel.Contains("mail", StringComparison.Ordinal))
                    {
                        sheet = s.AddField("Email password", value, FieldKind.Secret);
                    }
                    else if (s.Password is null)
                    {
                        sheet = s with { Password = value };
                    }
                    else if (s.Login.Length != 0)
                    {
                        // Sellers may put each password before its login. A second
                        // password starts the next account unless this is Mail.
                        sheet = s;
                        FlushSheet();
                        sheet = EnsureSheet(null, filename) with { Password = value };
                    }
                    else
                    {
                        sheet = s.AddField("Password (extra)", value, FieldKind.Secret);
                    }
                    break;
                }
                case "steamid" or "steamid64" or "id64":
                    sheet = EnsureSheet(sheet, filename) with { SteamID = value };
                    break;
                case "sharedsecret":
                    sheet = EnsureSheet(sheet, filename) with { SharedSecret = value };
                    break;
                case "identitysecret":
                    sheet = EnsureSheet(sheet, filename) with { IdentitySecret = value };
                    break;
                case "rcode" or "revocationcode" or "revocation" or "recoverycode":
                    sheet = EnsureSheet(sheet, filename) with { RevocationCode = value };
                    break;
                case "deviceid":
                    sheet = EnsureSheet(sheet, filename) with { DeviceID = value };
                    break;
                case "steamcombine" or "steamauth" or "combine" or "auth":
                    if (ParseCombineLine(value) is { } c)
                    {
                        var s = EnsureSheet(sheet, filename);
                        if (s.Login.Length == 0) s = s with { Login = c.Login };
                        sheet = s.Merge(c);
                    }
                    break;
                case "apikey" or "api" or "steamapikey" or "webapikey":
                    sheet = EnsureSheet(sheet, filename).AddField("API key", value, FieldKind.Secret);
                    break;
                case "tradeoffer" or "tradeurl" or "tradelink" or "trade":
                    sheet = EnsureSheet(sheet, filename).AddField("Trade URL", value, FieldKind.Text);
                    break;
                case "profile" or "profileurl" or "link":
                    sheet = EnsureSheet(sheet, filename).AddField("Profile", value, FieldKind.Text);
                    break;
                // "e-mail" can never match (normalize removes "-"); kept as in the Swift original.
                case "email" or "mail" or "emailaddress" or "e-mail":
                    sheet = EnsureSheet(sheet, filename).AddField("Email", value, FieldKind.Text);
                    inMailSection = true;
                    break;
                case "phone" or "phonenumber" or "number" or "tel":
                    sheet = EnsureSheet(sheet, filename).AddField("Phone number", value, FieldKind.Text);
                    break;
                case "country" or "region" or "geo":
                    sheet = EnsureSheet(sheet, filename).AddField("Country", value, FieldKind.Text);
                    break;
                case "personaldata" or "personal" or "owner" or "name" or "fullname":
                    sheet = EnsureSheet(sheet, filename).AddField("Personal data", value, FieldKind.Text);
                    break;
                case "birthday" or "dob" or "birthdate":
                    sheet = EnsureSheet(sheet, filename).AddField("Birthday", value, FieldKind.Text);
                    break;
                case "steamcode" or "guardcode" or "code":
                    break; // one-time codes are useless later
                default:
                {
                    // Unknown label: keep it, unless it is clearly boilerplate (long
                    // prose before a colon, or a link to somewhere other than Steam).
                    var lowerValue = ModelText.Lowercased(value);
                    var isLink = lowerValue.StartsWith("http", StringComparison.Ordinal);
                    var keyCount = key.CharacterCount();
                    var redemptionRecord = keyCount <= 40 && RedemptionDetail(key) is not null;
                    if (!((keyCount <= 30 || redemptionRecord) && !(isLink && !lowerValue.Contains("steam", StringComparison.Ordinal)))) break;
                    sheet = EnsureSheet(sheet, filename).AddField(PrettyLabel(key), value);
                    break;
                }
            }
            lastLabel = ModelText.Lowercased(key);
        }
        FlushSheet();
        return Merge(results);
    }

    /// <summary>Combines records that share a login (case-insensitive), first one wins on conflicts.</summary>
    public static List<ImportedAccount> Merge(IEnumerable<ImportedAccount> accounts)
    {
        var @out = new List<ImportedAccount>();
        foreach (var acc in accounts)
        {
            if (acc.Login.Length == 0) continue;
            var i = @out.FindIndex(existing => SameIgnoringCase(existing.Login, acc.Login));
            if (i >= 0)
            {
                @out[i] = @out[i].Merge(acc);
            }
            else
            {
                @out.Add(acc);
            }
        }
        return @out;
    }

    // MARK: Line formats

    /// <summary><c>login:password:::shared:::identity[::::::steamid::::::tradeurl]</c></summary>
    public static ImportedAccount? ParseCombineLine(string line)
    {
        if (!line.Contains(":::", StringComparison.Ordinal)) return null;
        var parts = line.Split(":::").Select(ModelText.TrimmingWhitespaces).Where(part => part.Length != 0).ToList();
        if (parts.Count < 3) return null;
        var first = ModelText.Elements(parts[0]);
        var colon = first.IndexOf(":");
        if (colon < 0) return null;
        var login = ModelText.TrimmingWhitespaces(string.Concat(first.Take(colon)));
        var password = string.Concat(first.Skip(colon + 1));
        if (login.Length == 0 || ModelText.Elements(login).Contains(" ") || login.StartsWith('<')) return null;
        var acc = new ImportedAccount(login) { Password = password.Length == 0 ? null : password };
        var secrets = new List<string>();
        foreach (var p in parts.Skip(1))
        {
            if (LooksLikeSteamID(p)) acc = acc with { SteamID = p };
            else if (ModelText.Lowercased(p).StartsWith("http", StringComparison.Ordinal)) acc = acc.AddField(p.Contains("tradeoffer", StringComparison.Ordinal) ? "Trade URL" : "Link", p, FieldKind.Text);
            else if (LooksLikeSecret(p)) secrets.Add(p);
            else if (ModelText.Uppercased(p).StartsWith('R') && p.CharacterCount() <= 8) acc = acc with { RevocationCode = p };
        }
        if (secrets.Count < 2) return null;
        return acc with { SharedSecret = secrets[0], IdentitySecret = secrets[1] };
    }

    /// <summary><c>&lt;Key&gt;: value</c>, <c>Key: value</c>, <c>Key = value</c>. Rejects URLs and combine lines.</summary>
    internal static (string Key, string Value)? ParseKeyValue(string line)
    {
        if (ModelText.Lowercased(line).StartsWith("http", StringComparison.Ordinal)) return null;
        var characters = ModelText.Elements(line).ToArray();
        string[] key, value;
        int close;
        if (line.StartsWith('<') && (close = Array.IndexOf(characters, ">")) >= 0)
        {
            // `line.index(after: line.startIndex)..<close`: the first Character is skipped.
            key = characters[1..close];
            var rest = close + 1;
            while (rest < characters.Length && characters[rest] == " ") rest++;
            if (rest >= characters.Length || (characters[rest] != ":" && characters[rest] != "=")) return null;
            value = characters[(rest + 1)..];
        }
        else
        {
            var sep = Array.FindIndex(characters, c => c is ":" or "=");
            if (sep < 0) return null;
            key = characters[..sep];
            value = characters[(sep + 1)..];
            if (key.Length > 40 || key.Contains("/")) return null;
            // "login:pass:::secret" is a combine line, not "login" = "pass:::secret".
            if (line.Contains(":::", StringComparison.Ordinal) && !key.Contains(" ")) return null;
        }
        var k = ModelText.TrimmingWhitespaces(string.Concat(key));
        var v = ModelText.TrimmingWhitespaces(string.Concat(value));
        if (k.Length == 0) return null;
        return (k, v);
    }

    // MARK: Heuristics

    internal static string Normalize(string key)
    {
        var result = new StringBuilder(key.Length);
        foreach (var c in ModelText.Elements(ModelText.Lowercased(key)))
        {
            if (ModelText.IsLetter(c) || ModelText.IsNumber(c) || c == "-") _ = result.Append(c);
        }
        return result.Replace("-", "").ToString();
    }

    public static string PrettyLabel(string key)
    {
        var cleaned = ModelText.TrimmingWhitespaces(key.Replace("_", " ", StringComparison.Ordinal));
        var characters = ModelText.Elements(cleaned);
        if (characters.Count == 0) return "";
        return ModelText.Uppercased(characters[0]) + string.Concat(characters.Skip(1));
    }

    private static readonly string[] Nullish = ["", "null", "none", "n/a", "-", "nil", "нет"];

    public static bool IsNullish(string v) => Nullish.Contains(ModelText.Lowercased(v), StringComparer.Ordinal);

    private static readonly string[] SecretWords = ["pass", "secret", "key", "token", "cvv", "cvc", "card", "pin", "code", "iban", "account number", "ssn"];

    /// <summary>Swift's <c>kind(forLabel:)</c>. Secret-looking labels get the secret field kind so they are masked in the UI.</summary>
    public static FieldKind Kind(string label)
    {
        var l = ModelText.Lowercased(label);
        return SecretWords.Any(word => l.Contains(word, StringComparison.Ordinal)) ? FieldKind.Secret : FieldKind.Text;
    }

    internal static bool LooksLikeSteamID(string s)
    {
        var characters = ModelText.Elements(s);
        return characters.Count == 17 && s.StartsWith("7656", StringComparison.Ordinal) && characters.All(ModelText.IsNumber);
    }

    internal static bool LooksLikeSecret(string s)
    {
        var count = s.CharacterCount();
        if (count < 24 || count > 48 || SwiftBase64.Decode(s) is not { } d) return false;
        try { return d.Length == 20 || d.Length >= 16; }
        finally { CryptographicOperations.ZeroMemory(d); }
    }

    /// <summary>Text-like files only; binary data (images, archives) is left to the caller.</summary>
    internal static string? DecodeText(ReadOnlySpan<byte> data)
    {
        if (data.Length > 512 * 1024 || data.IsEmpty) return null;
        var head = data[..Math.Min(4096, data.Length)];
        // Binary files (images, archives) have NULs or lots of control bytes.
        if (head.Contains((byte)0)) return null;
        var control = 0;
        foreach (var b in head)
        {
            if (b < 0x20 && b != 0x09 && b != 0x0A && b != 0x0D) control++;
        }
        if (control * 20 > head.Length) return null;
        if (ModelText.DecodeUtf8(data) is { } s) return s;
        // `String(data:encoding: .windowsCP1251)`. Every byte has a mapping in Windows-1251 (0x98, which
        // Microsoft's table maps to U+0098, included), so this does not fail in practice.
        try { return WindowsCP1251.GetString(data); }
        catch (DecoderFallbackException) { return null; }
    }

    /// <summary>The code-page provider is used directly, so nothing global is registered.</summary>
    private static readonly Encoding WindowsCP1251 =
        CodePagesEncodingProvider.Instance.GetEncoding(1251, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)
        ?? throw new InvalidOperationException("Windows-1251 is not available.");

    /// <summary>
    /// A short single token, like a CD key or a wallet code, that means nothing alone
    /// but is worth keeping as a field when it sits in an account's folder.
    /// </summary>
    public static string? LoneValue(ReadOnlySpan<byte> data)
    {
        if (DecodeText(data) is not { } text) return null;
        var lines = SplitLines(text).Select(ModelText.TrimmingWhitespaces).Where(line => line.Length != 0).ToList();
        if (lines.Count != 1) return null;
        var count = lines[0].CharacterCount();
        if (!(count <= 120 && (!ModelText.Elements(lines[0]).Contains(" ") || count <= 40))) return null;
        return lines[0];
    }

    public static readonly ValueSet<string> ImageExtensions = ["png", "jpg", "jpeg", "gif", "webp", "heic", "bmp", "tiff"];

    private static ImportedAccount EnsureSheet(ImportedAccount? sheet, string filename) =>
        sheet ?? new ImportedAccount("") { Sources = [filename] };

    // MARK: Shared with AccountMerge

    /// <summary>
    /// <c>components(separatedBy: .newlines)</c>: splits on each newline character on its own, keeping empty
    /// pieces. "\r\n" is two separators here, as in Foundation, so it leaves an empty piece between them.
    /// </summary>
    internal static string[] SplitLines(string text) => text.Split(NewlineCharacters);

    /// <summary><c>CharacterSet.newlines</c>: U+000A-U+000D, U+0085, U+2028 and U+2029.</summary>
    private static readonly char[] NewlineCharacters = ['\n', '\u000B', '\u000C', '\r', '\u0085', '\u2028', '\u2029'];

    /// <summary>
    /// <c>a.caseInsensitiveCompare(b) == .orderedSame</c>. Foundation's comparison is not literal: canonically
    /// equivalent text compares equal ("é" precomposed and "e" plus U+0301), and case is ignored. Here both
    /// sides are decomposed (NFD) and compared with <see cref="StringComparison.OrdinalIgnoreCase"/>. Not
    /// reproduced: full case folding that changes length ("ß" against "SS" is unequal here). Text that is not
    /// valid Unicode (a lone surrogate) cannot be normalized and is compared as it is.
    /// </summary>
    internal static bool SameIgnoringCase(string a, string b) =>
        string.Equals(Decomposed(a), Decomposed(b), StringComparison.OrdinalIgnoreCase);

    private static string Decomposed(string text)
    {
        try { return text.Normalize(NormalizationForm.FormD); }
        catch (ArgumentException) { return text; }
    }

    /// <summary><c>SteamDetail.allCases.first { $0.isRedemption &amp;&amp; $0.matches(Field(label: label, value: ...)) }</c>.</summary>
    internal static SteamDetail? RedemptionDetail(string label)
    {
        // `matches` reads only the label, so the value of the probe field does not matter.
        var probe = new Field { Label = label, Value = "" };
        foreach (var detail in SwiftEnum.AllCases<SteamDetail>())
        {
            if (detail.IsRedemption() && detail.Matches(probe)) return detail;
        }
        return null;
    }

    /// <summary>
    /// The duplicate test of <c>ImportedAccount.addField</c> and <c>AccountMerge.fill</c> (the Swift code spells it
    /// out in both): a field with the same value, or, for an ordinary detail, the same label ignoring case, or,
    /// for a redeemed wallet code or game key, a field of the same kind whose code has the same fingerprint.
    /// </summary>
    internal static bool HasEquivalentField(IEnumerable<Field> fields, string label, string value)
    {
        var redemption = RedemptionDetail(label);
        return fields.Any(f =>
            f.Value == value || (redemption is null && SameIgnoringCase(f.Label, label)) ||
            (redemption is { } detail && detail.Matches(f) && WalletCode.Fingerprint(f.Value) == WalletCode.Fingerprint(value)));
    }
}
