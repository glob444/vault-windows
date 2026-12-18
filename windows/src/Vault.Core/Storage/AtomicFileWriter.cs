using Microsoft.Win32.SafeHandles;

namespace Vault.Core;

// Port of Sources/VaultCore/AtomicFileWriter.swift.

/// <summary>
/// The platform calls of one <see cref="AtomicFileWriter.Write"/> that the Swift seams
/// (<c>synchronize</c> and <c>read</c>) do not cover, in the order they happen. Tests inject a
/// failure after each of them through <see cref="AtomicFileWriter.AfterStep"/>.
/// </summary>
internal enum AtomicFileWriterStep
{
    /// <summary>The folder exists (it was created if it was missing).</summary>
    DirectoryCreated,
    /// <summary>The staged file was created exclusively.</summary>
    StagedFileCreated,
    /// <summary>The folder was opened for flushing.</summary>
    DirectoryOpened,
    /// <summary>All bytes were written to the staged file (not flushed yet).</summary>
    BytesWritten,
    /// <summary>The hard link to the previous file was made, or there is no previous file.</summary>
    RecoveryLinkCreated,
    /// <summary>The staged file has the target's name. A failure from here on is rolled back.</summary>
    Renamed,
}

/// <summary>
/// Stages only encrypted bytes, flushes and verifies them, then atomically
/// installs them. A hard link retains the old file until final verification.
/// </summary>
/// <remarks>
/// Windows in place of POSIX, call for call (see Platform/README.md):
/// <c>open(O_EXCL, 0600)</c> is <see cref="PlatformFiles.CreateExclusive"/> with an access list that
/// names the user alone, <c>fsync</c> + <c>F_FULLFSYNC</c> is <see cref="PlatformFiles.Flush"/>,
/// <c>link</c> is <see cref="PlatformFiles.CreateHardLink"/>, <c>rename</c> is
/// <see cref="PlatformFiles.Rename"/> and <c>unlink</c> is <see cref="PlatformFiles.DeleteFile"/>.
/// A failed Windows call throws <see cref="PlatformException"/> where Swift throws <c>POSIXError</c>.
/// <para>
/// Three things exist only here, because only Windows needs them:
/// </para>
/// <para>
/// 1. Retries. A virus scanner or the search indexer may hold a new file open for a moment, and
/// Windows then refuses to rename or delete it. A rename or delete that fails with a sharing
/// violation or "access denied" is tried again after 10, 20, 40, 80, 160 and then every 250
/// milliseconds, until one <see cref="Write"/> has waited <see cref="RetryMilliseconds"/> (2 seconds)
/// in total; then the error is reported as it would have been at once. The built-in read-back
/// retries a sharing violation within the same allowance. Nothing else is retried.
/// </para>
/// <para>
/// 2. Deferred clean-up. While another program holds the target open without sharing deletion,
/// Windows cannot remove the recovery link to it either (the link is a second name of the same
/// file). Such a leftover is remembered for the life of the process and removed by the next
/// <see cref="Write"/> that can. A recovery file that is kept on purpose
/// (<see cref="VaultStoreError.WriteRecoveryFailed"/>) is never touched.
/// </para>
/// <para>
/// 3. Read-only files. POSIX lets the folder decide whether a name may be removed; Windows
/// refuses to delete any name of a file marked read-only. Replacing such a target works
/// (<see cref="PlatformFiles.Rename"/>), and the recovery link to it is removed by taking the
/// mark off for the moment of the deletion.
/// </para>
/// </remarks>
internal sealed class AtomicFileWriter
{
    // Data(contentsOf:, options: .uncached)
    private static readonly Func<string, byte[]> DefaultRead = PlatformFiles.ReadAllBytesUncached;

    private static readonly int[] RetryPauses = [10, 20, 40, 80, 160, 250];

    // Temporary names this process could not remove because another program held the file. See remark 2.
    private static readonly Lock PendingGate = new();
    private static readonly List<string> Pending = [];

    /// <summary>Swift's <c>synchronize</c>: flushes a file or folder handle. Tests replace it to count or fail flushes.</summary>
    public Action<SafeFileHandle> Synchronize { get; set; } = Flush;

    /// <summary>Swift's <c>read</c>: reads a file back from the drive. Tests replace it to fail or falsify the verification.</summary>
    public Func<string, byte[]> Read { get; set; } = DefaultRead;

    /// <summary>Called after each platform call that has no Swift seam. Throwing from it simulates a failure at that point.</summary>
    internal Action<AtomicFileWriterStep>? AfterStep { get; set; }

    /// <summary>Called before each pause of a retried rename, delete or read-back, with the error that caused it.</summary>
    internal Action<PlatformException>? Retried { get; set; }

    /// <summary>The longest one <see cref="Write"/> waits, in total, for other programs to let go of its files.</summary>
    internal int RetryMilliseconds { get; set; } = 2000;

    /// <summary>How many leftover temporary files are waiting for a later <see cref="Write"/> to remove them.</summary>
    internal static int PendingRemovalCount
    {
        get { lock (PendingGate) return Pending.Count; }
    }

