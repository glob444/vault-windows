using System.Text;
using System.Text.Json;

namespace Vault.Core;

// Port of Sources/VaultCore/ArchiveRestore.swift.

/// <summary>Port of Swift's <c>enum VaultRecoveryError: Error, LocalizedError, Equatable</c>.</summary>
public sealed class VaultRecoveryError : Exception, IEquatable<VaultRecoveryError>
{
    public enum Case { InvalidArchive, ConfirmationRequired, AuthenticationRequired, Busy, KeyNotDeleted, RecoveryFailed }

    public Case Kind { get; }
    /// <summary>The payload of <c>.invalidArchive(reason)</c>; empty otherwise.</summary>
    public string Reason { get; }

    private VaultRecoveryError(Case kind, string reason = "") { Kind = kind; Reason = reason; }

    public static VaultRecoveryError InvalidArchive(string reason) => new(Case.InvalidArchive, reason);
    public static VaultRecoveryError ConfirmationRequired => new(Case.ConfirmationRequired);
    public static VaultRecoveryError AuthenticationRequired => new(Case.AuthenticationRequired);
    public static VaultRecoveryError Busy => new(Case.Busy);
    public static VaultRecoveryError KeyNotDeleted => new(Case.KeyNotDeleted);
    public static VaultRecoveryError RecoveryFailed => new(Case.RecoveryFailed);

    /// <summary>Swift's <c>errorDescription</c>.</summary>
    public override string Message => Kind switch
    {
        Case.InvalidArchive => $"Cannot restore this archive: {Reason}",
        Case.ConfirmationRequired => "Type the confirmation word before continuing.",
        Case.AuthenticationRequired => "Authenticate again to restore or reset Vault.",
        Case.Busy => "Close Vault's account browsers and wait for Steam operations to stop, then try again.",
        Case.KeyNotDeleted => "The old master key could not be removed. Vault was not reset.",
        _ => "Recovery could not finish. Keep the Vault folder and its dated recovery folders, then retry recovery.",
    };

    public bool Equals(VaultRecoveryError? other) => other is not null && other.Kind == Kind && string.Equals(other.Reason, Reason, StringComparison.Ordinal);
    public override bool Equals(object? obj) => Equals(obj as VaultRecoveryError);
    public override int GetHashCode() => HashCode.Combine(Kind, Reason);
    public static bool operator ==(VaultRecoveryError? left, VaultRecoveryError? right) => left is null ? right is null : left.Equals(right);
    public static bool operator !=(VaultRecoveryError? left, VaultRecoveryError? right) => !(left == right);
}

/// <summary>
/// A completely validated archive, held in memory until the user confirms.
/// Attachment names are metadata only; their on-disk paths use generated UUIDs.
/// </summary>
public sealed class ArchiveRestore
{
    public VaultDocument Document { get; }
    public ValueDictionary<Guid, ValueBytes> Attachments { get; }
    public DateTimeOffset ExportedAt { get; }

    /// <remarks>
    /// Throws <see cref="ExportError"/> for a file that is not an archive or does not open with the
    /// passphrase, <see cref="JsonException"/> for an authentic archive whose contents do not decode
    /// (Swift's <c>DecodingError</c>), and <see cref="VaultRecoveryError"/> for contents that cannot
    /// be restored.
    /// </remarks>
    public static ArchiveRestore Open(ReadOnlySpan<byte> data, string passphrase) =>
        new(Exporter.OpenArchive(data, passphrase));

