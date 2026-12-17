using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Vault.Core;

/// <summary>What a path names, looking at the path itself and never through a link (<c>lstat</c>).</summary>
internal enum PathKind
{
    /// <summary>Nothing has this name (or a folder on the way to it is missing).</summary>
    Missing,
    /// <summary>A plain file. A file with several hard links is still a plain file.</summary>
    File,
    /// <summary>A plain folder.</summary>
    Directory,
    /// <summary>A reparse point of any kind: symbolic link, junction, mount point, cloud placeholder.</summary>
    ReparsePoint,
}

/// <summary>
/// The Win32 replacements for the POSIX file calls of the Swift code (<c>open</c> with
/// <c>O_EXCL</c>, <c>write</c>, <c>fsync</c>, <c>link</c>, <c>rename</c>, <c>renameatx_np</c>,
/// <c>unlink</c>, <c>lstat</c>, <c>realpath</c>, <c>chmod</c>). See README.md in this folder.
/// Every failure of a Windows call is a <see cref="PlatformException"/>.
/// </summary>
internal static unsafe partial class PlatformFiles
{
    // ---- open(O_WRONLY | O_CREAT | O_EXCL), write, fsync ----

    /// <summary>
    /// <c>open(path, O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC, 0600)</c>: creates a new file for
    /// writing and fails with <see cref="PlatformException.IsAlreadyExists"/> when anything already
    /// has that name (a link included: it is not followed). The handle is not inherited by child
    /// processes. Other code may read, rename and delete the file while the handle is open, as on
    /// POSIX; nobody else may write it.
    /// </summary>
    /// <param name="currentUserOnly">
    /// True gives the file, at the moment it is created, an access list that names the current user
    /// alone (see <see cref="RestrictToCurrentUser"/>). False lets it inherit the folder's list,
    /// which is the right choice under <c>%LOCALAPPDATA%</c>.
    /// </param>
    public static SafeFileHandle CreateExclusive(string path, bool currentUserOnly = false)
    {
        var full = PlatformNative.ExtendedPath(path);
        const uint share = PlatformNative.FileShareRead | PlatformNative.FileShareDelete;
        SafeFileHandle handle;
        int error;
        if (currentUserOnly)
        {
            using var descriptor = OwnerOnlyDescriptor(directory: false);
            var attributes = new PlatformNative.SecurityAttributes
            {
                Length = (uint)sizeof(PlatformNative.SecurityAttributes),
                SecurityDescriptor = descriptor.DangerousGetHandle(),
                InheritHandle = 0,
            };
            handle = PlatformNative.CreateFileW(full, PlatformNative.GenericWrite, share, &attributes, PlatformNative.CreateNew, PlatformNative.FileAttributeNormal, 0);
            error = Marshal.GetLastPInvokeError();
        }
        else
        {
            handle = PlatformNative.CreateFileW(full, PlatformNative.GenericWrite, share, null, PlatformNative.CreateNew, PlatformNative.FileAttributeNormal, 0);
            error = Marshal.GetLastPInvokeError();
        }
        if (handle.IsInvalid)
        {
            handle.Dispose();
            throw new PlatformException("CreateFile", error);
        }
        return handle;
    }

    /// <summary>
    /// The <c>write</c> loop of the Swift code: writes all of <paramref name="data"/> at the handle's
    /// current position, or throws. A write that makes no progress is an error, as in Swift.
    /// </summary>
    public static void Write(SafeFileHandle file, ReadOnlySpan<byte> data)
    {
        ArgumentNullException.ThrowIfNull(file);
        fixed (byte* bytes = data)
        {
            var offset = 0;
            while (offset < data.Length)
            {
                uint written = 0;
                var count = (uint)Math.Min(data.Length - offset, 1 << 30);
                if (!PlatformNative.WriteFile(file, bytes + offset, count, &written, null))
                    throw PlatformException.FromLastError("WriteFile");
                if (written == 0) throw new PlatformException("WriteFile", PlatformNative.ErrorWriteFault);
                offset += (int)written;
            }
        }
    }

