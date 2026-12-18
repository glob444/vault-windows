using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vault.Core;

// Port of Sources/VaultCore/CustomerLedger.swift.

/// <summary>
/// One person you deal with: who they are, how to reach them, what you know
/// about them, and screenshots. Not a Steam account Vault signs in to.
/// </summary>
[JsonConverter(typeof(CustomerConverter))]
public sealed record Customer
{
    [JsonPropertyName("id")] public Guid Id { get; init; } = Guid.NewGuid();
    [JsonPropertyName("name")] public required string Name { get; init; }
    /// <summary>SteamID64 or a profile link, as typed.</summary>
    [JsonPropertyName("steam")] public string Steam { get; init; } = "";
    [JsonPropertyName("discord")] public string Discord { get; init; } = "";
    /// <summary>Comma-separated, e.g. "vip, repeat buyer". Kept as typed so editing never fights the cursor.</summary>
    [JsonPropertyName("tags")] public string Tags { get; init; } = "";
    [JsonPropertyName("fields")] public ValueList<Field> Fields { get; init; } = ValueList<Field>.Empty;
    [JsonPropertyName("notes")] public string Notes { get; init; } = "";
    [JsonPropertyName("attachments")] public ValueList<Attachment> Attachments { get; init; } = ValueList<Attachment>.Empty;
    /// <summary>Other Steam accounts the same person uses.</summary>
    [JsonPropertyName("alts")] public ValueList<AltAccount> Alts { get; init; } = ValueList<AltAccount>.Empty;
    [JsonPropertyName("createdAt")] public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    [JsonPropertyName("updatedAt")] public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;

    [JsonIgnore]
    public string DisplayName
    {
        get
        {
            var trimmed = Name.TrimmingWhitespaceAndNewlines();
            return trimmed.Length == 0 ? "Unnamed customer" : trimmed;
        }
    }

    [JsonIgnore]
    public ValueList<string> TagList =>
        ModelText.Split(Tags, ",").Select(ModelText.TrimmingWhitespaces).Where(tag => tag.Length != 0).ToValueList();

    /// <summary>
    /// Every word of the query has to be somewhere in what was typed about the customer,
    /// case-insensitive. A Steam ID in any form also finds the customer whose main account,
    /// alt, trade link, details or context name the same account in another form.
    /// </summary>
    public bool Matches(string query)
    {
        var q = query.TrimmingWhitespaceAndNewlines();
        if (q.Length == 0) return true;
        ValueSet<string>? mentioned = null;
        bool NamesSteamAccount(string text)
        {
            var wanted = SteamIdentity.Keys(text, bareAccountNumber: true);
            if (wanted.IsEmpty) return false;
            mentioned ??= MentionedSteamKeys;
            return !wanted.IsDisjoint(mentioned);
        }
        List<string> haystack =
        [
            Name, Steam, Discord, Tags, Notes, .. Fields.Select(field => field.Value), .. Attachments.Select(attachment => attachment.Label),
            .. Alts.SelectMany(alt => new[] { alt.Note, alt.Steam }),
        ];
        var folded = haystack.ConvertAll(CustomerText.Folded);
        return CustomerText.Words(q).All(word =>
        {
            var wanted = CustomerText.Folded(word);
            return (wanted.Length != 0 && folded.Exists(text => text.Contains(wanted, StringComparison.Ordinal))) || NamesSteamAccount(word);
        });
    }

    /// <summary>
    /// The Steam accounts this person is: main, alts and trade links. Two customers
    /// sharing one of these are linked. Other details and the context are left out,
    /// so a middleman or a scammer named in the notes never links two people.
    /// </summary>
    [JsonIgnore]
    public ValueSet<string> SteamKeys
    {
        get
        {
            var keys = SteamIdentity.Keys(Steam, bareAccountNumber: true);
            foreach (var alt in Alts) keys = keys.Union(SteamIdentity.Keys(alt.Steam, bareAccountNumber: true));
            foreach (var detail in Fields)
            {
                if (ModelText.Lowercased(detail.Label).Contains("trade", StringComparison.Ordinal)) keys = keys.Union(SteamIdentity.Keys(detail.Value));
            }
            return keys;
        }
    }

    /// <summary>Every Steam account named anywhere on the customer, for search.</summary>
    private ValueSet<string> MentionedSteamKeys
    {
        get
        {
            var keys = SteamKeys;
            foreach (var text in Fields.Select(detail => detail.Value).Append(Notes)) keys = keys.Union(SteamIdentity.Keys(text));
            return keys;
        }
    }

    /// <summary>Opens the Steam field in a browser: any form of Steam ID becomes its profile link.</summary>
    [JsonIgnore] public Uri? SteamProfileURL => SteamIdentity.ProfileURL(Steam);

    /// <summary>Extra details a customer can get beyond Steam, Discord and tags.</summary>
    public static readonly ValueList<string> DetailPresets = ["Telegram", "Trade URL", "Wallet address", "IP address"];

    /// <summary>Never prints what was typed about the person (a record's generated <c>ToString</c> would).</summary>
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"<Customer: {Id.UuidString()}>");
}

