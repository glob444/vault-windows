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
    /// read, list, write nor run anything in it. Ordinary programs of the user are not affected.
    /// Use it on the folder that holds the vault: a low-integrity process may otherwise <i>read</i>
    /// every file its user may read.
    /// <para>On a folder the label reaches everything already inside (at once) and everything
    /// created inside later (by inheritance), however it is created: also a file created with its
    /// own access list (<see cref="CreateExclusive"/> with <c>currentUserOnly</c>), and it stays on a
    /// file through <see cref="Rename"/>, <see cref="CreateHardLink"/>, <see cref="Exchange"/> and
    /// <see cref="RestrictToCurrentUser"/>. What it does <b>not</b> reach is a file or folder that
    /// is <i>moved</i> into the tree from outside: Windows keeps the labels of what it moves. Call
    /// this on such an item after the move, or create it inside the tree in the first place.</para>
    /// <para>Does nothing (and costs one read) when <paramref name="path"/> already carries exactly
    /// this label as its own, so it can be called at every start. Do not use it on a folder that a
    /// browser's own sandboxed processes must reach; where such a folder lies inside the tree, take
    /// it out again with <see cref="AllowLowIntegrityReads"/>. Refuses a link.</para>
    /// </summary>
    public static void DenyLowIntegrityAccess(string path)
    {
        using (var handle = OpenForSecurity(path, PlatformNative.ReadControl, refuseLinks: true))
        {
            var directory = (Attributes(handle) & PlatformNative.FileAttributeDirectory) != 0;
            if (ReadLabel(handle) is { Inherited: false, DeniesLowIntegrity: true, Level: MediumIntegrity, AppliesToItself: true } label && label.ReachesContent == directory) return;
        }
        // NR = no read up, NW = no write up, NX = no execute up; ME = medium integrity.
        SetMandatoryLabel(path, "(ML;{0};NRNWNX;;;ME)");
    }

    /// <summary>
    /// Takes a folder (or file) out of the protection that <see cref="DenyLowIntegrityAccess"/> on a
    /// folder above hands down: gives <paramref name="path"/>, as its own label, what every item
    /// without a label has anyway (medium integrity, no write up), inherited by everything inside.
    /// Low-integrity processes can read there again, as far as the access list lets them, and still
    /// cannot write. An item's own label wins over the one handed down, in whichever order the two
    /// calls are made (tested).
    /// <para>Its one use is the folder with the Chrome profiles inside Vault's data folder: Chrome's
    /// own sandboxed processes run at low integrity or below and must reach the profile. Does
    /// nothing when <paramref name="path"/> already carries exactly this label as its own. Refuses a
    /// link.</para>
    /// </summary>
    public static void AllowLowIntegrityReads(string path)
    {
        using (var handle = OpenForSecurity(path, PlatformNative.ReadControl, refuseLinks: true))
        {
            var directory = (Attributes(handle) & PlatformNative.FileAttributeDirectory) != 0;
            if (ReadLabel(handle) is { Inherited: false, Policy: NoWriteUp, Level: MediumIntegrity, AppliesToItself: true } label && label.ReachesContent == directory) return;
        }
        SetMandatoryLabel(path, "(ML;{0};NW;;;ME)");
    }

    /// <summary>
    /// True when a low-integrity process can neither read, write nor run the file or folder at
    /// <paramref name="path"/> itself: it carries a label of medium integrity or higher that says
    /// so, whether set on it or inherited. A link is never protected (its target decides). Throws
    /// when the path does not exist.
    /// </summary>
    public static bool IsLowIntegrityAccessDenied(string path)
    {
        using var handle = OpenForSecurity(path, PlatformNative.ReadControl, refuseLinks: false);
        if ((Attributes(handle) & PlatformNative.FileAttributeReparsePoint) != 0) return false;
        return ReadLabel(handle) is { AppliesToItself: true, DeniesLowIntegrity: true, Level: >= MediumIntegrity };
    }

    /// <summary>
    /// Lets a child that runs with a restricted token (<see cref="SandboxedProcessOptions.RestrictedToken"/>)
    /// read and run what is in <paramref name="path"/> (a file, or a folder with everything inside,
    /// now and later). Such a child can otherwise open nothing in the user's profile; it can write
    /// nowhere, and nothing here changes that.
    /// <para>The entry that is added names the Users group, read and execute: it is the one
    /// identity that passes both checks Windows makes for such a child (see
    /// <see cref="SandboxedProcess"/>). So the other accounts of this PC can read the item too, as
    /// they can read everything under <c>Program Files</c>: use it only on what is not secret (the
    /// helper's scripts, node.exe), never on the folder that holds the vault.</para>
    /// <para>Does nothing when the Users group can already read the item and what is inside it, as
    /// under <c>Program Files</c>, where the user could not change the access list anyway. Existing
    /// entries are kept. Refuses a link. <see cref="PlatformException.IsAccessDenied"/> when an
    /// entry is needed and the user may not change the access list.</para>
    /// </summary>
    public static void AllowRestrictedAccess(string path)
    {
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        using (var probe = OpenForSecurity(path, PlatformNative.ReadControl, refuseLinks: true))
        {
            // No access list at all already means "everyone, everything".
            if (ReadAccessList(probe) is not { DiscretionaryAcl: { } current }) return;
            if (GrantsReadAndExecute(current, users, (Attributes(probe) & PlatformNative.FileAttributeDirectory) != 0)) return;
        }
        using var handle = OpenForSecurity(path, PlatformNative.ReadControl | PlatformNative.WriteDac, refuseLinks: true);
        var directory = (Attributes(handle) & PlatformNative.FileAttributeDirectory) != 0;
        if (ReadAccessList(handle) is not { DiscretionaryAcl: { } existing }) return;
        var inheritance = directory ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit : InheritanceFlags.None;
        var list = new DiscretionaryAcl(directory, isDS: false, existing);
        list.AddAccess(AccessControlType.Allow, users, FileReadAndExecute, inheritance, PropagationFlags.None);
        var bytes = new byte[list.BinaryLength];
        list.GetBinaryForm(bytes, 0);
        fixed (byte* acl = bytes)
        {
            // Without the "protected"/"unprotected" flags the list keeps inheriting, or not, as before.
            var error = PlatformNative.SetSecurityInfo(handle, PlatformNative.SeFileObject, PlatformNative.DaclSecurityInformation, 0, 0, (nint)acl, 0);
            if (error != 0) throw new PlatformException("SetSecurityInfo", (int)error);
        }
    }

    /// <summary>Read and execute for a file or folder: FILE_GENERIC_READ | FILE_GENERIC_EXECUTE.</summary>
    private const int FileReadAndExecute = 0x1200A9;

    /// <summary>
    /// True when the allow entries for <paramref name="identity"/> give read and execute on the
    /// item itself and, for a folder, are handed down to the files and to the folders inside.
    /// </summary>
    private static bool GrantsReadAndExecute(RawAcl list, SecurityIdentifier identity, bool directory)
    {
        int self = 0, files = 0, folders = 0;
        foreach (var entry in list)
        {
            if (entry is not CommonAce { AceType: AceType.AccessAllowed } allowed || !allowed.SecurityIdentifier.Equals(identity)) continue;
            var mask = SpecificFileRights(allowed.AccessMask);
            if ((allowed.AceFlags & AceFlags.InheritOnly) == 0) self |= mask;
            if ((allowed.AceFlags & AceFlags.ObjectInherit) != 0) files |= mask;
            if ((allowed.AceFlags & AceFlags.ContainerInherit) != 0) folders |= mask;
        }
        if ((self & FileReadAndExecute) != FileReadAndExecute) return false;
        return !directory || ((files & FileReadAndExecute) == FileReadAndExecute && (folders & FileReadAndExecute) == FileReadAndExecute);
    }

    /// <summary>An access mask with the generic rights (as inheritable entries often carry them) spelled out for files.</summary>
    private static int SpecificFileRights(int mask)
    {
        var rights = mask & 0x00FFFFFF;
        if ((mask & unchecked((int)0x80000000)) != 0) rights |= 0x120089; // GENERIC_READ
        if ((mask & 0x40000000) != 0) rights |= 0x120116;               // GENERIC_WRITE
        if ((mask & 0x20000000) != 0) rights |= 0x1200A0;               // GENERIC_EXECUTE
        if ((mask & 0x10000000) != 0) rights |= FileAllAccess;          // GENERIC_ALL
        return rights;
    }

    private const int MediumIntegrity = 0x2000;

    /// <summary>The rules of a label: what a process of a lower integrity level may not do.</summary>
    private const int NoWriteUp = 1, NoReadUp = 2, NoExecuteUp = 4;

    /// <summary>The mandatory label of a file or folder, as far as this class cares.</summary>
    /// <param name="Level">The integrity level: 0x1000 low, 0x2000 medium, 0x3000 high, 0x4000 system.</param>
    /// <param name="Policy">The rules: <see cref="NoWriteUp"/>, <see cref="NoReadUp"/>, <see cref="NoExecuteUp"/>.</param>
    /// <param name="Inherited">The label came from the folder above.</param>
    /// <param name="AppliesToItself">The label is in force on the item (not only handed down to its content).</param>
    /// <param name="ReachesContent">The label is handed down to both the files and the folders inside.</param>
    private sealed record MandatoryLabel(int Level, int Policy, bool Inherited, bool AppliesToItself, bool ReachesContent)
    {
        /// <summary>No read up, no write up and no execute up are all set.</summary>
        public bool DeniesLowIntegrity => Policy == (NoWriteUp | NoReadUp | NoExecuteUp);
    }

    /// <summary>Reads the mandatory label; null when the item has none (Windows then treats it as medium, readable from below).</summary>
    private static MandatoryLabel? ReadLabel(SafeFileHandle handle)
    {
        var error = PlatformNative.GetSecurityInfo(handle, PlatformNative.SeFileObject, PlatformNative.LabelSecurityInformation, null, null, null, null,
            out var descriptor);
        using (descriptor)
        {
            if (error != 0) throw new PlatformException("GetSecurityInfo", (int)error);
            if (descriptor.IsInvalid) return null;
            if (!PlatformNative.ConvertSecurityDescriptorToStringSecurityDescriptorW(descriptor.DangerousGetHandle(), 1, PlatformNative.LabelSecurityInformation,
                    out var text, 0))
            {
                var failure = Marshal.GetLastPInvokeError();
                text.Dispose();
                throw new PlatformException("ConvertSecurityDescriptorToStringSecurityDescriptor", failure);
            }
            using (text)
            {
                // "S:(ML;OICI;NRNWNX;;;ME)", with "ID" among the flags when inherited. Windows keeps one label per
                // item: setting one replaces what was there, the inherited one included (tested).
                var sddl = Marshal.PtrToStringUni(text.DangerousGetHandle()) ?? "";
                var start = sddl.IndexOf("(ML;", StringComparison.Ordinal);
                if (start < 0) return null;
                var parts = sddl[(start + 1)..sddl.IndexOf(')', start)].Split(';');
                if (parts.Length < 6) return null;
                // Flags and rights are runs of two-letter names.
                var flags = parts[1].Chunk(2).Select(pair => new string(pair)).ToHashSet(StringComparer.Ordinal);
                var rights = parts[2];
                var level = parts[5] switch
                {
                    "LW" => 0x1000,
                    "ME" => MediumIntegrity,
                    "MP" => 0x2100,
                    "HI" => 0x3000,
                    "SI" => 0x4000,
                    // S-1-16-<level>
                    var sid when sid.StartsWith("S-1-16-", StringComparison.Ordinal) && int.TryParse(sid.AsSpan(7), System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out var value) => value,
                    _ => 0,
                };
                // Rights are either the three names or, when Windows knows no name, a hexadecimal mask (NW 1, NR 2, NX 4).
                int policy;
                if (rights.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                {
                    policy = int.TryParse(rights.AsSpan(2), System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out var mask)
                        ? mask & (NoWriteUp | NoReadUp | NoExecuteUp) : 0;
                }
                else
                {
                    var names = rights.Chunk(2).Select(pair => new string(pair)).ToHashSet(StringComparer.Ordinal);
                    policy = (names.Contains("NW") ? NoWriteUp : 0) | (names.Contains("NR") ? NoReadUp : 0) | (names.Contains("NX") ? NoExecuteUp : 0);
                }
                return new MandatoryLabel(level, policy, Inherited: flags.Contains("ID"), AppliesToItself: !flags.Contains("IO"),
                    ReachesContent: flags.Contains("OI") && flags.Contains("CI"));
            }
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
