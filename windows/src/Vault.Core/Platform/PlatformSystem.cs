using System.Runtime.InteropServices;

namespace Vault.Core;

/// <summary>What kind of drive a path is on.</summary>
internal enum DriveKind
{
    /// <summary>Windows could not tell (for example the drive does not exist).</summary>
    Unknown,
    /// <summary>A disk built into the PC, or one that looks like it (see README.md).</summary>
    Fixed,
    /// <summary>A drive the user can unplug or eject: USB stick or disk, memory card, FireWire disk, floppy.</summary>
    Removable,
    /// <summary>A network share, mapped to a letter or named as <c>\\server\share</c>.</summary>
    Network,
    /// <summary>A CD, DVD or Blu-ray drive.</summary>
    Optical,
    /// <summary>A RAM disk.</summary>
    RamDisk,
}

/// <summary>Small system queries that replace AppKit and Foundation calls. See README.md.</summary>
internal static unsafe class PlatformSystem
{
    /// <summary>
    /// <c>NSPasteboard.changeCount</c>: a number that changes every time the clipboard's content
    /// changes, by any program. 0 when this process has no access to a clipboard at all.
    /// </summary>
    public static uint ClipboardSequenceNumber() => PlatformNative.GetClipboardSequenceNumber();

    /// <summary>
    /// How long ago, in milliseconds, the user last pressed a key or moved the mouse in this
    /// session; null when Windows cannot tell (a process without a desktop). Wraps after 49.7 days
    /// without input.
    /// </summary>
    public static long? MillisecondsSinceLastInput()
    {
        var info = new PlatformNative.LastInputInfo { Size = (uint)sizeof(PlatformNative.LastInputInfo) };
        if (!PlatformNative.GetLastInputInfo(&info)) return null;
        // Both values are the 32-bit tick count, which wraps; the unsigned difference is right across a wrap.
        return unchecked((uint)Environment.TickCount64 - info.Time);
    }

    /// <summary>
    /// Whether the volume a path is on cannot be written (a write-protected stick or card, a mounted image):
    /// macOS's <c>volumeIsReadOnly</c>. False when the volume cannot be asked.
    /// </summary>
    public static bool IsReadOnlyVolume(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var full = Path.GetFullPath(path);
        var buffer = stackalloc char[full.Length + 8];
        var root = PlatformNative.GetVolumePathNameW(full, buffer, (uint)full.Length + 8) ? new string(buffer) : Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root)) return false;
        if (!Path.EndsInDirectorySeparator(root)) root += Path.DirectorySeparatorChar;
        uint flags = 0;
        return PlatformNative.GetVolumeInformationW(root, null, 0, null, null, &flags, null, 0) && (flags & PlatformNative.FileReadOnlyVolume) != 0;
    }

    /// <summary>
    /// The kind of drive that holds <paramref name="path"/> (which need not exist). The replacement
    /// for the <c>volumeIsInternal</c> / <c>volumeIsRemovable</c> / <c>volumeIsEjectable</c> keys.
    /// Never throws for a missing or unreadable drive: that is <see cref="DriveKind.Unknown"/>.
    /// </summary>
    public static DriveKind GetDriveKind(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return DriveKind.Network;
        if (full.StartsWith(@"\\", StringComparison.Ordinal) && !full.StartsWith(@"\\?\", StringComparison.Ordinal) && !full.StartsWith(@"\\.\", StringComparison.Ordinal))
            return DriveKind.Network;

        // The volume a path is on is not always its drive letter: a volume can be mounted in a folder.
        var buffer = stackalloc char[full.Length + 8];
        var root = PlatformNative.GetVolumePathNameW(full, buffer, (uint)full.Length + 8) ? new string(buffer) : Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root)) return DriveKind.Unknown;
        if (!Path.EndsInDirectorySeparator(root)) root += Path.DirectorySeparatorChar;
        switch (PlatformNative.GetDriveTypeW(root))
        {
            case PlatformNative.DriveRemovable: return DriveKind.Removable;
            case PlatformNative.DriveRemote: return DriveKind.Network;
            case PlatformNative.DriveCdRom: return DriveKind.Optical;
            case PlatformNative.DriveRamDisk: return DriveKind.RamDisk;
            case PlatformNative.DriveFixed: return IsExternalDisk(root) ? DriveKind.Removable : DriveKind.Fixed;
            default: return DriveKind.Unknown;
        }
    }

    /// <summary>
    /// Windows calls a USB hard disk "fixed". Ask the disk itself how it is attached: USB, FireWire
    /// and memory-card buses mean the user can unplug it.
    /// </summary>
    private static bool IsExternalDisk(string root)
    {
        // "\\.\C:" or "\\?\Volume{...}" (no trailing separator) opens the volume itself. Access 0
        // is enough to ask about the device and needs no administrator rights.
        var trimmed = Path.TrimEndingDirectorySeparator(root);
        var device = root.StartsWith(@"\\?\", StringComparison.Ordinal) ? root.TrimEnd(Path.DirectorySeparatorChar)
            : trimmed.Length == 2 && trimmed[1] == ':' ? @"\\.\" + trimmed
            : null;
        if (device is null) return false; // a volume mounted in a folder: not looked into further
        using var volume = PlatformNative.CreateFileW(device, 0, PlatformNative.FileShareRead | PlatformNative.FileShareWrite, null, PlatformNative.OpenExisting, 0, 0);
        if (volume.IsInvalid) return false;
        var query = new PlatformNative.StoragePropertyQuery(); // StorageDeviceProperty, PropertyStandardQuery
        var answer = stackalloc byte[1024];
        if (!PlatformNative.DeviceIoControl(volume, PlatformNative.IoctlStorageQueryProperty, &query, (uint)sizeof(PlatformNative.StoragePropertyQuery),
                answer, 1024, out var returned, 0) || returned < sizeof(PlatformNative.StorageDeviceDescriptor))
            return false;
        var descriptor = (PlatformNative.StorageDeviceDescriptor*)answer;
        const int busUsb = 7, bus1394 = 4, busSd = 12, busMmc = 13;
        return descriptor->RemovableMedia != 0 || descriptor->BusType is busUsb or bus1394 or busSd or busMmc;
    }
}
