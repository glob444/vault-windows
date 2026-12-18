namespace Vault.Core;

// Port of Sources/VaultCore/VaultRecovery.swift.

/// <summary>
/// Filesystem changes for explicitly confirmed recovery. Old local files are
/// retained outside the active store; they are never fed into backup rotation.
/// </summary>
/// <remarks>
/// <para>
/// <b>The swap on Windows.</b> When a store exists, <see cref="Restore"/> writes the restored store
/// into a new folder next to it and then exchanges the two names. macOS does that in one atomic
/// step (<c>renamex_np</c> with <c>RENAME_SWAP</c>). Windows has no such step:
/// <see cref="PlatformFiles.Exchange"/> is three renames, and the store's folder is always its
/// first name, so the item taken out of the way is <c>&lt;store folder&gt;.exchange-&lt;32 hex digits&gt;</c>:
/// </para>
/// <code>
///                        Vault        Vault.exchange-X     Vault Before Recovery ...
///   before               old          -                    restored
///   after rename 1       -            old                  restored      (A)
///   after rename 2       restored     old                  -             (B)
///   after rename 3       restored     -                    old
/// </code>
/// <para>
/// A crash or power cut can leave (A) or (B). Nothing is lost in either, but in (A) there is no
/// store folder. <see cref="RepairInterruptedExchange"/> recognises both by the parked name and
/// puts them right: (A) is undone (the parked folder gets the store's name back), (B) is finished
/// (the parked folder gets a dated "Before Recovery" name). Both results are states that a crash
/// just before or just after the atomic swap leaves on the Mac. <b>The app must call it before it
/// opens the vault</b> (before every <see cref="VaultStorage.Open"/>); <see cref="Restore"/> and
/// <see cref="Reset"/> call it themselves before they touch anything.
/// </para>
/// <para>
/// When the exchange fails half way while Vault is running and cannot be undone
/// (<see cref="ExchangeIncompleteException"/>), nothing is removed, the error is
/// <see cref="VaultRecoveryError.RecoveryFailed"/>, and the same repair applies.
/// </para>
/// <para>
/// <b>Open files.</b> Windows refuses to rename a folder while any file inside it is open. A rename
/// that is refused for that reason is tried again for up to two seconds (a virus scanner lets go
/// quickly); after that the recovery fails cleanly and can be repeated.
/// </para>
/// <para>
/// <b>Keys.</b> Every key that <c>loadKey</c> and <c>createKey</c> return is erased before the
/// method returns or throws. A caller that keeps a key of its own returns a copy, as with
/// <see cref="VaultStorage.Open"/>.
/// </para>
/// </remarks>
public sealed class VaultRecovery
{
    public VaultStore Store { get; }
    public string AccountsDirectory { get; }

    /// <summary>
    /// Swift's <c>move</c>: (source, destination, swap). Without <c>swap</c> the destination must be
    /// free (<c>RENAME_EXCL</c>); with it the two names are exchanged (<c>RENAME_SWAP</c>), and the
    /// destination is the store's folder. Tests replace it to fail a step.
    /// </summary>
    internal Action<string, string, bool> Move { get; set; }

    /// <summary>Swift's <c>synchronize</c>: makes the entries of a folder durable.</summary>
    internal Action<string> Synchronize { get; set; } = PlatformFiles.FlushDirectory;

    internal Func<string, VaultStore> MakeStore { get; set; } = directory => new VaultStore(directory);

    /// <summary>The longest one move waits, in total, for other programs to let go of the folders (Windows only).</summary>
    internal int RetryMilliseconds { get; set; } = 2000;

    public VaultRecovery(VaultStore store, string accountsDirectory)
    {
        Store = store;
        AccountsDirectory = accountsDirectory;
        Move = DefaultMove;
    }

    private void DefaultMove(string source, string destination, bool swap) =>
        ExchangeSupport.RetryWhileBusy(RetryMilliseconds, () =>
        {
            // The destination first: the parked name must be made from the store's folder (see the remarks).
            if (swap) PlatformFiles.Exchange(destination, source);
            else PlatformFiles.RenameNoReplace(source, destination);
        });