/// <summary>
/// Swift's hand-written <c>init(from:)</c>: missing keys get defaults, so a ledger written by a later
/// Vault still opens. <c>createdAt</c> falls back to 1970 and <c>updatedAt</c> to <c>createdAt</c>, which is why
/// this is a converter and not <c>[SwiftDefault]</c>. Encoding is the synthesized one: every key.
/// </summary>
internal sealed class CustomerConverter : JsonConverter<Customer>
{
    public override Customer Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var c = ModelJson.KeyedContainer(ref reader, nameof(Customer));
        var id = ModelJson.Decode<Guid>(c, "id", options);
        var name = ModelJson.DecodeIfPresent<string>(c, "name", options) ?? "";
        var steam = ModelJson.DecodeIfPresent<string>(c, "steam", options) ?? "";
        var discord = ModelJson.DecodeIfPresent<string>(c, "discord", options) ?? "";
        var tags = ModelJson.DecodeIfPresent<string>(c, "tags", options) ?? "";
        var fields = ModelJson.DecodeIfPresent<ValueList<Field>>(c, "fields", options) ?? ValueList<Field>.Empty;
        var notes = ModelJson.DecodeIfPresent<string>(c, "notes", options) ?? "";
        var attachments = ModelJson.DecodeIfPresent<ValueList<Attachment>>(c, "attachments", options) ?? ValueList<Attachment>.Empty;
        var alts = ModelJson.DecodeIfPresent<ValueList<AltAccount>>(c, "alts", options) ?? ValueList<AltAccount>.Empty;
        var createdAt = ModelJson.DecodeIfPresentValue<DateTimeOffset>(c, "createdAt", options) ?? DateTimeOffset.UnixEpoch;
        var updatedAt = ModelJson.DecodeIfPresentValue<DateTimeOffset>(c, "updatedAt", options) ?? createdAt;
        return new Customer
        {
            Id = id, Name = name, Steam = steam, Discord = discord, Tags = tags, Fields = fields, Notes = notes,
            Attachments = attachments, Alts = alts, CreatedAt = createdAt, UpdatedAt = updatedAt,
        };
    }

    public override void Write(Utf8JsonWriter writer, Customer value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        ModelJson.Encode(writer, "id", value.Id, options);
        ModelJson.Encode(writer, "name", value.Name, options);
        ModelJson.Encode(writer, "steam", value.Steam, options);
        ModelJson.Encode(writer, "discord", value.Discord, options);
        ModelJson.Encode(writer, "tags", value.Tags, options);
        ModelJson.Encode(writer, "fields", value.Fields, options);
        ModelJson.Encode(writer, "notes", value.Notes, options);
        ModelJson.Encode(writer, "attachments", value.Attachments, options);
        ModelJson.Encode(writer, "alts", value.Alts, options);
        ModelJson.Encode(writer, "createdAt", value.CreatedAt, options);
        ModelJson.Encode(writer, "updatedAt", value.UpdatedAt, options);
        writer.WriteEndObject();
    }
}

/// <summary>Another Steam account the customer uses.</summary>
public sealed record AltAccount
{
    [JsonPropertyName("id")] [SwiftDefault] public Guid Id { get; init; } = Guid.NewGuid();
    /// <summary>What it is, e.g. "trade bot". Shown where a detail's label goes.</summary>
    [JsonPropertyName("note")] [SwiftDefault] public string Note { get; init; } = "";
    /// <summary>SteamID64 or a profile link, as typed.</summary>
    [JsonPropertyName("steam")] [SwiftDefault] public string Steam { get; init; } = "";
}

/// <summary>
/// The customer ledger: its own sealed file (customers.bin) beside vault.bin,
/// with screenshots in customer-files/. Kept out of VaultDocument so account
/// saves, restores and the account attachment purge never touch it.
/// </summary>
public sealed record CustomerLedger
{
    [JsonPropertyName("version")] [SwiftDefault] public int Version { get; init; } = 1;
    [JsonPropertyName("customers")] [SwiftDefault] public ValueList<Customer> Customers { get; init; } = ValueList<Customer>.Empty;

    [JsonIgnore] public ValueSet<Guid> FileIDs => Customers.SelectMany(customer => customer.Attachments).Select(attachment => attachment.Id).ToValueSet();

    /// <summary>
    /// Other customers who share a Steam account with this one, whichever side lists it
    /// as an alt, so the link shows on both of them.
    /// </summary>
    public ValueList<Customer> LinkedCustomers(Guid id)
    {
        var index = Customers.FirstIndex(customer => customer.Id == id);
        if (index < 0) return ValueList<Customer>.Empty;
        var mine = Customers[index].SteamKeys;
        if (mine.IsEmpty) return ValueList<Customer>.Empty;
        return Customers.Filter(customer => customer.Id != id && !customer.SteamKeys.IsDisjoint(mine));
    }
}

