using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/VaultModel.swift, "MARK: Attachments".
public sealed partial class VaultModel
{
    public void AddAttachments(Account account) => throw new NotImplementedException();

    public byte[]? AttachmentData(Attachment att) => throw new NotImplementedException();

    public void SaveAttachmentAs(Attachment att) => throw new NotImplementedException();

    public void RemoveAttachment(Attachment att, Account account) => throw new NotImplementedException();
}
