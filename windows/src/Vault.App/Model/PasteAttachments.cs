using Vault.App.Platform;
using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/PasteAttachments.swift. `struct PastedAttachment` is Platform/Pasteboard.cs
// (PastedAttachment.Read); `PasteAttachmentCatcher` is Views/PasteAttachmentCatcher.cs.
public sealed partial class VaultModel
{
    /// <summary>
    /// Saves pasted images and files as encrypted attachments of <paramref name="account"/>.
    /// Returns false, leaving the paste to the focused field, when there is
    /// nothing to attach or Vault is locked. Reads <see cref="Pasteboard"/> (Swift's default argument).
    /// </summary>
    public bool PasteAttachments(Account account) => PasteAttachments(Pasteboard, account);

    /// <summary>As <see cref="PasteAttachments(Account)"/>, from another pasteboard.</summary>
    public bool PasteAttachments(IPasteboard pasteboard, Account account) => throw new NotImplementedException();
}
