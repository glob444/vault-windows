using System.IO;
using System.Security.Cryptography;
using Vault.App.Design;
using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/VaultModel.swift, "MARK: Attachments".
public sealed partial class VaultModel
{
    public void AddAttachments(Account account)
    {
        ArgumentNullException.ThrowIfNull(account);
        Windows.Activate();
        var urls = FileDialogs.Open(PanelOwner(), new OpenFileOptions
        {
            Title = "Add attachment",
            CanChooseFiles = true,
            CanChooseDirectories = false,
            AllowsMultipleSelection = true,
        });
        // The key is read after the panel: the vault may have locked while it was open.
        if (urls.Count == 0 || Key is not { } key) return;
        var a = Accounts.FirstOrDefault(candidate => candidate.Id == account.Id) ?? account;
        foreach (var url in urls)
        {
            var name = Path.GetFileName(url);
            try
            {
                var data = VaultStore.ReadFile(url);
                var att = new Attachment { Filename = name, Label = Exporter.SplitPathExtension(name).Base, ByteCount = data.Length };
                Store.SaveAttachment(data, att.Id, key);
                a = a with { Attachments = a.Attachments.Add(att) };
            }
            catch (Exception error)
            {
                ErrorMessage = $"Could not attach {name}: {error.Message}";
            }
        }
        Update(a);
    }

    public byte[]? AttachmentData(Attachment att)
    {
        ArgumentNullException.ThrowIfNull(att);
        if (Key is not { } key) return null;
        try
        {
            return Store.LoadAttachment(att.Id, key);
        }
        catch (Exception error) when (IsFileError(error) || error is VaultStoreError or CryptographicException)
        {
            // Swift: try?
            return null;
        }
    }

    public void SaveAttachmentAs(Attachment att)
    {
        ArgumentNullException.ThrowIfNull(att);
        if (AttachmentData(att) is not { } data) return;
        Windows.Activate();
        if (FileDialogs.Save(PanelOwner(), new SaveFileOptions { FileName = att.Filename }) is not { } url) return;
        try
        {
            WriteFileAtomically(data, url);
        }
        catch (Exception error)
        {
            ErrorMessage = error.Message;
        }
    }

    /// <summary>
    /// <c>data.write(to: url, options: [.atomic])</c> for a file the user asked for, anywhere (a USB stick
    /// too): the bytes go to a temporary file in the same folder and are flushed, then that file takes the
    /// name, replacing a file that has it. The file gets the folder's ordinary permissions.
    /// </summary>
    internal static void WriteFileAtomically(ReadOnlySpan<byte> data, string url)
    {
        var staged = Path.Combine(ExchangeSupport.Parent(url), $".vault-save-{Guid.NewGuid():N}.tmp");
        var installed = false;
        try
        {
            using (var file = PlatformFiles.CreateExclusive(staged))
            {
                PlatformFiles.Write(file, data);
                PlatformFiles.Flush(file);
            }
            // A virus scanner may hold the new file for a moment.
            ExchangeSupport.RetryWhileBusy(2000, () => PlatformFiles.Rename(staged, url));
            installed = true;
        }
        finally
        {
            if (!installed) ExchangeSupport.TryRemoveItem(staged);
        }
    }

    public void RemoveAttachment(Attachment att, Account account)
    {
        ArgumentNullException.ThrowIfNull(att);
        ArgumentNullException.ThrowIfNull(account);
        var a = Accounts.FirstOrDefault(candidate => candidate.Id == account.Id) ?? account;
        a = a with { Attachments = a.Attachments.RemoveAll(candidate => candidate.Id == att.Id) };
        Update(a);
    }
}