/// <summary>Swift string behaviour that <see cref="Customer.Matches"/> depends on.</summary>
internal static class CustomerText
{
    /// <summary><c>split(whereSeparator: \.isWhitespace)</c>: the pieces between whitespace Characters; empty pieces are omitted.</summary>
    public static List<string> Words(string text)
    {
        var words = new List<string>();
        var current = new StringBuilder();
        foreach (var element in ModelText.Elements(text))
        {
            if (!ModelText.IsWhitespace(element))
            {
                _ = current.Append(element);
                continue;
            }
            if (current.Length > 0) words.Add(current.ToString());
            _ = current.Clear();
        }
        if (current.Length > 0) words.Add(current.ToString());
        return words;
    }

    /// <summary>
    /// The form in which <c>range(of:options: [.caseInsensitive, .diacriticInsensitive])</c> compares text:
    /// each character without its accents and without regard to case, so that "zoe" is found in "Zoë".
    /// Foundation does this character by character: a character that decomposes into a base and
    /// combining marks counts as its base, free-standing combining marks are skipped, and everything
    /// else (a Korean syllable, for example) stays whole. Case is folded with .NET's invariant
    /// mapping (upper, then lower), which is the simple Unicode case folding; Foundation's table may
    /// differ for a few rare letters.
    /// </summary>
    public static string Folded(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.IsAscii)
            {
                _ = result.Append((char)rune.Value);
                continue;
            }
            if (IsMark(rune)) continue;
            var original = rune.ToString();
            string decomposed;
            try { decomposed = original.Normalize(NormalizationForm.FormD); }
            catch (ArgumentException) { decomposed = original; } // not valid Unicode (a lone surrogate): compared as it is
            var stripped = false;
            foreach (var part in decomposed.EnumerateRunes()) stripped |= IsMark(part);
            if (!stripped)
            {
                _ = result.Append(original);
                continue;
            }
            foreach (var part in decomposed.EnumerateRunes())
            {
                if (!IsMark(part)) _ = result.Append(part.ToString());
            }
        }
        return result.ToString().ToUpperInvariant().ToLowerInvariant();
    }

    /// <summary>Unicode general category M*: Foundation's "non-base" characters.</summary>
    private static bool IsMark(Rune rune) =>
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;
}

public sealed partial class VaultStore
{
    public string CustomersURL => Path.Combine(Directory, "customers.bin");
    public string CustomerFilesDirectory => Path.Combine(Directory, "customer-files");

    /// <summary>
    /// No file yet means an empty ledger. A file that exists but does not open throws,
    /// so the caller can refuse to save over it.
    /// </summary>
    public CustomerLedger LoadCustomers(SymmetricKey key)
    {
        if (!FileExists(CustomersURL)) return new CustomerLedger();
        return Decode<CustomerLedger>(Open(ReadFile(CustomersURL), key));
    }

    /// <summary>
    /// The ledger saves on every keystroke, so it keeps at most one backup per
    /// <paramref name="backupEvery"/> (10 minutes by default): the 10 backups then reach back hours,
    /// not ten keystrokes. <paramref name="forceBackup"/> takes one now, before a removal.
    /// </summary>
    /// <param name="now">Swift's <c>now: Date = Date()</c>: null means the current time.</param>
    public void SaveCustomers(CustomerLedger ledger, SymmetricKey key, bool forceBackup = false,
                              double backupEvery = 600, DateTimeOffset? now = null)
    {
        var time = now ?? DateTimeOffset.UtcNow;
        var sealedBytes = SealJson(ledger, key);
        IReadOnlyList<string> obsolete = [];
        if (FileExists(CustomersURL))
        {
            var due = forceBackup || (LatestCustomersBackup() is not { } latest || (time - latest).TotalSeconds >= backupEvery);
            if (due) obsolete = BackUp(CustomersURL, keeping: 10);
        }
        WriteAtomically(sealedBytes, CustomersURL);
        foreach (var old in obsolete) TryRemoveItem(old);
    }

    /// <summary>When the newest customers-&lt;date&gt;.bin backup was taken, if there is one.</summary>
    internal DateTimeOffset? LatestCustomersBackup()
    {
        var prefix = Path.GetFileNameWithoutExtension(CustomersURL) + "-";
        List<string> names;
        try
        {
            names = [.. System.IO.Directory.EnumerateFileSystemEntries(BackupsDirectory).Select(url => Path.GetFileName(url))];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            names = [];
        }
        DateTimeOffset? latest = null;
        foreach (var name in names)
        {
            if (BackupDate(name, prefix) is { } date && (latest is null || date > latest)) latest = date;
        }
        return latest;
    }

    public void SaveCustomerFile(ReadOnlySpan<byte> data, Guid id, SymmetricKey key) =>
        WriteAtomically(Seal(data, key), CustomerFileURL(id));

    public byte[] LoadCustomerFile(Guid id, SymmetricKey key) =>
        Open(ReadFile(CustomerFileURL(id)), key);

    public void DeleteCustomerFile(Guid id)
    {
        var url = CustomerFileURL(id);
        if (FileExists(url)) AtomicFileWriter.RemoveItem(url);
    }

    private string CustomerFileURL(Guid id) => Path.Combine(CustomerFilesDirectory, id.UuidString() + ".bin");
}
