using System.Globalization;
using Vault.App.Platform;
using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/PasteAttachments.swift. `struct PastedAttachment` is Platform/Pasteboard.cs
// (PastedAttachment.Read); `PasteAttachmentCatcher` is Views/PasteAttachmentCatcher.xaml(.cs).
public sealed partial class VaultModel
{
    /// <summary>
    /// Saves pasted images and files as encrypted attachments of <paramref name="account"/>.
    /// Returns false, leaving the paste to the focused field, when there is
    /// nothing to attach or Vault is locked. Reads <see cref="Pasteboard"/> (Swift's default argument).
    /// </summary>
    public bool PasteAttachments(Account account) => PasteAttachments(Pasteboard, account);

    /// <summary>As <see cref="PasteAttachments(Account)"/>, from another pasteboard.</summary>
    public bool PasteAttachments(IPasteboard pasteboard, Account account)
    {
        ArgumentNullException.ThrowIfNull(pasteboard);
        ArgumentNullException.ThrowIfNull(account);
        if (!Unlocked || Key is not { } key) return false;
        var items = PastedAttachment.Read(pasteboard);
        if (items.Count == 0) return false;
        var a = Accounts.FirstOrDefault(candidate => candidate.Id == account.Id) ?? account;
        var added = new List<string>();
        foreach (var item in items)
        {
            var name = Exporter.SplitPathExtension(item.Filename).Base;
            var att = new Attachment { Filename = item.Filename, Label = name, ByteCount = item.Data.Length };
            try
            {
                Store.SaveAttachment(item.Data, att.Id, key);
                a = a with { Attachments = a.Attachments.Add(att) };
                added.Add(item.Filename);
            }
            catch (Exception error)
            {
                ErrorMessage = $"Could not attach {item.Filename}: {error.Message}";
            }
        }
        if (added.Count == 0) return true;
        Update(a);
        StatusMessage = added.Count == 1
            ? $"Attached {added[0]}"
            : string.Create(CultureInfo.InvariantCulture, $"Attached {added.Count} files");
        return true;
    }
}
