using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Vault.Core;

// Owner checks and access lists: the replacement for the uid and mode bits of POSIX.
internal static unsafe partial class PlatformFiles
{
    private const int FileAllAccess = 0x1F01FF;

    private sealed record CurrentUserSids(SecurityIdentifier User, SecurityIdentifier Owner);

    // The identity of this process does not change while it runs (Vault never impersonates).
    private static readonly Lazy<CurrentUserSids> currentUser = new(() =>
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new PlatformException("GetTokenInformation", PlatformNative.ErrorNotFound);
        return new CurrentUserSids(user, identity.Owner ?? user);
    });

    /// <summary>The current user's security identifier in its text form (<c>S-1-5-21-...</c>).</summary>
    internal static string CurrentUserSid => currentUser.Value.User.Value;

    /// <summary>The current user's security identifier in its binary form.</summary>
    internal static byte[] CurrentUserSidBytes()
    {
        var sid = currentUser.Value.User;
        var bytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(bytes, 0);
        return bytes;
    }

    /// <summary>
    /// <c>st_uid == getuid()</c>: true when the file or folder at <paramref name="path"/> (the path
    /// itself, never the target of a link) is owned by the current user. When Vault runs elevated,
    /// Windows makes the Administrators group the owner of what it creates; that owner is accepted
    /// too, and only then. Throws when the path does not exist or its owner cannot be read.
    /// </summary>
    public static bool IsOwnedByCurrentUser(string path)
    {
        using var handle = OpenForSecurity(path, PlatformNative.ReadControl, refuseLinks: false);
        nint owner = 0;
        var error = PlatformNative.GetSecurityInfo(handle, PlatformNative.SeFileObject, PlatformNative.OwnerSecurityInformation, &owner, null, null, null,
            out var descriptor);
        using (descriptor)
        {
            if (error != 0) throw new PlatformException("GetSecurityInfo", (int)error);
            if (owner == 0) return false;
            var sid = new SecurityIdentifier(owner);
            var mine = currentUser.Value;
            return sid.Equals(mine.User) || sid.Equals(mine.Owner);
        }
    }

    /// <summary>
    /// <c>chmod 0600</c> (file) or <c>0700</c> (folder): replaces the access list of
    /// <paramref name="path"/> with one that grants full control to the current user and to nobody
    /// else, and stops it from inheriting entries from the parent folder. SYSTEM and Administrators
    /// are deliberately not added. On a folder the entry is inherited by everything inside it, now
    /// and later. Does nothing when the list already is exactly that. Refuses a link
    /// (<see cref="PlatformNative.ErrorReparsePointEncountered"/>) instead of changing its target.
    /// </summary>
    public static void RestrictToCurrentUser(string path)
    {
        using var handle = OpenForSecurity(path, PlatformNative.ReadControl | PlatformNative.WriteDac, refuseLinks: true);
        var directory = (Attributes(handle) & PlatformNative.FileAttributeDirectory) != 0;
        if (ReadAccessList(handle) is { } current && IsExactlyOwnerOnly(current, directory)) return;
        using var descriptor = OwnerOnlyDescriptor(directory);
        if (!PlatformNative.GetSecurityDescriptorDacl(descriptor.DangerousGetHandle(), out var present, out var dacl, out _) || present == 0 || dacl == 0)
            throw PlatformException.FromLastError("GetSecurityDescriptorDacl");
        var error = PlatformNative.SetSecurityInfo(handle, PlatformNative.SeFileObject,
            PlatformNative.DaclSecurityInformation | PlatformNative.ProtectedDaclSecurityInformation, 0, 0, dacl, 0);
        if (error != 0) throw new PlatformException("SetSecurityInfo", (int)error);
    }

    /// <summary>
    /// The check that replaces <c>mode == 0600</c>: true when the access list of
    /// <paramref name="path"/> exists and every entry in it, inherited ones included, grants access
    /// to the current user and to nobody else. A link is never restricted. Throws when the path
    /// does not exist.
    /// </summary>
    public static bool IsRestrictedToCurrentUser(string path)
    {
        using var handle = OpenForSecurity(path, PlatformNative.ReadControl, refuseLinks: false);
        if ((Attributes(handle) & PlatformNative.FileAttributeReparsePoint) != 0) return false;
        return ReadAccessList(handle) is { } descriptor && IsOwnerOnly(descriptor);
    }

    /// <summary>
    /// Lets a low-integrity process (the sandboxed helper) create and change files in
    /// <paramref name="path"/>, normally a scratch folder: sets the "low" mandatory label, inherited
    /// by everything inside. Without it a low-integrity process can write nowhere in the user's
    /// profile. The access list still decides who may write; this only removes the integrity barrier.
    /// Refuses a link.
    /// </summary>
    public static void AllowLowIntegrityWrites(string path) =>
        // ML = mandatory label, NW = no write up, LW = low integrity.
        SetMandatoryLabel(path, "(ML;{0};NW;;;LW)");

    /// <summary>
    /// Keeps low-integrity processes out of <paramref name="path"/> altogether: they can neither
    /// read, list, write nor run anything in it, now or later (the label is inherited). Ordinary
    /// programs of the user are not affected. Use it on the folder that holds the vault, because a
    /// low-integrity process may otherwise <i>read</i> every file its user may read. Do not use it
    /// on a folder that a browser's own sandboxed processes must reach. Refuses a link.
    /// </summary>
    public static void DenyLowIntegrityAccess(string path) =>
        // NR = no read up, NW = no write up, NX = no execute up; ME = medium integrity.
        SetMandatoryLabel(path, "(ML;{0};NRNWNX;;;ME)");

    /// <summary>
    /// Lets a child that runs with a restricted token (<see cref="SandboxedProcessOptions.RestrictedToken"/>)
    /// read and run what is in <paramref name="path"/>, and with <paramref name="write"/> also create,
    /// change and delete there. Such a child can otherwise open nothing in the user's profile. The
    /// entry is added to the existing access list (inherited by everything inside a folder) and
    /// names the special "RESTRICTED" identity, which only restricted tokens carry: nobody else
    /// gains anything. Adding it twice changes nothing. Refuses a link. Never use it on the folder
    /// that holds the vault.
    /// </summary>
    public static void AllowRestrictedAccess(string path, bool write = false)
    {
        using var handle = OpenForSecurity(path, PlatformNative.ReadControl | PlatformNative.WriteDac, refuseLinks: true);
        var directory = (Attributes(handle) & PlatformNative.FileAttributeDirectory) != 0;
        // No access list at all already means "everyone, everything".
        if (ReadAccessList(handle) is not { DiscretionaryAcl: { } existing }) return;
        // Read and execute (0x1200A9); with write: modify (0x1301BF).
        var mask = write ? 0x1301BF : 0x1200A9;
        var inheritance = directory ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit : InheritanceFlags.None;
        var list = new DiscretionaryAcl(directory, isDS: false, existing);
        list.AddAccess(AccessControlType.Allow, new SecurityIdentifier(WellKnownSidType.RestrictedCodeSid, null), mask, inheritance, PropagationFlags.None);
        var bytes = new byte[list.BinaryLength];
        list.GetBinaryForm(bytes, 0);
        fixed (byte* acl = bytes)
        {
            // Without the "protected"/"unprotected" flags the list keeps inheriting, or not, as before.
            var error = PlatformNative.SetSecurityInfo(handle, PlatformNative.SeFileObject, PlatformNative.DaclSecurityInformation, 0, 0, (nint)acl, 0);
            if (error != 0) throw new PlatformException("SetSecurityInfo", (int)error);
        }
    }

    private static void SetMandatoryLabel(string path, string entryFormat)
    {
        using var handle = OpenForSecurity(path, PlatformNative.ReadControl | PlatformNative.WriteOwner, refuseLinks: true);
        var directory = (Attributes(handle) & PlatformNative.FileAttributeDirectory) != 0;
        // OICI = inherited by the files and folders inside.
        using var descriptor = DescriptorFromSddl("S:" + string.Format(System.Globalization.CultureInfo.InvariantCulture, entryFormat, directory ? "OICI" : ""));
        if (!PlatformNative.GetSecurityDescriptorSacl(descriptor.DangerousGetHandle(), out var present, out var sacl, out _) || present == 0 || sacl == 0)
            throw PlatformException.FromLastError("GetSecurityDescriptorSacl");
        var error = PlatformNative.SetSecurityInfo(handle, PlatformNative.SeFileObject, PlatformNative.LabelSecurityInformation, 0, 0, 0, sacl);
        if (error != 0) throw new PlatformException("SetSecurityInfo", (int)error);
    }

    /// <summary>A security descriptor whose access list names the current user alone.</summary>
    private static SafeLocalMemoryHandle OwnerOnlyDescriptor(bool directory) =>
        // D:P = protected access list; A = allow; OICI = inherited by files and folders inside; FA = full control.
        DescriptorFromSddl(directory ? $"D:P(A;OICI;FA;;;{CurrentUserSid})" : $"D:P(A;;FA;;;{CurrentUserSid})");

    private static SafeLocalMemoryHandle DescriptorFromSddl(string sddl)
    {
        if (!PlatformNative.ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out var descriptor, 0))
        {
            var error = Marshal.GetLastPInvokeError();
            descriptor.Dispose();
            throw new PlatformException("ConvertStringSecurityDescriptorToSecurityDescriptor", error);
        }
        return descriptor;
    }

    /// <summary>Opens the path itself (a link is not followed) to read or change its security.</summary>
    private static SafeFileHandle OpenForSecurity(string path, uint access, bool refuseLinks)
    {
        var handle = PlatformNative.CreateFileW(PlatformNative.ExtendedPath(path), access, PlatformNative.FileShareAll, null, PlatformNative.OpenExisting,
            PlatformNative.FileFlagBackupSemantics | PlatformNative.FileFlagOpenReparsePoint, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new PlatformException("CreateFile", error);
        }
        try
        {
            if (refuseLinks && (Attributes(handle) & PlatformNative.FileAttributeReparsePoint) != 0)
                throw new PlatformException("OpenForSecurity", PlatformNative.ErrorReparsePointEncountered);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static RawSecurityDescriptor? ReadAccessList(SafeFileHandle handle)
    {
        var error = PlatformNative.GetSecurityInfo(handle, PlatformNative.SeFileObject, PlatformNative.DaclSecurityInformation, null, null, null, null,
            out var descriptor);
        using (descriptor)
        {
            if (error != 0) throw new PlatformException("GetSecurityInfo", (int)error);
            if (descriptor.IsInvalid) return null;
            var length = (int)PlatformNative.GetSecurityDescriptorLength(descriptor.DangerousGetHandle());
            var bytes = new byte[length];
            Marshal.Copy(descriptor.DangerousGetHandle(), bytes, 0, length);
            return new RawSecurityDescriptor(bytes, 0);
        }
    }

    private static bool IsOwnerOnly(RawSecurityDescriptor descriptor)
    {
        var list = descriptor.DiscretionaryAcl;
        // No list at all means "everyone, everything"; an empty list means "nobody".
        if ((descriptor.ControlFlags & ControlFlags.DiscretionaryAclPresent) == 0 || list is null || list.Count == 0) return false;
        var user = currentUser.Value.User;
        foreach (var entry in list)
        {
            if (entry is not CommonAce { AceType: AceType.AccessAllowed } allowed || !allowed.SecurityIdentifier.Equals(user)) return false;
        }
        return true;
    }

    private static bool IsExactlyOwnerOnly(RawSecurityDescriptor descriptor, bool directory)
    {
        if ((descriptor.ControlFlags & ControlFlags.DiscretionaryAclProtected) == 0 || !IsOwnerOnly(descriptor)) return false;
        var list = descriptor.DiscretionaryAcl!;
        if (list.Count != 1 || list[0] is not CommonAce entry) return false;
        var expected = directory ? AceFlags.ObjectInherit | AceFlags.ContainerInherit : AceFlags.None;
        return entry.AccessMask == FileAllAccess && entry.AceFlags == expected;
    }
}