    public sealed class Result
    {
        public ValueList<string> PreservedDirectories { get; }

        internal Result(ValueList<string> preservedDirectories) { PreservedDirectories = preservedDirectories; }
    }

    /// <summary>
    /// Reuse a surviving readable key; create and verify one only if it is
    /// missing. An archive recovery never deletes a surviving master key.
    /// </summary>
    public Result Restore(ArchiveRestore archive,
                          Func<(SymmetricKey Key, KeyProtection Protection)?> loadKey,
                          Func<(SymmetricKey Key, KeyProtection Protection)> createKey)
    {
        // Every key the two functions have returned so far (see the remarks on the class).
        var received = new List<SymmetricKey>(3);
        try
        {
            // Windows only: an exchange that an earlier run left half done is settled first.
            _ = RepairInterruptedExchange();
            (SymmetricKey Key, KeyProtection Protection) material;
            var existing = loadKey();
            if (existing is { } loaded)
            {
                received.Add(loaded.Key);
                material = loaded;
            }
            else
            {
                var created = createKey();
                received.Add(created.Key);
                var reread = loadKey();
                if (reread is { } read) received.Add(read.Key);
                if (reread is not { } saved || !saved.Key.Equals(created.Key) || saved.Protection != created.Protection)
                {
                    throw VaultStorageError.KeyNotSaved;
                }
                material = saved;
            }
            if (material.Key.BitCount != 256) throw VaultStorageError.InvalidKey;
            var staged = RecoveryURL(Store.Directory);
            var preserveStage = false;
            try
            {
                archive.Save(MakeStore(staged), material.Key);
                var hasStore = DirectoryExists(Store.Directory);
                var inbox = MoveAside(AccountsDirectory);
                var installed = false;
                try
                {
                    Move(staged, Store.Directory, hasStore);
                    installed = true;
                    Synchronize(ExchangeSupport.Parent(Store.Directory));
                    archive.Verify(Store, material.Key);
                    preserveStage = hasStore; // after the exchange, this is the OLD vault
                    ValueList<string> preserved = hasStore ? [staged] : [];
                    return new Result(inbox is null ? preserved : preserved.Add(inbox));
                }
                catch (ExchangeIncompleteException)
                {
                    // Windows only: the exchange stopped half way and could not be undone. Which
                    // folder is where is not certain any more, so nothing is moved back and nothing
                    // is removed; RepairInterruptedExchange settles it.
                    preserveStage = true;
                    throw VaultRecoveryError.RecoveryFailed;
                }
                catch (Exception)
                {
                    // Swift's catch-all: undo what was done, then report the original error.
                    try
                    {
                        if (installed)
                        {
                            if (hasStore) Move(staged, Store.Directory, true);
                            else Move(Store.Directory, staged, false);
                            Synchronize(ExchangeSupport.Parent(Store.Directory));
                        }
                        if (inbox is not null)
                        {
                            Move(inbox, AccountsDirectory, false);
                            Synchronize(ExchangeSupport.Parent(AccountsDirectory));
                        }
                    }
                    catch (Exception)
                    {
                        preserveStage = true;
                        throw VaultRecoveryError.RecoveryFailed;
                    }
                    throw;
                }
            }
            finally
            {
                if (!preserveStage) ExchangeSupport.TryRemoveItem(staged);
            }
        }
        finally
        {
            foreach (var key in received) key.Dispose();
        }
    }

