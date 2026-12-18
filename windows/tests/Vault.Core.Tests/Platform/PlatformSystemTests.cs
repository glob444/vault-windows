using System.ComponentModel;
using Vault.Core;

namespace Vault.Core.Tests;

public sealed class PlatformSystemTests
{
    [Fact]
    public void ClipboardSequenceNumberNeverGoesBackwards()
    {
        // The clipboard belongs to whoever sits at this PC: the test only looks at the counter.
        var first = PlatformSystem.ClipboardSequenceNumber();
        var second = PlatformSystem.ClipboardSequenceNumber();
        Assert.True(second >= first);
        Assert.True(PlatformNative.GetClipboardSequenceNumber() >= second);
    }

    [Fact]
    public void TimeSinceLastInputIsNullOrNoLongerThanThePcHasBeenOn()
    {
        var before = Environment.TickCount64;
        var idle = PlatformSystem.MillisecondsSinceLastInput();
        if (idle is null) return; // no desktop attached (a service session): Windows cannot tell
        Assert.InRange(idle.Value, 0, uint.MaxValue);
        // Up to 49.7 days after start the value cannot exceed the uptime (plus a tick of rounding).
        if (before < uint.MaxValue) Assert.InRange(idle.Value, 0, Environment.TickCount64 + 16);
    }

    [Fact]
    public void DriveKindTellsBuiltInDisksFromNetworkSharesAndMissingDrives()
    {
        Assert.Equal(DriveKind.Fixed, PlatformSystem.GetDriveKind(Environment.SystemDirectory));
        var systemRoot = Path.GetPathRoot(Environment.SystemDirectory)!;
        Assert.Equal(DriveKind.Fixed, PlatformSystem.GetDriveKind(systemRoot));
        Assert.Equal(DriveKind.Fixed, PlatformSystem.GetDriveKind(Path.Combine(systemRoot, "no such folder " + Guid.NewGuid().ToString("N"), "file.txt")));
        Assert.Equal(DriveKind.Fixed, PlatformSystem.GetDriveKind(@"\\?\" + Environment.SystemDirectory));
        Assert.Equal(PlatformSystem.GetDriveKind(Environment.CurrentDirectory), PlatformSystem.GetDriveKind("relative.txt"));
        // The system and temporary volumes can be written; a drive that does not exist is not "read-only" (it is not offered anyway).
        Assert.False(PlatformSystem.IsReadOnlyVolume(Environment.SystemDirectory));
        Assert.False(PlatformSystem.IsReadOnlyVolume(Path.GetTempPath()));
        var unused = Enumerable.Range('D', 23).Select(letter => (char)letter + @":\").FirstOrDefault(root => !Directory.Exists(root));
        if (unused is not null) Assert.False(PlatformSystem.IsReadOnlyVolume(unused));

        // A share is recognised by how it is written; nothing is contacted.
        Assert.Equal(DriveKind.Network, PlatformSystem.GetDriveKind(@"\\server.invalid\share\folder\file.txt"));
        Assert.Equal(DriveKind.Network, PlatformSystem.GetDriveKind(@"\\server.invalid\share"));
        Assert.Equal(DriveKind.Network, PlatformSystem.GetDriveKind(@"\\?\UNC\server.invalid\share\file.txt"));

        var used = DriveInfo.GetDrives().Select(drive => char.ToUpperInvariant(drive.Name[0])).ToHashSet();
        var free = Enumerable.Range('D', 23).Select(letter => (char)letter).FirstOrDefault(letter => !used.Contains(letter));
        if (free != default) Assert.Equal(DriveKind.Unknown, PlatformSystem.GetDriveKind(free + @":\folder\file.txt"));

        Assert.Throws<ArgumentException>(() => PlatformSystem.GetDriveKind(""));
        Assert.Throws<ArgumentNullException>(() => PlatformSystem.GetDriveKind(null!));

        // Every drive this PC has gets an answer that agrees with what Windows calls it.
        foreach (var drive in DriveInfo.GetDrives())
        {
            var kind = PlatformSystem.GetDriveKind(drive.Name);
            switch (drive.DriveType)
            {
                case DriveType.Network: Assert.Equal(DriveKind.Network, kind); break;
                case DriveType.Removable: Assert.Equal(DriveKind.Removable, kind); break;
                case DriveType.CDRom: Assert.Equal(DriveKind.Optical, kind); break;
                case DriveType.Ram: Assert.Equal(DriveKind.RamDisk, kind); break;
                case DriveType.Fixed: Assert.Contains(kind, new[] { DriveKind.Fixed, DriveKind.Removable }); break; // a USB disk is "fixed" to Windows
                default: Assert.Equal(DriveKind.Unknown, kind); break;
            }
        }
    }

    [Fact]
    public void PlatformExceptionCarriesTheWindowsCodeAndNamesTheOperationOnly()
    {
        var denied = new PlatformException("CreateFile", 5);
        Assert.IsAssignableFrom<Win32Exception>(denied);
        Assert.Equal(5, denied.NativeErrorCode);
        Assert.Equal("CreateFile", denied.Operation);
        Assert.True(denied.IsAccessDenied);
        Assert.False(denied.IsNotFound);
        Assert.Contains("CreateFile", denied.Message, StringComparison.Ordinal);
        Assert.Contains("5", denied.Message, StringComparison.Ordinal);
        Assert.Equal(new Win32Exception(5).Message + " (CreateFile, Windows error 5)", denied.Message);

        Assert.True(new PlatformException("x", 2).IsNotFound);
        Assert.True(new PlatformException("x", 3).IsNotFound);
        Assert.True(new PlatformException("x", 1168).IsNotFound);
        Assert.True(new PlatformException("x", 80).IsAlreadyExists);
        Assert.True(new PlatformException("x", 183).IsAlreadyExists);
        Assert.True(new PlatformException("x", 32).IsSharingViolation);
        Assert.True(new PlatformException("x", 33).IsSharingViolation);
        Assert.True(new PlatformException("x", 17).IsNotSameVolume);
        var plain = new PlatformException("x", 87);
        Assert.False(plain.IsNotFound || plain.IsAlreadyExists || plain.IsAccessDenied || plain.IsSharingViolation || plain.IsNotSameVolume);

        // A real failure: the path is in neither the message nor the operation.
        var name = "vault-secret-name-" + Guid.NewGuid().ToString("N");
        var missing = Assert.Throws<PlatformException>(() => PlatformFiles.DeleteFile(Path.Combine(Path.GetTempPath(), name)));
        Assert.True(missing.IsNotFound);
        Assert.DoesNotContain(name, missing.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(name, missing.ToString(), StringComparison.Ordinal);
    }
}
