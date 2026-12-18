using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/VaultModel.swift, "MARK: Import" and "MARK: Import from SDA".
public sealed partial class VaultModel
{
    private SDAStore? pendingSDAStore;

    /// <summary>
    /// Files or folders in any format Vault understands (maFiles, seller text
    /// sheets, combine/auth lines). Folders are walked; images and lone keys in an
    /// account's folder are attached to it.
    /// </summary>
    public void ImportFiles() => throw new NotImplementedException();

    /// <summary>
    /// Files dragged onto the window or the system tray popover. <paramref name="paths"/> are the dropped
    /// files and folders (WPF's <c>DataFormats.FileDrop</c>; Swift receives NSItemProviders and loads
    /// their URLs asynchronously). Returns false when nothing in the drop is a file.
    /// </summary>
    public bool ImportDropped(IReadOnlyList<string> paths) => throw new NotImplementedException();

    private bool RouteRecoveryArchive(IReadOnlyList<string> urls) => throw new NotImplementedException();

    /// <summary>Kept for callers that only have maFiles; same engine.</summary>
    public void ImportMaFiles() => ImportFiles();

    public ImportSummary ImportMaFiles(IReadOnlyList<string> urls) => ImportFiles(urls);

    /// <summary>One folder's worth of parsed files, before folder-level attachment.</summary>
    private sealed class FolderScan
    {
        public List<ImportedAccount> Accounts { get; } = [];
        public List<(string Label, string Value)> LoneValues { get; } = [];
        public List<(string Name, byte[] Data)> Images { get; } = [];
    }

    public ImportSummary ImportFiles(IReadOnlyList<string> urls) => throw new NotImplementedException();

    /// <summary>Adds accounts from already-loaded maFile JSON (used by the SDA importer).</summary>
    public ImportSummary ImportMaFileData(IReadOnlyList<(string Name, byte[] Data)> files, ImportSummary? start = null) =>
        throw new NotImplementedException();

    /// <summary>Set when an SDA store needs a passkey; the passkey sheet reads it.</summary>
    public SDAStore? PendingSDAStore
    {
        get => pendingSDAStore;
        set => SetProperty(ref pendingSDAStore, value);
    }

    /// <summary>Whether Steam Desktop Authenticator's store is present on this PC.</summary>
    public bool SdaStoreDetected => throw new NotImplementedException();

    /// <summary>
    /// Opens the SDA store (default location, or a folder the user picks) and imports
    /// it. Encrypted stores are handed to the passkey sheet via <see cref="PendingSDAStore"/>.
    /// </summary>
    public void ImportFromSDA() => throw new NotImplementedException();

    /// <summary>
    /// Decrypts every entry with <paramref name="passkey"/> and imports. A wrong passkey fails every
    /// entry before the vault is touched.
    /// </summary>
    public ImportSummary ImportSDAStore(SDAStore store, string? passkey) => throw new NotImplementedException();
}