    /// <summary>
    /// Destructive only with respect to the old Credential Manager key. This is called
    /// after typed confirmation and fresh owner authentication in VaultModel.
    /// Files and inboxes remain in dated folders even if initialization fails.
    /// </summary>
    public Result Reset(Func<(SymmetricKey Key, KeyProtection Protection)?> loadKey,
                        Func<(SymmetricKey Key, KeyProtection Protection)> createKey,
                        Action deleteKey)
    {
        // Windows only: an exchange that an earlier run left half done is settled first, so that the
        // old store is moved aside from where it belongs.
        _ = RepairInterruptedExchange();
        var moved = new List<(string Original, string Saved)>();
        try
        {
            foreach (var original in (string[])[Store.Directory, AccountsDirectory])
            {
                if (MoveAside(original) is { } saved) moved.Add((original, saved));
            }
            deleteKey();
            if (loadKey() is { } remaining)
            {
                remaining.Key.Dispose();
                throw VaultRecoveryError.KeyNotDeleted;
            }
        }
        catch (Exception)
        {
            // Swift's catch-all: put the folders back, then report the original error.
            try
            {
                for (var i = moved.Count - 1; i >= 0; i--)
                {
                    Move(moved[i].Saved, moved[i].Original, false);
                    Synchronize(ExchangeSupport.Parent(moved[i].Original));
                }
            }
            catch (Exception)
            {
                throw VaultRecoveryError.RecoveryFailed;
            }
            throw;
        }
        // A failed creation remains recoverable through this same reset action.
        // Do not put files encrypted with the erased key into the new store.
        var opened = new VaultStorage(MakeStore(Store.Directory)).Open(loadKey, createKey);
        opened.Key.Dispose();
        return new Result(moved.Select(item => item.Saved).ToValueList());
    }

    // MARK: Start-up repair (Windows)

    public enum RepairOutcome
    {
        /// <summary>No interrupted exchange was found. Nothing was changed.</summary>
        NotNeeded,
        /// <summary>The store's folder was missing and the folder that had been taken out of the way was given its name back.</summary>
        StoreRestored,
        /// <summary>The store's folder was in place; the folder that had been taken out of the way was given a dated "Before Recovery" name.</summary>
        ExchangeFinished,
    }

    public sealed class RepairResult
    {
        public RepairOutcome Outcome { get; }
        /// <summary>The "Before Recovery" folders this repair created (only with <see cref="RepairOutcome.ExchangeFinished"/>).</summary>
        public ValueList<string> PreservedDirectories { get; }

        internal RepairResult(RepairOutcome outcome, ValueList<string> preservedDirectories)
        {
            Outcome = outcome;
            PreservedDirectories = preservedDirectories;
        }
    }

    /// <summary>
    /// Finishes or undoes an exchange of the store's folder that a crash, a power cut or a failed
    /// undo left half done (see the remarks on the class). Call it before every
    /// <see cref="VaultStorage.Open"/>. It needs no key, deletes nothing, and does nothing at all
    /// when there is no folder named <c>&lt;store folder&gt;.exchange-&lt;32 hex digits&gt;</c> next to the
    /// store's folder, which is the normal case.
    /// </summary>
    /// <exception cref="VaultRecoveryError">
    /// <see cref="VaultRecoveryError.RecoveryFailed"/> when a folder could not be renamed (try again
    /// later; nothing was lost), or when the store's folder is missing and more than one parked
    /// folder exists, so that it cannot be told which one is the store.
    /// </exception>
    public RepairResult RepairInterruptedExchange()
    {
        var directory = ExchangeSupport.Normalized(Store.Directory);
        var parent = Path.GetDirectoryName(directory);
        var notNeeded = new RepairResult(RepairOutcome.NotNeeded, []);
        if (string.IsNullOrEmpty(parent)) return notNeeded;
        var prefix = Path.GetFileName(directory) + ".exchange-";
        List<string> parked;
        try
        {
            parked = [.. Directory.EnumerateDirectories(parent)
                .Where(path => IsParkedName(Path.GetFileName(path), prefix) && PlatformFiles.GetKind(path) == PathKind.Directory)
                .Order(StringComparer.OrdinalIgnoreCase)];
        }
        catch (DirectoryNotFoundException)
        {
            // No folder to hold a store: nothing can have been interrupted there.
            return notNeeded;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformException)
        {
            // The folder above the store cannot be listed. With the store in place that is not this
            // method's business (a parked folder would only be waiting for its dated name); without
            // it the vault cannot be opened and the user must be told to keep everything.
            if (StoreIsPresent(directory)) return notNeeded;
            throw VaultRecoveryError.RecoveryFailed;
        }
        if (parked.Count == 0) return notNeeded;
        try
        {
            if (PlatformFiles.GetKind(directory) == PathKind.Missing)
            {
                // State (A). More than one candidate cannot come from one interrupted exchange.
                if (parked.Count != 1) throw VaultRecoveryError.RecoveryFailed;
                Move(parked[0], directory, false);
                Synchronize(parent);
                return new RepairResult(RepairOutcome.StoreRestored, []);
            }
            // State (B).
            var preserved = new List<string>();
            foreach (var item in parked)
            {
                var saved = RecoveryURL(directory);
                Move(item, saved, false);
                Synchronize(parent);
                preserved.Add(saved);
            }
            return new RepairResult(RepairOutcome.ExchangeFinished, preserved.ToValueList());
        }
        catch (Exception error) when (error is not VaultRecoveryError)
        {
            // As for a failed rollback in Swift. Whatever was renamed stays renamed; the next call goes on from there.
            throw VaultRecoveryError.RecoveryFailed;
        }
    }

