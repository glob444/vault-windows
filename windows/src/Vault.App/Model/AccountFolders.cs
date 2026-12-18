using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/AccountFolders.swift. `final class FolderWatcher` is Platform/FolderWatcher.cs.

/// <summary>
/// Per-account drop folders: %USERPROFILE%\Vault Accounts\&lt;login&gt;\.
///
/// The folder is an inbox, not a second copy of the vault. Vault watches the
/// tree and pulls anything placed in an account's folder into the encrypted
/// store: a maFile becomes the Guard secrets, text files become fields, images
/// and everything else become attachments. Once a file is safely inside, the
/// plaintext original is removed so secrets do not linger on disk. A new folder
/// with files in it becomes a new account named after the folder.
/// </summary>
public sealed partial class VaultModel
{
    public static string AccountsRoot => throw new NotImplementedException();

    /// <summary>Only stable account identifiers name inboxes; display names are not identities.</summary>
    public static string FolderName(Account account) => throw new NotImplementedException();

    public string Folder(Account account) => throw new NotImplementedException();

    public ValueList<Account> AccountsMatchingFolder(string name) => throw new NotImplementedException();

    /// <summary>Called only after the renamed account has been persisted successfully.</summary>
    public void MoveFolderAfterLoginChange(Account old, Account @new) => throw new NotImplementedException();

    public void OpenFolder(Account account) => throw new NotImplementedException();

    public void OpenAccountsFolder() => throw new NotImplementedException();

    /// <summary>Every active account gets a folder once the root exists.</summary>
    private void CreateMissingFolders() => throw new NotImplementedException();

    public void StartFolderWatcher() => throw new NotImplementedException();

    public void StopFolderWatcher() => throw new NotImplementedException();

    /// <summary>Debounced: File Explorer writes a pasted file in several steps.</summary>
    public void ScheduleFolderScan(double after = 1.5) => throw new NotImplementedException();

    public void ScanAccountFolders() => throw new NotImplementedException();

    /// <summary>
    /// Pulls each file into the encrypted store before removing its original.
    /// Kept files are reported and excluded from automatic retries this session.
    /// </summary>
    public string? Absorb(IReadOnlyList<string> files, string folderName, Account? into) => throw new NotImplementedException();
}
