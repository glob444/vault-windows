using System.IO;
using Vault.Core;

namespace Vault.App;

// Windows additions with no Swift source: the two duties Windows puts on whoever opens the vault's folder.
// Fully written; nothing to port here. See PORTING.md, "App architecture", "Start-up and shutdown".

public sealed partial class VaultModel
{
    /// <summary>The folder with the Chrome profiles and the browser extension: <c>&lt;store folder&gt;\Browser</c>.</summary>
    public string BrowserDirectory => Path.Combine(Store.Directory, "Browser");

    /// <summary>
    /// Finishes or undoes a recovery that a crash or power cut interrupted. <b>Call it immediately before
    /// every <see cref="VaultStorage.Open"/> and <c>TestVaultStorage.Open</c></b>; App also calls it once at
    /// start. Does nothing in the normal case. Throws <see cref="VaultRecoveryError"/> (RecoveryFailed) when
    /// the folders could not be put right: show its message and do not open the store.
    /// </summary>
    public static VaultRecovery.RepairResult RepairInterruptedExchange(VaultStore store, string accountsDirectory) =>
        new VaultRecovery(store, accountsDirectory).RepairInterruptedExchange();

    /// <summary><see cref="RepairInterruptedExchange(VaultStore, string)"/> for this model's store.</summary>
    public VaultRecovery.RepairResult RepairInterruptedExchange() => RepairInterruptedExchange(Store, AccountsDirectory);

    /// <summary>
    /// Keeps low-integrity processes (the confined helper, a browser's sandboxed processes) out of the store
    /// folder, and lets them read the folder with the Chrome profiles. Does nothing while the store folder
    /// does not exist; costs two reads when everything is already labelled.
    /// <para><b>Call it</b> (1) right after the store folder was created or found (the end of
    /// <c>ApplyOpenedStore</c>; App also calls it at start), (2) right after <see cref="BrowserDirectory"/> was
    /// created, and (3) immediately before starting a helper process or a browser. Throws
    /// <see cref="PlatformException"/> when Windows refused: then do not start the helper or browser.</para>
    /// </summary>
    public void ProtectDataFolder() => ProtectDataFolder(Store.Directory, BrowserDirectory);

    /// <summary><see cref="ProtectDataFolder()"/> for a store that has no model yet (the test app's storage).</summary>
    public static void ProtectDataFolder(string dataFolder, string browserFolder)
    {
        ArgumentException.ThrowIfNullOrEmpty(dataFolder);
        ArgumentException.ThrowIfNullOrEmpty(browserFolder);
        if (!Directory.Exists(dataFolder)) return;
        PlatformFiles.DenyLowIntegrityAccess(dataFolder);
        if (Directory.Exists(browserFolder)) PlatformFiles.AllowLowIntegrityReads(browserFolder);
    }

    /// <summary>
    /// Call after moving a file or folder into the store folder from outside it (a restored backup, a file
    /// imported by moving): Windows keeps the labels of what it moves, so the item arrives unprotected.
    /// Not needed for anything created or copied inside the store folder.
    /// </summary>
    public static void ProtectMovedItem(string path) => PlatformFiles.DenyLowIntegrityAccess(path);
}