    public ArchiveRestore(ExportBundle bundle)
    {
        if (!(bundle.Format == "vault-export" && bundle.Version == 1))
        {
            throw VaultRecoveryError.InvalidArchive("unsupported format or version.");
        }
        if (bundle.Accounts.IsEmpty) throw VaultRecoveryError.InvalidArchive("no accounts were exported.");
        // Whole seconds: the document must equal itself after a round trip through the store's ISO 8601 dates.
        var utcNow = DateTimeOffset.UtcNow;
        var now = new DateTimeOffset(utcNow.UtcTicks - (utcNow.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero);
        var document = new VaultDocument { Groups = [] };
        var attachments = new Dictionary<Guid, ValueBytes>();
        HashSet<string> logins = new(StringComparer.Ordinal), steamIDs = new(StringComparer.Ordinal);
        foreach (var exported in bundle.Accounts)
        {
            var login = ModelText.Lowercased(exported.Login.TrimmingWhitespaceAndNewlines());
            if (login.Length != 0 && !logins.Add(login))
            {
                throw VaultRecoveryError.InvalidArchive($"duplicate login {exported.Login}.");
            }
            var account = new Account
            {
                DisplayName = exported.DisplayName, Login = exported.Login,
                Password = exported.Password, SteamID = exported.SteamID,
                Archived = exported.Archived, Fields = exported.Fields, Notes = exported.Notes,
                CreatedAt = now, UpdatedAt = now,
            };
            if (exported.Fields.Select(field => field.Id).Distinct().Count() != exported.Fields.Count)
            {
                throw VaultRecoveryError.InvalidArchive($"duplicate fields for {exported.Login}.");
            }
            if (exported.Group is { } name)
            {
                if (document.Groups.FirstOrDefault(candidate => candidate.Name == name) is { } existing)
                {
                    account = account with { GroupID = existing.Id };
                }
                else
                {
                    var group = new Group { Name = name, ColorHex = "#5E5CE6" };
                    document = document with { Groups = document.Groups.Add(group) };
                    account = account with { GroupID = group.Id };
                }
            }
            if (exported.MaFileJSON is { } raw)
            {
                MaFile ma;
                try { ma = MaFile.Parse(Utf8.GetBytes(raw)); }
                catch (JsonException) { throw VaultRecoveryError.InvalidArchive($"unreadable Steam Guard data for {exported.Login}."); }
                if (!(ModelText.Lowercased(ma.AccountName.TrimmingWhitespaceAndNewlines()) == login
                      && SwiftBase64.Decode(ma.SharedSecret) is { Length: > 0 }
                      && SwiftBase64.Decode(ma.IdentitySecret) is { Length: > 0 }
                      && (exported.SteamID is null || ma.SteamID is null || exported.SteamID == ma.SteamID)))
                {
                    throw VaultRecoveryError.InvalidArchive($"Steam Guard identity or secrets do not match {exported.Login}.");
                }
                account = account with
                {
                    SteamID = exported.SteamID ?? ma.SteamID,
                    GuardSecrets = new GuardSecrets
                    {
                        SharedSecret = ma.SharedSecret, IdentitySecret = ma.IdentitySecret,
                        RevocationCode = ma.RevocationCode, DeviceID = ma.DeviceID, MaFileJSON = raw,
                    },
                };
            }
            if (account.SteamID is { Length: > 0 } steamID && !steamIDs.Add(steamID))
            {
                throw VaultRecoveryError.InvalidArchive($"duplicate SteamID {steamID}.");
            }
            foreach (var exportedAttachment in exported.Attachments)
            {
                if (SwiftBase64.Decode(exportedAttachment.Base64) is not { } data)
                {
                    throw VaultRecoveryError.InvalidArchive($"invalid attachment {exportedAttachment.Filename}.");
                }
                var attachment = new Attachment
                {
                    Filename = exportedAttachment.Filename, Label = exportedAttachment.Label,
                    ByteCount = data.Length, AddedAt = now,
                };
                account = account with { Attachments = account.Attachments.Add(attachment) };
                attachments[attachment.Id] = new ValueBytes(data);
            }
            document = document with { Accounts = document.Accounts.Add(account) };
        }
        Document = document;
        Attachments = attachments.ToValueDictionary();
        ExportedAt = bundle.ExportedAt;
    }

    internal void Save(VaultStore store, SymmetricKey key)
    {
        foreach (var (id, data) in Attachments) store.SaveAttachment(data.AsSpan(), id, key);
        store.Save(Document, key);
        store.SaveHistory(new HistoryDocument(), key);
        Verify(store, key);
    }

    internal void Verify(VaultStore store, SymmetricKey key)
    {
        if (!(store.Load(key) == Document && store.LoadHistory(key) == new HistoryDocument()))
        {
            throw VaultStoreError.WriteVerificationFailed;
        }
        foreach (var (id, bytes) in Attachments)
        {
            if (!store.LoadAttachment(id, key).AsSpan().SequenceEqual(bytes.AsSpan())) throw VaultStoreError.WriteVerificationFailed;
        }
    }

    /// <summary><c>Data(raw.utf8)</c>: UTF-8 without a byte-order mark.</summary>
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
}