    /// <summary>What one <see cref="Write"/> (or one <see cref="RemoveItem"/>) may still wait for other programs.</summary>
    private sealed class RetryAllowance(int limit, Action<PlatformException>? retried)
    {
        private int waited;

        /// <summary>Waits before the next attempt. False when the allowance is used up: the caller then reports the error.</summary>
        public bool Pause(PlatformException error, int attempt)
        {
            if (waited >= limit) return false;
            var pause = Math.Min(RetryPauses[Math.Min(attempt, RetryPauses.Length - 1)], limit - waited);
            retried?.Invoke(error);
            Thread.Sleep(pause);
            waited += pause;
            return true;
        }
    }

    public void Write(ReadOnlySpan<byte> data, string url)
    {
        ArgumentException.ThrowIfNullOrEmpty(url);
        var name = Path.GetFileName(url);
        var directory = Path.GetDirectoryName(url);
        if (string.IsNullOrEmpty(directory)) directory = Path.GetDirectoryName(Path.GetFullPath(url));
        if (string.IsNullOrEmpty(directory) || name.Length == 0) throw new ArgumentException("The path does not name a file in a folder.", nameof(url));

        var allowance = new RetryAllowance(RetryMilliseconds, Retried);
        RemovePending();
        CreateDirectory(directory);
        AfterStep?.Invoke(AtomicFileWriterStep.DirectoryCreated);
        var token = Guid.NewGuid().UuidString();
        var staged = Path.Combine(directory, $".{name}.{token}.tmp");
        var previous = Path.Combine(directory, $".{name}.{token}.rollback");
        var descriptor = PlatformFiles.CreateExclusive(staged, currentUserOnly: true);
        try
        {
            AfterStep?.Invoke(AtomicFileWriterStep.StagedFileCreated);
            var directoryDescriptor = PlatformFiles.OpenDirectory(directory);
            try
            {
                AfterStep?.Invoke(AtomicFileWriterStep.DirectoryOpened);
                PlatformFiles.Write(descriptor, data);
                AfterStep?.Invoke(AtomicFileWriterStep.BytesWritten);
                Synchronize(descriptor);
                if (!ReadBack(staged, allowance).AsSpan().SequenceEqual(data)) throw VaultStoreError.WriteVerificationFailed;

                bool hasPrevious;
                try
                {
                    PlatformFiles.CreateHardLink(url, previous);
                    hasPrevious = true;
                }
                catch (PlatformException error) when (error.IsNotFound)
                {
                    hasPrevious = false;
                }
                var keepRecoveryFile = false;
                // Windows only: whether `url` still names the file that `previous` names (see remark 3).
                var previousIsCurrent = hasPrevious;
                try
                {
                    AfterStep?.Invoke(AtomicFileWriterStep.RecoveryLinkCreated);
                    // Persist the recovery link before replacing the destination.
                    Synchronize(directoryDescriptor);
                    Retrying(allowance, () => PlatformFiles.Rename(staged, url));
                    previousIsCurrent = false;
                    try
                    {
                        AfterStep?.Invoke(AtomicFileWriterStep.Renamed);
                        Synchronize(directoryDescriptor);
                        if (!ReadBack(url, allowance).AsSpan().SequenceEqual(data)) throw VaultStoreError.WriteVerificationFailed;
                    }
                    catch (Exception)
                    {
                        // Swift's catch-all: whatever went wrong after the rename, put the old file back
                        // (or remove the new one when there was none), then report the save error.
                        bool restored;
                        try
                        {
                            if (hasPrevious) Retrying(allowance, () => PlatformFiles.Rename(previous, url));
                            else Retrying(allowance, () => PlatformFiles.DeleteFile(url));
                            restored = true;
                        }
                        catch (PlatformException)
                        {
                            restored = false;
                        }
                        if (!restored)
                        {
                            keepRecoveryFile = true;
                            throw VaultStoreError.WriteRecoveryFailed;
                        }
                        // Use the real flush for rollback even when tests inject a failed
                        // save flush. A rollback error must never be reported as success.
                        try { Flush(directoryDescriptor); }
                        catch (PlatformException) { throw VaultStoreError.WriteRecoveryFailed; }
                        throw;
                    }
                }
                finally
                {
                    if (!keepRecoveryFile) RemoveTemporary(previous, allowance, restoreReadOnlyOn: previousIsCurrent ? url : null);
                }
            }
            finally
            {
                directoryDescriptor.Dispose();
            }
        }
        finally
        {
            // Close, then remove, as in Swift; Windows also needs that order.
            descriptor.Dispose();
            RemoveTemporary(staged, allowance, restoreReadOnlyOn: null);
        }
    }

    public static void Flush(SafeFileHandle descriptor) =>
        // fsync alone may leave data in the drive's volatile write cache. FlushFileBuffers writes
        // the data and metadata out and tells the drive to empty its cache, which is what fsync
        // followed by F_FULLFSYNC does. Some file systems do not offer the operation; that is not
        // an error (Swift ignores ENOTSUP, EINVAL and ENOSYS). Actual I/O failures propagate.
        PlatformFiles.Flush(descriptor);