    /// <summary>The name <see cref="PlatformFiles.Exchange"/> parks its first item under: the prefix and 32 hex digits.</summary>
    private static bool IsParkedName(string name, string prefix)
    {
        if (name.Length != prefix.Length + 32 || !name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var c in name.AsSpan(prefix.Length))
        {
            if (!char.IsAsciiHexDigit(c)) return false;
        }
        return true;
    }

    private static bool StoreIsPresent(string directory)
    {
        try { return PlatformFiles.GetKind(directory) != PathKind.Missing; }
        catch (PlatformException) { return false; }
    }

    // MARK: Private

    private string? MoveAside(string source)
    {
        if (!DirectoryExists(source)) return null;
        var saved = RecoveryURL(source);
        Move(source, saved, false);
        try
        {
            Synchronize(ExchangeSupport.Parent(source));
        }
        catch (Exception)
        {
            try { Move(saved, source, false); }
            catch (Exception) { throw VaultRecoveryError.RecoveryFailed; }
            throw;
        }
        return saved;
    }

    /// <summary>
    /// True for a plain folder, false when nothing has the name. Anything else there (a file, a
    /// link of any kind) throws, as does a path that cannot be inspected: Swift throws
    /// <c>CocoaError(.fileReadUnsupportedScheme)</c> and lets every error but "no such file" pass.
    /// </summary>
    private static bool DirectoryExists(string url)
    {
        switch (PlatformFiles.GetKind(url))
        {
            case PathKind.Directory:
                return true;
            case PathKind.Missing:
                if (IsNoSuchFile(url)) return false;
                throw new IOException("The folder cannot be inspected: something on the way to it is not a folder.");
            default:
                throw new IOException("The path is not a plain folder.");
        }
    }

    /// <summary>
    /// Swift catches <c>CocoaError.fileReadNoSuchFile</c> only (ENOENT). Windows reports "not
    /// found" also when something on the way to the path is a file (ENOTDIR on the Mac, which
    /// Swift does not catch). See <c>VaultStorage.IsNoSuchFile</c>, which makes the same distinction.
    /// </summary>
    private static bool IsNoSuchFile(string directory)
    {
        for (var current = Path.GetDirectoryName(ExchangeSupport.Normalized(directory)); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            if (Directory.Exists(current)) return true;
            if (File.Exists(current)) return false;
        }
        return true;
    }

    private static string RecoveryURL(string source)
    {
        // ISO 8601 with the colons replaced: a file name on Windows cannot hold ":" at all.
        var stamp = SwiftDate.Iso8601(DateTimeOffset.UtcNow).Replace(":", "-", StringComparison.Ordinal);
        return Path.Combine(ExchangeSupport.Parent(source),
            $"{ExchangeSupport.LastPathComponent(source)} Before Recovery {stamp} {Guid.NewGuid().UuidString()}");
    }
}