    /// <summary>
    /// <c>fsync</c> followed by <c>F_FULLFSYNC</c>: <c>FlushFileBuffers</c> writes the file's data and
    /// metadata out and asks the drive to empty its write cache. Works on a file handle that was
    /// opened for writing and on a folder handle from <see cref="OpenDirectory"/>. A file system
    /// that does not offer the operation at all is not an error (Swift ignores
    /// <c>ENOTSUP</c>/<c>EINVAL</c>/<c>ENOSYS</c> in the same place); a failed write is.
    /// </summary>
    public static void Flush(SafeFileHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (PlatformNative.FlushFileBuffers(handle)) return;
        var error = Marshal.GetLastPInvokeError();
        if (error is PlatformNative.ErrorInvalidFunction or PlatformNative.ErrorNotSupported) return;
        throw new PlatformException("FlushFileBuffers", error);
    }

    /// <summary>
    /// <c>open(directory, O_RDONLY | O_DIRECTORY)</c> for the one thing the Swift code does with such
    /// a descriptor: passing it to <see cref="Flush"/>. Fails when the path is not a folder. The
    /// open handle does not stop anyone from creating, renaming or deleting entries of the folder,
    /// or the folder itself.
    /// </summary>
    /// <param name="followLinks">False is <c>O_NOFOLLOW</c>: a link at <paramref name="path"/> itself is refused.</param>
    public static SafeFileHandle OpenDirectory(string path, bool followLinks = true)
    {
        var full = PlatformNative.ExtendedPath(path);
        var flags = PlatformNative.FileFlagBackupSemantics | (followLinks ? 0 : PlatformNative.FileFlagOpenReparsePoint);
        // FlushFileBuffers needs "write data" access; on a folder that right is called FILE_ADD_FILE.
        var handle = PlatformNative.CreateFileW(full, PlatformNative.FileListDirectory | PlatformNative.FileAddFile, PlatformNative.FileShareAll, null,
            PlatformNative.OpenExisting, flags, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new PlatformException("CreateFile", error);
        }
        try
        {
            var attributes = Attributes(handle);
            if (!followLinks && (attributes & PlatformNative.FileAttributeReparsePoint) != 0)
                throw new PlatformException("OpenDirectory", PlatformNative.ErrorReparsePointEncountered);
            if ((attributes & PlatformNative.FileAttributeDirectory) == 0)
                throw new PlatformException("OpenDirectory", PlatformNative.ErrorDirectory);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>Opens the folder, flushes it and closes it: Swift's <c>synchronize(directory)</c>.</summary>
    public static void FlushDirectory(string path)
    {
        using var handle = OpenDirectory(path);
        Flush(handle);
    }

    /// <summary>
    /// <c>Data(contentsOf:, options: .uncached)</c>: reads the whole file from the drive, not from
    /// the system's file cache, so that a read-back after <see cref="Flush"/> proves what was stored.
    /// The file may be open for writing elsewhere (the staged file still is). Where the drive or
    /// file system cannot read without the cache, the read goes through the cache instead.
    /// </summary>
    public static byte[] ReadAllBytesUncached(string path)
    {
        var full = PlatformNative.ExtendedPath(path);
        using (var direct = PlatformNative.CreateFileW(full, PlatformNative.GenericRead, PlatformNative.FileShareAll, null, PlatformNative.OpenExisting,
                   PlatformNative.FileFlagNoBuffering | PlatformNative.FileFlagSequentialScan, 0))
        {
            if (!direct.IsInvalid)
            {
                if (TryReadAll(direct, aligned: true, out var bytes, out var error)) return bytes;
                // Only a refusal of the unbuffered mode itself falls back; a real read error does not.
                if (error != PlatformNative.ErrorInvalidParameter) throw new PlatformException("ReadFile", error);
            }
            else
            {
                var error = Marshal.GetLastPInvokeError();
                if (error != PlatformNative.ErrorInvalidParameter) throw new PlatformException("CreateFile", error);
            }
        }
        using var cached = PlatformNative.CreateFileW(full, PlatformNative.GenericRead, PlatformNative.FileShareAll, null, PlatformNative.OpenExisting,
            PlatformNative.FileFlagSequentialScan, 0);
        if (cached.IsInvalid) throw PlatformException.FromLastError("CreateFile");
        if (!TryReadAll(cached, aligned: false, out var result, out var readError)) throw new PlatformException("ReadFile", readError);
        return result;
    }

    private static bool TryReadAll(SafeFileHandle file, bool aligned, out byte[] bytes, out int error)
    {
        bytes = [];
        error = 0;
        if (!PlatformNative.GetFileSizeEx(file, out var size))
        {
            error = Marshal.GetLastPInvokeError();
            return false;
        }
        if (size > Array.MaxLength) throw new PlatformException("ReadFile", PlatformNative.ErrorFileTooLarge);
        // Unbuffered reads need a buffer address and length that are multiples of the drive's
        // sector size. 64 KiB aligned to 4 KiB satisfies every sector size in use (512 and 4096).
        const int chunk = 64 * 1024;
        var buffer = (byte*)NativeMemory.AlignedAlloc(chunk, 4096);
        try
        {
            using var collected = new MemoryStream((int)size);
            while (true)
            {
                uint read = 0;
                if (!PlatformNative.ReadFile(file, buffer, chunk, &read, null))
                {
                    var failure = Marshal.GetLastPInvokeError();
                    if (failure == PlatformNative.ErrorHandleEof) break;
                    error = failure;
                    // A refusal is only believable before any byte arrived.
                    if (aligned && failure == PlatformNative.ErrorInvalidParameter && collected.Length == 0) return false;
                    throw new PlatformException("ReadFile", failure);
                }
                if (read == 0) break;
                if (collected.Length + read > Array.MaxLength) throw new PlatformException("ReadFile", PlatformNative.ErrorFileTooLarge);
                collected.Write(new ReadOnlySpan<byte>(buffer, (int)read));
            }
            bytes = collected.ToArray();
            return true;
        }
        finally
        {
            NativeMemory.AlignedFree(buffer);
        }
    }

    // ---- link, rename, renameatx_np, unlink ----

    /// <summary>
    /// <c>link(existing, newLink)</c>: gives the file a second name in the same volume. Fails with
    /// <see cref="PlatformException.IsNotFound"/> when <paramref name="existingFile"/> does not exist
    /// (the Swift code treats exactly that case as "no previous file") and with
    /// <see cref="PlatformException.IsAlreadyExists"/> when <paramref name="newLink"/> does.
    /// </summary>
    public static void CreateHardLink(string existingFile, string newLink)
    {
        if (!PlatformNative.CreateHardLinkW(PlatformNative.ExtendedPath(newLink), PlatformNative.ExtendedPath(existingFile), 0))
            throw PlatformException.FromLastError("CreateHardLink");
    }

    /// <summary>
    /// <c>rename(source, destination)</c> for files: atomically gives <paramref name="source"/> the
    /// name <paramref name="destination"/>, replacing a file that has it, written through to the
    /// drive. Never copies: across volumes it fails with <see cref="PlatformException.IsNotSameVolume"/>.
    /// An existing folder is never replaced. On NTFS a destination that some program holds open,
    /// or that is marked read-only, is replaced all the same, as POSIX does: programs that have the
    /// old file open keep reading the old bytes, everyone who opens the name afterwards gets the
    /// new ones. See README.md for the file systems where that is not possible.
    /// </summary>
    public static void Rename(string source, string destination)
    {
        var from = PlatformNative.ExtendedPath(source);
        var to = PlatformNative.ExtendedPath(destination);
        if (PlatformNative.MoveFileExW(from, to, PlatformNative.MoveFileReplaceExisting | PlatformNative.MoveFileWriteThrough)) return;
        var error = Marshal.GetLastPInvokeError();
        // "Access denied" is also the answer when the file to be replaced is open somewhere (a
        // reader, a virus scanner, the writer's own handle after a first rename) or is read-only.
        if (error != PlatformNative.ErrorAccessDenied || !TryReplaceBusyFile(from, to)) throw new PlatformException("MoveFileEx", error);
    }

    /// <summary>
    /// The second attempt of <see cref="Rename"/>: a rename with POSIX semantics, which Windows 10
    /// 1709 and later offer on NTFS. False when it is not possible either; the caller then reports
    /// the first error.
    /// </summary>
    private static bool TryReplaceBusyFile(string source, string destination)
    {
        // The right to delete is what renaming needs; write-through as in the first attempt.
        using var file = PlatformNative.CreateFileW(source, PlatformNative.DeleteAccess, PlatformNative.FileShareAll, null, PlatformNative.OpenExisting,
            PlatformNative.FileFlagBackupSemantics | PlatformNative.FileFlagOpenReparsePoint | PlatformNative.FileFlagWriteThrough, 0);
        if (file.IsInvalid) return false;
        PlatformNative.ByHandleFileInformation information;
        if (!PlatformNative.GetFileInformationByHandle(file, &information)) return false;
        // Files only: a folder neither replaces anything nor is replaced on this road.
        if ((information.FileAttributes & PlatformNative.FileAttributeDirectory) != 0) return false;

        var nameBytes = destination.Length * sizeof(char);
        var size = sizeof(PlatformNative.FileRenameInformation) + nameBytes;
        var rename = (PlatformNative.FileRenameInformation*)NativeMemory.AllocZeroed((nuint)size);
        try
        {
            rename->FileNameLength = (uint)nameBytes;
            destination.CopyTo(new Span<char>(&rename->FileName, destination.Length));
            const uint replace = PlatformNative.FileRenameReplaceIfExists | PlatformNative.FileRenamePosixSemantics;
            // First with "ignore the read-only mark" (Windows 10 1809); a system that does not
            // know that flag calls it an invalid parameter.
            rename->Flags = replace | PlatformNative.FileRenameIgnoreReadOnlyAttribute;
            if (PlatformNative.SetFileInformationByHandle(file, PlatformNative.FileRenameInfoEx, rename, (uint)size)) return true;
            if (Marshal.GetLastPInvokeError() != PlatformNative.ErrorInvalidParameter) return false;
            rename->Flags = replace;
            return PlatformNative.SetFileInformationByHandle(file, PlatformNative.FileRenameInfoEx, rename, (uint)size);
        }
        finally
        {
            NativeMemory.Free(rename);
        }
    }

    /// <summary>
    /// <c>renameatx_np(..., RENAME_EXCL)</c>: renames a file or a folder and fails with
    /// <see cref="PlatformException.IsAlreadyExists"/> when the new name is taken. Same volume only.
    /// </summary>
    public static void RenameNoReplace(string source, string destination)
    {
        if (!PlatformNative.MoveFileExW(PlatformNative.ExtendedPath(source), PlatformNative.ExtendedPath(destination), PlatformNative.MoveFileWriteThrough))
            throw PlatformException.FromLastError("MoveFileEx");
    }

    /// <summary>
    /// The replacement for <c>renameatx_np(..., RENAME_SWAP)</c>: afterwards <paramref name="first"/>
    /// names what <paramref name="second"/> named and the reverse. Windows has no atomic exchange,
    /// so this is three renames through a temporary name next to <paramref name="first"/>
    /// (<c>&lt;first&gt;.exchange-&lt;32 hex digits&gt;</c>). If a step fails the earlier steps are undone
    /// and the original error is thrown; if undoing fails too, <see cref="ExchangeIncompleteException"/>
    /// says where the item that <paramref name="first"/> named now is. A crash in the middle leaves
    /// one of the two names missing for the next start to find; nothing is ever deleted.
    /// </summary>
    public static void Exchange(string first, string second)
    {
        var a = Path.TrimEndingDirectorySeparator(Path.GetFullPath(first));
        var b = Path.TrimEndingDirectorySeparator(Path.GetFullPath(second));
        var parked = a + ".exchange-" + Guid.NewGuid().ToString("N");
        RenameNoReplace(a, parked);
        try
        {
            RenameNoReplace(b, a);
        }
        catch (PlatformException)
        {
            try { RenameNoReplace(parked, a); }
            catch (PlatformException undo) { throw new ExchangeIncompleteException(parked, undo); }
            throw;
        }
        try
        {
            RenameNoReplace(parked, b);
        }
        catch (PlatformException)
        {
            try
            {
                RenameNoReplace(a, b);
                RenameNoReplace(parked, a);
            }
            catch (PlatformException undo) { throw new ExchangeIncompleteException(parked, undo); }
            throw;
        }
    }

    /// <summary>
    /// <c>unlink(path)</c>: removes a file name. Unlike <c>File.Delete</c> it fails with
    /// <see cref="PlatformException.IsNotFound"/> when there is no such file, as <c>unlink</c> does.
    /// </summary>
    public static void DeleteFile(string path)
    {
        if (!PlatformNative.DeleteFileW(PlatformNative.ExtendedPath(path)))
            throw PlatformException.FromLastError("DeleteFile");
    }

    // ---- lstat, realpath ----

    /// <summary>
    /// <c>lstat</c>: tells what <paramref name="path"/> names without following a link at the path
    /// itself. Links in the folders leading to it are followed, as with <c>lstat</c>; use
    /// <see cref="FindReparsePoint"/> to rule those out. Throws when Windows cannot tell
    /// (for example access to the parent folder is denied).
    /// </summary>
    public static PathKind GetKind(string path)
    {
        var full = PlatformNative.ExtendedPath(path);
        // "C:\link\" would be resolved through the link; "C:\link" is the link.
        if (full.Length > (Path.GetPathRoot(full) ?? "").Length) full = Path.TrimEndingDirectorySeparator(full);
        PlatformNative.FileAttributeDataRaw data;
        if (!PlatformNative.GetFileAttributesExW(full, 0, &data))
        {
            var error = Marshal.GetLastPInvokeError();
            if (error is PlatformNative.ErrorFileNotFound or PlatformNative.ErrorPathNotFound or PlatformNative.ErrorInvalidName or PlatformNative.ErrorBadPathname)
                return PathKind.Missing;
            throw new PlatformException("GetFileAttributesEx", error);
        }
        if ((data.FileAttributes & PlatformNative.FileAttributeReparsePoint) != 0) return PathKind.ReparsePoint;
        return (data.FileAttributes & PlatformNative.FileAttributeDirectory) != 0 ? PathKind.Directory : PathKind.File;
    }

    /// <summary>
    /// Walks from <paramref name="trustedRoot"/> (not examined itself; the drive root when null) down
    /// to <paramref name="path"/> and returns the first existing component that is a reparse point,
    /// or null when every one is a plain folder or file. Components that do not exist yet are
    /// skipped. This replaces Swift's <c>resolvingSymlinksInPath() == standardizedFileURL</c> test.
    /// </summary>
    public static string? FindReparsePoint(string path, string? trustedRoot = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trustedRoot ?? Path.GetPathRoot(full) ?? full));
        if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase)) return null;
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The path is not inside the trusted root.", nameof(path));
        var current = root;
        foreach (var component in full[prefix.Length..].Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            if (component.Length == 0) continue;
            current = Path.Combine(current, component);
            var kind = GetKind(current);
            if (kind == PathKind.ReparsePoint) return current;
            if (kind == PathKind.Missing) return null; // nothing below a missing folder exists either
        }
        return null;
    }

    /// <summary>
    /// <c>realpath</c> / <c>resolvingSymlinksInPath</c>: the real location of an existing file or
    /// folder, with every link, junction, mapped drive letter and short (8.3) name resolved, in the
    /// usual <c>C:\...</c> or <c>\\server\share\...</c> form.
    /// </summary>
    public static string ResolveFinalPath(string path)
    {
        using var handle = PlatformNative.CreateFileW(PlatformNative.ExtendedPath(path), 0, PlatformNative.FileShareAll, null, PlatformNative.OpenExisting,
            PlatformNative.FileFlagBackupSemantics, 0);
        if (handle.IsInvalid) throw PlatformException.FromLastError("CreateFile");
        var buffer = new char[520];
        while (true)
        {
            uint length;
            fixed (char* chars = buffer) length = PlatformNative.GetFinalPathNameByHandleW(handle, chars, (uint)buffer.Length, 0);
            if (length == 0) throw PlatformException.FromLastError("GetFinalPathNameByHandle");
            if (length >= buffer.Length)
            {
                buffer = new char[length + 1];
                continue;
            }
            var resolved = new string(buffer, 0, (int)length);
            if (resolved.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) return @"\\" + resolved[8..];
            return resolved.StartsWith(@"\\?\", StringComparison.Ordinal) ? resolved[4..] : resolved;
        }
    }

    private static uint Attributes(SafeFileHandle handle)
    {
        PlatformNative.ByHandleFileInformation information;
        if (!PlatformNative.GetFileInformationByHandle(handle, &information))
            throw PlatformException.FromLastError("GetFileInformationByHandle");
        return information.FileAttributes;
    }
}

/// <summary>
/// <see cref="PlatformFiles.Exchange"/> failed and could not put things back. The item that the
/// first path named is at <see cref="StrandedPath"/>; nothing was deleted.
/// </summary>
internal sealed class ExchangeIncompleteException : IOException
{
    public string StrandedPath { get; }

    public ExchangeIncompleteException(string strandedPath, PlatformException cause)
        : base("The exchange of two folders stopped half way and could not be undone.", cause)
    {
        StrandedPath = strandedPath;
    }
}
