using System.Globalization;
using System.IO;
using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/VaultModel.swift, "MARK: Export".
public sealed partial class VaultModel
{
    /// <summary>External, removable volumes such as a flash drive: the root folders of writable removable drives ("E:\").</summary>
    public ValueList<string> ExternalVolumes
    {
        get
        {
            // Swift filters the mounted volumes by "not internal, or removable, or ejectable", not read-only,
            // and under /Volumes. Here: the drives Windows or the disk itself calls removable (a USB stick or
            // disk, a memory card) that hold a medium. A card reader without a card is not ready and is left out.
            DriveInfo[] drives;
            try { drives = DriveInfo.GetDrives(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return ValueList<string>.Empty; }
            var volumes = new List<string>();
            foreach (var drive in drives)
            {
                var root = drive.Name;
                if (PlatformSystem.GetDriveKind(root) != DriveKind.Removable) continue;
                if (!drive.IsReady) continue;
                // Swift's volumeIsReadOnly: a write-protected stick or card is not offered.
                if (PlatformSystem.IsReadOnlyVolume(root)) continue;
                volumes.Add(root);
            }
            return volumes.ToValueList();
        }
    }

    /// <summary>The drive's label, or its root ("E:\") when it has none.</summary>
    public string VolumeName(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        // Swift: (try? url.resourceValues(forKeys: [.volumeNameKey]).volumeName) ?? url.lastPathComponent
        try
        {
            if (Path.GetPathRoot(Path.GetFullPath(url)) is { Length: > 0 } root)
            {
                var label = new DriveInfo(root).VolumeLabel;
                return label.Length != 0 ? label : root;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException or System.Security.SecurityException)
        {
            // A network share or a drive that is gone has no label to read.
        }
        return LastPathComponent(url);
    }

    /// <summary>
    /// Swift returns <c>Result&lt;URL, Error&gt;</c>: here the path written, or the exception that Swift
    /// would have put in <c>.failure</c>. Exactly one of the two is non-null.
    /// </summary>
    public (string? Url, Exception? Error) Export(ValueList<Account> accounts, string destination, ExportFormat format,
        bool includeAttachments)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        if (Key is not { } key || Document is not { } document) return (null, ExportError.NothingToExport);
        try
        {
            var url = new Exporter(Store, key).Export(document, accounts, destination, format, includeAttachments);
            StatusMessage = string.Create(CultureInfo.InvariantCulture, $"Exported {accounts.Count} to {VolumeName(destination)}");
            return (url, null);
        }
        catch (Exception error)
        {
            return (null, error);
        }
    }

    /// <summary>
    /// <c>url.lastPathComponent</c> of a file path: the last name in it, also when the path ends with a
    /// separator; a drive root is its own last component ("E:\").
    /// </summary>
    private static string LastPathComponent(string url)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(url));
        return name.Length != 0 ? name : url;
    }
}