    /// <summary>
    /// <c>fm.createDirectory(at:withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])</c>:
    /// creates the folder and its missing parents. Each folder that is created gets an access list
    /// naming the user alone, which is what mode 0700 means; folders that already exist are left
    /// as they are, as in Swift. Throws when something that is not a folder has the name.
    /// </summary>
    internal static void CreateDirectory(string directory)
    {
        var missing = new Stack<string>();
        for (var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
             !string.IsNullOrEmpty(current) && !Directory.Exists(current);
             current = Path.GetDirectoryName(current))
        {
            missing.Push(current);
        }
        // Outermost first.
        foreach (var path in missing)
        {
            _ = Directory.CreateDirectory(path);
            PlatformFiles.RestrictToCurrentUser(path);
        }
    }

    /// <summary>
    /// <c>FileManager.removeItem(at:)</c>: removes a file, a link (never its target), or a folder
    /// with everything in it. Throws when the item does not exist or cannot be removed. A file
    /// marked read-only is removed all the same, as on macOS, where the folder's permissions
    /// decide. With <paramref name="retry"/> a sharing violation or "access denied" on a file is
    /// retried as described on this class (remark 1).
    /// </summary>
    internal static void RemoveItem(string path, bool retry = true)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.Directory) != 0)
        {
            // A folder link is removed itself; only a real folder is emptied.
            Directory.Delete(path, recursive: (attributes & FileAttributes.ReparsePoint) == 0);
            return;
        }
        var allowance = new RetryAllowance(retry ? 2000 : 0, null);
        DeleteFile(path, attributes, allowance, restoreReadOnlyOn: null);
    }

    // MARK: Windows only

    /// <summary>The injected <c>read</c>. Only the built-in one is retried: a test's reader answers as the test says.</summary>
    private byte[] ReadBack(string path, RetryAllowance allowance)
    {
        var read = Read;
        if (!ReferenceEquals(read, DefaultRead)) return read(path);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return read(path);
            }
            catch (PlatformException error) when (error.IsSharingViolation && allowance.Pause(error, attempt))
            {
            }
        }
    }

    /// <summary>
    /// Runs a rename or delete. A sharing violation or "access denied" is retried while the
    /// allowance lasts; after that, and for every other error at once, the error is thrown unchanged.
    /// </summary>
    private static void Retrying(RetryAllowance allowance, Action operation)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                operation();
                return;
            }
            catch (PlatformException error) when ((error.IsSharingViolation || error.IsAccessDenied) && allowance.Pause(error, attempt))
            {
            }
        }
    }

    /// <summary><c>unlink</c> that also removes a name of a file marked read-only (remark 3).</summary>
    /// <param name="restoreReadOnlyOn">Another name of the same file that stays, or null. The mark is put back through it.</param>
    private static void DeleteFile(string path, FileAttributes attributes, RetryAllowance allowance, string? restoreReadOnlyOn)
    {
        if ((attributes & FileAttributes.ReadOnly) == 0)
        {
            Retrying(allowance, () => PlatformFiles.DeleteFile(path));
            return;
        }
        File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        try
        {
            Retrying(allowance, () => PlatformFiles.DeleteFile(path));
        }
        catch (PlatformException error) when (!error.IsNotFound)
        {
            // The name is still there: leave the file as it was found.
            File.SetAttributes(path, attributes);
            throw;
        }
        if (restoreReadOnlyOn is not null) File.SetAttributes(restoreReadOnlyOn, attributes);
    }

    /// <summary>
    /// <c>try? fm.removeItem(at:)</c> for one of this writer's own temporary names. A name that
    /// is already gone is fine. A name that cannot be removed now, because another program holds
    /// the file, is remembered and removed by a later <see cref="Write"/> (remark 2).
    /// </summary>
    private static void RemoveTemporary(string path, RetryAllowance allowance, string? restoreReadOnlyOn)
    {
        try
        {
            // Does not throw for a missing file: the attributes are then -1.
            var attributes = new FileInfo(path).Attributes;
            if ((int)attributes == -1) return;
            DeleteFile(path, attributes, allowance, restoreReadOnlyOn);
        }
        catch (PlatformException error) when (error.IsNotFound)
        {
        }
        catch (PlatformException error) when (error.IsAccessDenied || error.IsSharingViolation)
        {
            lock (PendingGate) Pending.Add(path);
        }
        catch (Exception error) when (error is PlatformException or IOException or UnauthorizedAccessException)
        {
            // try?: a failed clean-up is not the save's failure.
        }
    }

    /// <summary>One attempt at each leftover temporary name; those that are gone, or go now, are forgotten.</summary>
    private static void RemovePending()
    {
        string[] waiting;
        lock (PendingGate)
        {
            if (Pending.Count == 0) return;
            waiting = [.. Pending];
        }
        foreach (var path in waiting)
        {
            bool gone;
            try
            {
                PlatformFiles.DeleteFile(path);
                gone = true;
            }
            catch (PlatformException error)
            {
                gone = error.IsNotFound;
            }
            if (gone)
            {
                lock (PendingGate) _ = Pending.Remove(path);
            }
        }
    }
}
