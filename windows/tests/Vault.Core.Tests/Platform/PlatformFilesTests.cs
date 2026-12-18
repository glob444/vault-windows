using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Vault.Core;

namespace Vault.Core.Tests;

public sealed class PlatformFilesTests
{
    // ---- exclusive create, write, flush, read back ----

    [Fact]
    public void CreateExclusiveCreatesOnceAndRefusesAnExistingName()
    {
        using var folder = new TempDirectory();
        var path = folder.File("staged.tmp");
        using (var handle = PlatformFiles.CreateExclusive(path))
        {
            Assert.False(handle.IsInvalid);
            var second = Assert.Throws<PlatformException>(() => PlatformFiles.CreateExclusive(path));
            Assert.True(second.IsAlreadyExists);
            Assert.Equal("CreateFile", second.Operation);
        }
        // Still refused after the first handle is closed: the file exists.
        Assert.True(Assert.Throws<PlatformException>(() => PlatformFiles.CreateExclusive(path)).IsAlreadyExists);
        Directory.CreateDirectory(folder.File("taken"));
        Assert.Throws<PlatformException>(() => PlatformFiles.CreateExclusive(folder.File("taken")));
        Assert.True(Assert.Throws<PlatformException>(() => PlatformFiles.CreateExclusive(Path.Combine(folder.Path, "missing", "x"))).IsNotFound);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(511)]
    [InlineData(512)]
    [InlineData(4095)]
    [InlineData(4096)]
    [InlineData(4097)]
    [InlineData(65536)]
    [InlineData(65537)]
    [InlineData(1_000_003)]
    public void WrittenAndFlushedBytesReadBackUncachedWhileTheWriterIsStillOpen(int length)
    {
        using var folder = new TempDirectory();
        var path = folder.File("data.bin");
        var data = RandomNumberGenerator.GetBytes(length);
        using var handle = PlatformFiles.CreateExclusive(path);
        PlatformFiles.Write(handle, data);
        PlatformFiles.Flush(handle);
        // The Swift writer reads the staged file back before it closes its descriptor.
        Assert.Equal(data, PlatformFiles.ReadAllBytesUncached(path));
        // A second write continues where the first ended.
        PlatformFiles.Write(handle, [1, 2, 3]);
        PlatformFiles.Flush(handle);
        Assert.Equal([.. data, 1, 2, 3], PlatformFiles.ReadAllBytesUncached(path));
    }

    [Fact]
    public void ReadAllBytesUncachedReportsAMissingFile()
    {
        using var folder = new TempDirectory();
        Assert.True(Assert.Throws<PlatformException>(() => PlatformFiles.ReadAllBytesUncached(folder.File("absent.bin"))).IsNotFound);
    }

    [Fact]
    public void FlushWorksOnAFolderHandle()
    {
        using var folder = new TempDirectory();
        using (var directory = PlatformFiles.OpenDirectory(folder.Path))
        {
            File.WriteAllText(folder.File("a.txt"), "a");
            PlatformFiles.Flush(directory);
            // The open folder handle blocks neither renames nor deletes inside the folder ...
            File.Move(folder.File("a.txt"), folder.File("b.txt"));
            File.Delete(folder.File("b.txt"));
            PlatformFiles.Flush(directory);
        }
        PlatformFiles.FlushDirectory(folder.Path);
        // ... nor a rename of the folder itself.
        var inner = folder.File("inner");
        Directory.CreateDirectory(inner);
        using (PlatformFiles.OpenDirectory(inner))
        {
            Directory.Move(inner, folder.File("renamed"));
        }
        Assert.True(Directory.Exists(folder.File("renamed")));
    }

    [Fact]
    public async Task OpenDirectoryRefusesFilesMissingPathsAndLinksWhenAsked()
    {
        using var folder = new TempDirectory();
        File.WriteAllText(folder.File("file.txt"), "x");
        Assert.Equal(PlatformNative.ErrorDirectory, Assert.Throws<PlatformException>(() => PlatformFiles.OpenDirectory(folder.File("file.txt"))).NativeErrorCode);
        Assert.True(Assert.Throws<PlatformException>(() => PlatformFiles.OpenDirectory(folder.File("absent"))).IsNotFound);
        Assert.True(Assert.Throws<PlatformException>(() => PlatformFiles.FlushDirectory(folder.File("absent"))).IsNotFound);

        var target = folder.File("target");
        var link = folder.File("link");
        Directory.CreateDirectory(target);
        await PlatformTestSupport.CreateJunctionAsync(link, target);
        try
        {
            using (PlatformFiles.OpenDirectory(link)) { } // followed by default
            var refused = Assert.Throws<PlatformException>(() => PlatformFiles.OpenDirectory(link, followLinks: false));
            Assert.Equal(PlatformNative.ErrorReparsePointEncountered, refused.NativeErrorCode);
            using (PlatformFiles.OpenDirectory(target, followLinks: false)) { }
        }
        finally { PlatformTestSupport.RemoveJunction(link); }
    }

    // ---- link, rename, unlink ----

    [Fact]
    public void HardLinkKeepsTheOldBytesWhenTheNameIsReplaced()
    {
        // The exact sequence of AtomicFileWriter.write, with the staged handle open throughout.
        using var folder = new TempDirectory();
        var url = folder.File("vault.bin");
        var staged = folder.File(".vault.bin.token.tmp");
        var previous = folder.File(".vault.bin.token.rollback");
        File.WriteAllBytes(url, [1, 1, 1]);

        using (var descriptor = PlatformFiles.CreateExclusive(staged))
        using (var directory = PlatformFiles.OpenDirectory(folder.Path))
        {
            PlatformFiles.Write(descriptor, [2, 2, 2, 2]);
            PlatformFiles.Flush(descriptor);
            Assert.Equal([2, 2, 2, 2], PlatformFiles.ReadAllBytesUncached(staged));
            PlatformFiles.CreateHardLink(url, previous);
            PlatformFiles.Flush(directory);
            PlatformFiles.Rename(staged, url);
            PlatformFiles.Flush(directory);
            Assert.Equal([2, 2, 2, 2], PlatformFiles.ReadAllBytesUncached(url));
            Assert.Equal([1, 1, 1], PlatformFiles.ReadAllBytesUncached(previous));
            Assert.False(File.Exists(staged));
            // Roll back: the old bytes return under the real name.
            PlatformFiles.Rename(previous, url);
            PlatformFiles.Flush(directory);
            Assert.Equal([1, 1, 1], PlatformFiles.ReadAllBytesUncached(url));
            Assert.False(File.Exists(previous));
        }
        Assert.Equal(["vault.bin"], Directory.GetFileSystemEntries(folder.Path).Select(Path.GetFileName));
    }

    [Fact]
    public void HardLinkTellsAMissingSourceFromOtherFailures()
    {
        using var folder = new TempDirectory();
        var missing = Assert.Throws<PlatformException>(() => PlatformFiles.CreateHardLink(folder.File("absent.bin"), folder.File("link.bin")));
        Assert.True(missing.IsNotFound);
        Assert.Equal("CreateHardLink", missing.Operation);
        Assert.False(File.Exists(folder.File("link.bin")));

        File.WriteAllText(folder.File("a.bin"), "a");
        File.WriteAllText(folder.File("b.bin"), "b");
        var taken = Assert.Throws<PlatformException>(() => PlatformFiles.CreateHardLink(folder.File("a.bin"), folder.File("b.bin")));
        Assert.True(taken.IsAlreadyExists);
        Assert.False(taken.IsNotFound);
        Assert.Equal("b", File.ReadAllText(folder.File("b.bin")));

        PlatformFiles.CreateHardLink(folder.File("a.bin"), folder.File("c.bin"));
        File.WriteAllText(folder.File("a.bin"), "changed");
        Assert.Equal("changed", File.ReadAllText(folder.File("c.bin"))); // one file, two names
        Assert.Equal(PathKind.File, PlatformFiles.GetKind(folder.File("c.bin")));
    }

    [Fact]
    public void RenameReplacesAFileAndNeverAFolder()
    {
        using var folder = new TempDirectory();
        File.WriteAllText(folder.File("new"), "new");
        PlatformFiles.Rename(folder.File("new"), folder.File("fresh")); // destination absent: a plain rename
        Assert.Equal("new", File.ReadAllText(folder.File("fresh")));

        File.WriteAllText(folder.File("old"), "old");
        PlatformFiles.Rename(folder.File("fresh"), folder.File("old"));
        Assert.Equal("new", File.ReadAllText(folder.File("old")));
        Assert.False(File.Exists(folder.File("fresh")));

        Directory.CreateDirectory(folder.File("dir"));
        File.WriteAllText(folder.File("file"), "x");
        Assert.Throws<PlatformException>(() => PlatformFiles.Rename(folder.File("file"), folder.File("dir")));
        Assert.True(Directory.Exists(folder.File("dir")));
        Assert.Equal("x", File.ReadAllText(folder.File("file")));
        Assert.True(Assert.Throws<PlatformException>(() => PlatformFiles.Rename(folder.File("absent"), folder.File("old"))).IsNotFound);
        Assert.Equal("new", File.ReadAllText(folder.File("old")));
    }

    [Fact]
    public void RenameAcrossVolumesFailsInsteadOfCopying()
    {
        using var folder = new TempDirectory();
        var source = folder.File("source.bin");
        File.WriteAllText(source, "kept");
        // This needs a second volume the user may write to. On a PC with a single drive there is
        // none and nothing can be checked here: the loop body then never runs.
        var own = Path.GetPathRoot(Path.GetFullPath(folder.Path))!;
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable) || !drive.IsReady) continue;
            if (string.Equals(drive.Name, own, StringComparison.OrdinalIgnoreCase)) continue;
            string other;
            try { other = Directory.CreateDirectory(Path.Combine(drive.Name, "vault-test-" + Guid.NewGuid().ToString("N"))).FullName; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
            try
            {
                var destination = Path.Combine(other, "moved.bin");
                var replace = Assert.Throws<PlatformException>(() => PlatformFiles.Rename(source, destination));
                Assert.True(replace.IsNotSameVolume, replace.Message);
                var exclusive = Assert.Throws<PlatformException>(() => PlatformFiles.RenameNoReplace(source, destination));
                Assert.True(exclusive.IsNotSameVolume, exclusive.Message);
                var link = Assert.Throws<PlatformException>(() => PlatformFiles.CreateHardLink(source, destination));
                Assert.True(link.IsNotSameVolume, link.Message);
                Assert.False(File.Exists(destination));
                Assert.Equal("kept", File.ReadAllText(source));
            }
            finally
            {
                Directory.Delete(other, recursive: true);
            }
        }
    }

    [Fact]
    public void RenameReplacesAFileThatAnotherProgramHoldsOpen()
    {
        // What a virus scanner, a backup tool or a second reader does to the vault file. POSIX
        // rename does not care. Windows allows it whenever the other program opened the file
        // "sharing delete", which is how such tools and ReadAllBytesUncached open files.
        using var folder = new TempDirectory();
        var url = folder.File("vault.bin");
        File.WriteAllBytes(url, [1, 1, 1]);
        foreach (var access in new[] { FileAccess.Read, FileAccess.ReadWrite })
        {
            foreach (var share in new[] { FileShare.Delete, FileShare.Read | FileShare.Delete, FileShare.ReadWrite | FileShare.Delete })
            {
                var before = File.ReadAllBytes(url);
                var staged = folder.File("staged.tmp");
                byte[] after = [.. before, (byte)(before.Length + 1)];
                File.WriteAllBytes(staged, after);
                using (var reader = new FileStream(url, FileMode.Open, access, share))
                {
                    PlatformFiles.Rename(staged, url);
                    Assert.False(File.Exists(staged));
                    Assert.Equal(after, PlatformFiles.ReadAllBytesUncached(url)); // the name gives the new file
                    var old = new byte[before.Length + 8];
                    Assert.Equal(before.Length, reader.Read(old)); // the open handle still gives the old one
                    Assert.Equal(before, old[..before.Length]);
                }
                Assert.Equal(after, File.ReadAllBytes(url));
                Assert.Equal(["vault.bin"], Directory.GetFileSystemEntries(folder.Path).Select(Path.GetFileName));
            }
        }
    }

    [Fact]
    public void RenameIsRefusedCleanlyWhileTheDestinationIsOpenWithoutSharingDelete()
    {
        // The limit of Windows: a program that opened the file without "share delete" (as
        // File.ReadAllBytes and File.OpenRead do) blocks its replacement until it closes it.
        using var folder = new TempDirectory();
        var url = folder.File("vault.bin");
        var staged = folder.File("staged.tmp");
        File.WriteAllBytes(url, [1, 1, 1]);
        File.WriteAllBytes(staged, [2, 2]);
        foreach (var share in new[] { FileShare.None, FileShare.Read, FileShare.ReadWrite })
        {
            using (new FileStream(url, FileMode.Open, FileAccess.Read, share))
            {
                var refused = Assert.Throws<PlatformException>(() => PlatformFiles.Rename(staged, url));
                Assert.True(refused.IsAccessDenied, refused.Message);
                Assert.Equal("MoveFileEx", refused.Operation);
            }
            // Nothing happened: both files are as they were, and the same call works once the reader is gone.
            Assert.Equal([1, 1, 1], File.ReadAllBytes(url));
            Assert.Equal([2, 2], File.ReadAllBytes(staged));
        }
        PlatformFiles.Rename(staged, url);
        Assert.Equal([2, 2], File.ReadAllBytes(url));

        // The source, too, must be open "sharing delete" if it is open at all (CreateExclusive does that).
        File.WriteAllBytes(staged, [3]);
        using (new FileStream(staged, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            Assert.True(Assert.Throws<PlatformException>(() => PlatformFiles.Rename(staged, url)).IsSharingViolation);
        }
        Assert.Equal([2, 2], File.ReadAllBytes(url));
    }

    [Fact]
    public void RenameReplacesAReadOnlyFile()
    {
        using var folder = new TempDirectory();
        var url = folder.File("vault.bin");
        var staged = folder.File("staged.tmp");
        File.WriteAllText(url, "old");
        File.WriteAllText(staged, "new");
        File.SetAttributes(url, FileAttributes.ReadOnly);
        try
        {
            PlatformFiles.Rename(staged, url);
            Assert.Equal("new", File.ReadAllText(url));
            Assert.False(File.Exists(staged));
            Assert.False(File.GetAttributes(url).HasFlag(FileAttributes.ReadOnly)); // the mark belonged to the old file
        }
        finally
        {
            File.SetAttributes(url, FileAttributes.Normal); // or the folder could not be removed
        }
    }

    [Fact]
    public void RenameNoReplaceMovesFilesAndFoldersButNeverOverAnything()
    {
        using var folder = new TempDirectory();
        Directory.CreateDirectory(folder.File("store"));
        File.WriteAllText(Path.Combine(folder.Path, "store", "vault.bin"), "v");
        PlatformFiles.RenameNoReplace(folder.File("store"), folder.File("store before recovery"));
        Assert.Equal("v", File.ReadAllText(Path.Combine(folder.Path, "store before recovery", "vault.bin")));
        Assert.False(Directory.Exists(folder.File("store")));

        Directory.CreateDirectory(folder.File("store"));
        var taken = Assert.Throws<PlatformException>(() => PlatformFiles.RenameNoReplace(folder.File("store before recovery"), folder.File("store")));
        Assert.True(taken.IsAlreadyExists);
        File.WriteAllText(folder.File("a"), "a");
        File.WriteAllText(folder.File("b"), "b");
        Assert.True(Assert.Throws<PlatformException>(() => PlatformFiles.RenameNoReplace(folder.File("a"), folder.File("b"))).IsAlreadyExists);
        Assert.Equal("b", File.ReadAllText(folder.File("b")));
        Assert.True(Assert.Throws<PlatformException>(() => PlatformFiles.RenameNoReplace(folder.File("absent"), folder.File("c"))).IsNotFound);
    }

    [Fact]
    public void ExchangeSwapsTwoFoldersAndUndoesItselfOnFailure()
    {
        using var folder = new TempDirectory();
        var staged = folder.File("Vault Before Recovery");
        var store = folder.File("Vault");
        Directory.CreateDirectory(staged);
        Directory.CreateDirectory(store);
        File.WriteAllText(Path.Combine(staged, "vault.bin"), "restored");
        File.WriteAllText(Path.Combine(store, "vault.bin"), "old");

        PlatformFiles.Exchange(staged, store);
        Assert.Equal("restored", File.ReadAllText(Path.Combine(store, "vault.bin")));
        Assert.Equal("old", File.ReadAllText(Path.Combine(staged, "vault.bin")));
        Assert.Equal(2, Directory.GetFileSystemEntries(folder.Path).Length); // no temporary name left behind

        PlatformFiles.Exchange(staged + Path.DirectorySeparatorChar, store); // swapping back; a trailing separator is fine
        Assert.Equal("old", File.ReadAllText(Path.Combine(store, "vault.bin")));

        // Second name missing: the first is put back and the original error is reported.
        var failure = Assert.Throws<PlatformException>(() => PlatformFiles.Exchange(store, folder.File("absent")));
        Assert.True(failure.IsNotFound);
        Assert.Equal("old", File.ReadAllText(Path.Combine(store, "vault.bin")));
        Assert.Equal(2, Directory.GetFileSystemEntries(folder.Path).Length);
        // First name missing: nothing happens at all.
        Assert.True(Assert.Throws<PlatformException>(() => PlatformFiles.Exchange(folder.File("absent"), store)).IsNotFound);
        Assert.Equal(2, Directory.GetFileSystemEntries(folder.Path).Length);

        // Files can be exchanged too.
        File.WriteAllText(folder.File("one"), "1");
        File.WriteAllText(folder.File("two"), "2");
        PlatformFiles.Exchange(folder.File("one"), folder.File("two"));
        Assert.Equal("2", File.ReadAllText(folder.File("one")));
        Assert.Equal("1", File.ReadAllText(folder.File("two")));
    }

    [Fact]
    public void ExchangeUndoesTheFirstStepWhenTheLastOneFails()
    {
        using var folder = new TempDirectory();
        var first = folder.File("first");
        var second = folder.File("second");
        Directory.CreateDirectory(first);
        Directory.CreateDirectory(second);
        File.WriteAllText(Path.Combine(first, "a.txt"), "first");
        File.WriteAllText(Path.Combine(second, "b.txt"), "second");
        // An open file without delete sharing inside "second" makes Windows refuse to rename that folder.
        using (new FileStream(Path.Combine(second, "b.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Throws<PlatformException>(() => PlatformFiles.Exchange(first, second));
        }
        Assert.Equal("first", File.ReadAllText(Path.Combine(first, "a.txt")));
        Assert.Equal("second", File.ReadAllText(Path.Combine(second, "b.txt")));
        Assert.Equal(2, Directory.GetFileSystemEntries(folder.Path).Length);
    }

    [Fact]
    public void DeleteFileFailsForAMissingFileLikeUnlink()
    {
        using var folder = new TempDirectory();
        File.WriteAllText(folder.File("x"), "x");
        PlatformFiles.DeleteFile(folder.File("x"));
        Assert.False(File.Exists(folder.File("x")));
        var missing = Assert.Throws<PlatformException>(() => PlatformFiles.DeleteFile(folder.File("x")));
        Assert.True(missing.IsNotFound);
        Assert.Equal("DeleteFile", missing.Operation);
        Directory.CreateDirectory(folder.File("dir"));
        Assert.Throws<PlatformException>(() => PlatformFiles.DeleteFile(folder.File("dir")));
        Assert.True(Directory.Exists(folder.File("dir")));
    }

    [Fact]
    public void DeleteFileRemovesTheNameAtOnceEvenWhileTheFileIsOpen()
    {
        // AtomicFileWriter unlinks the new file during a rollback while its descriptor is still
        // open, and its cleanup removes the staged file the same way.
        using var folder = new TempDirectory();
        var path = folder.File("staged.tmp");
        using (var descriptor = PlatformFiles.CreateExclusive(path))
        {
            PlatformFiles.Write(descriptor, [1, 2, 3]);
            PlatformFiles.DeleteFile(path);
            Assert.Equal(PathKind.Missing, PlatformFiles.GetKind(path));
            Assert.Empty(Directory.GetFileSystemEntries(folder.Path));
            PlatformFiles.Write(descriptor, [4]); // the handle still works, as on POSIX
            PlatformFiles.Flush(descriptor);
            // The name is free again immediately.
            using var second = PlatformFiles.CreateExclusive(path);
            PlatformFiles.Write(second, [9]);
        }
        Assert.Equal([9], File.ReadAllBytes(path));
        Assert.True(Assert.Throws<PlatformException>(() => PlatformFiles.CreateExclusive(path)).IsAlreadyExists);
    }

    // ---- lstat, realpath ----

    [Fact]
    public async Task KindLooksAtThePathItselfAndNeverThroughALink()
    {
        using var folder = new TempDirectory();
        var target = folder.File("target");
        var link = folder.File("link");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "inside.txt"), "x");
        Assert.Equal(PathKind.Directory, PlatformFiles.GetKind(target));
        Assert.Equal(PathKind.Directory, PlatformFiles.GetKind(target + Path.DirectorySeparatorChar));
        Assert.Equal(PathKind.File, PlatformFiles.GetKind(Path.Combine(target, "inside.txt")));
        Assert.Equal(PathKind.Missing, PlatformFiles.GetKind(folder.File("absent")));
        Assert.Equal(PathKind.Missing, PlatformFiles.GetKind(Path.Combine(folder.Path, "absent", "below")));
        Assert.Equal(PathKind.Missing, PlatformFiles.GetKind(folder.File("what?")));
        Assert.Equal(PathKind.Directory, PlatformFiles.GetKind(Path.GetPathRoot(Path.GetFullPath(folder.Path))!));

        await PlatformTestSupport.CreateJunctionAsync(link, target);
        try
        {
            Assert.Equal(PathKind.ReparsePoint, PlatformFiles.GetKind(link));
            Assert.Equal(PathKind.ReparsePoint, PlatformFiles.GetKind(link + Path.DirectorySeparatorChar));
            // Like lstat: a link on the way is followed, only the last name is examined.
            Assert.Equal(PathKind.File, PlatformFiles.GetKind(Path.Combine(link, "inside.txt")));

            Assert.Equal(link, PlatformFiles.FindReparsePoint(Path.Combine(link, "inside.txt"), folder.Path));
            Assert.Equal(link, PlatformFiles.FindReparsePoint(link, folder.Path));
            Assert.Equal(link, PlatformFiles.FindReparsePoint(Path.Combine(link, "not", "there"), folder.Path));
            Assert.Null(PlatformFiles.FindReparsePoint(Path.Combine(target, "inside.txt"), folder.Path));
            Assert.Null(PlatformFiles.FindReparsePoint(Path.Combine(target, "not", "there"), folder.Path));
            Assert.Null(PlatformFiles.FindReparsePoint(folder.Path, folder.Path));
            // The trusted root itself is not examined, even when it is a link.
            Assert.Null(PlatformFiles.FindReparsePoint(Path.Combine(link, "inside.txt"), link));
            Assert.Throws<ArgumentException>(() => PlatformFiles.FindReparsePoint(folder.Path, target));
            Assert.Throws<ArgumentException>(() => PlatformFiles.FindReparsePoint(target + "-sibling", target));

            var real = PlatformFiles.ResolveFinalPath(Path.Combine(target, "inside.txt"));
            Assert.Equal(real, PlatformFiles.ResolveFinalPath(Path.Combine(link, "inside.txt")));
            Assert.Equal(PlatformFiles.ResolveFinalPath(target), PlatformFiles.ResolveFinalPath(link));
            Assert.EndsWith(Path.Combine("target", "inside.txt"), real, StringComparison.Ordinal);
            Assert.False(real.StartsWith(@"\\?\", StringComparison.Ordinal));
            Assert.True(File.Exists(real));
        }
        finally { PlatformTestSupport.RemoveJunction(link); }
        Assert.True(Assert.Throws<PlatformException>(() => PlatformFiles.ResolveFinalPath(folder.File("absent"))).IsNotFound);
    }

    [Fact]
    public void LongPathsWork()
    {
        using var folder = new TempDirectory();
        var deep = folder.Path;
        while (deep.Length < 300) deep = Path.Combine(deep, new string('d', 40));
        Directory.CreateDirectory(deep);
        var path = Path.Combine(deep, "file.bin");
        using (var handle = PlatformFiles.CreateExclusive(path))
        {
            PlatformFiles.Write(handle, [9, 8, 7]);
            PlatformFiles.Flush(handle);
        }
        Assert.Equal([9, 8, 7], PlatformFiles.ReadAllBytesUncached(path));
        Assert.Equal(PathKind.File, PlatformFiles.GetKind(path));
        PlatformFiles.CreateHardLink(path, path + ".link");
        PlatformFiles.Rename(path + ".link", path);
        PlatformFiles.FlushDirectory(deep);
        Assert.True(PlatformFiles.IsOwnedByCurrentUser(path));
        PlatformFiles.RestrictToCurrentUser(path);
        Assert.True(PlatformFiles.IsRestrictedToCurrentUser(path));
        Assert.Equal(path, PlatformFiles.ResolveFinalPath(path), ignoreCase: true);
        PlatformFiles.DeleteFile(path);
    }

    // ---- owner and access list ----

    [Fact]
    public void OwnershipIsReadFromTheFileItself()
    {
        using var folder = new TempDirectory();
        File.WriteAllText(folder.File("mine.txt"), "x");
        Assert.True(PlatformFiles.IsOwnedByCurrentUser(folder.File("mine.txt")));
        Assert.True(PlatformFiles.IsOwnedByCurrentUser(folder.Path));
        // The Windows folder belongs to the system's installer, whoever runs the test.
        Assert.False(PlatformFiles.IsOwnedByCurrentUser(Environment.GetFolderPath(Environment.SpecialFolder.Windows)));
        Assert.False(PlatformFiles.IsOwnedByCurrentUser(Path.Combine(Environment.SystemDirectory, "kernel32.dll")));
        Assert.True(Assert.Throws<PlatformException>(() => PlatformFiles.IsOwnedByCurrentUser(folder.File("absent"))).IsNotFound);
    }

    [Fact]
    public void RestrictingAFileLeavesOnlyTheCurrentUserInItsAccessList()
    {
        using var folder = new TempDirectory();
        var path = folder.File("binding.json");
        File.WriteAllText(path, "{}");
        Assert.False(PlatformFiles.IsRestrictedToCurrentUser(path)); // the Temp folder also lets SYSTEM and Administrators in

        PlatformFiles.RestrictToCurrentUser(path);
        Assert.True(PlatformFiles.IsRestrictedToCurrentUser(path));
        AssertOnlyCurrentUser(new FileInfo(path).GetAccessControl(), inherited: false);
        Assert.Equal("{}", File.ReadAllText(path)); // still ours to read and write
        File.WriteAllText(path, "{\"a\":1}");
        PlatformFiles.RestrictToCurrentUser(path); // again: nothing to do, no error
        Assert.True(PlatformFiles.IsRestrictedToCurrentUser(path));
        Assert.True(Assert.Throws<PlatformException>(() => PlatformFiles.RestrictToCurrentUser(folder.File("absent"))).IsNotFound);
        Assert.True(Assert.Throws<PlatformException>(() => PlatformFiles.IsRestrictedToCurrentUser(folder.File("absent"))).IsNotFound);
    }

    [Fact]
    public void RestrictingAFolderCoversWhatIsInsideNowAndLater()
    {
        using var folder = new TempDirectory();
        var profile = folder.File("profile");
        Directory.CreateDirectory(Path.Combine(profile, "sub"));
        File.WriteAllText(Path.Combine(profile, "before.txt"), "x");
        File.WriteAllText(Path.Combine(profile, "sub", "deep.txt"), "x");
        Assert.False(PlatformFiles.IsRestrictedToCurrentUser(profile));

        PlatformFiles.RestrictToCurrentUser(profile);
        File.WriteAllText(Path.Combine(profile, "after.txt"), "x");
        Directory.CreateDirectory(Path.Combine(profile, "later"));
        Assert.True(PlatformFiles.IsRestrictedToCurrentUser(profile));
        AssertOnlyCurrentUser(new DirectoryInfo(profile).GetAccessControl(), inherited: false);
        foreach (var inside in new[] { "before.txt", "after.txt", Path.Combine("sub", "deep.txt") })
        {
            Assert.True(PlatformFiles.IsRestrictedToCurrentUser(Path.Combine(profile, inside)), inside);
            AssertOnlyCurrentUser(new FileInfo(Path.Combine(profile, inside)).GetAccessControl(), inherited: true);
        }
        foreach (var inside in new[] { "sub", "later" })
            Assert.True(PlatformFiles.IsRestrictedToCurrentUser(Path.Combine(profile, inside)), inside);
        PlatformFiles.RestrictToCurrentUser(profile);
        Assert.True(PlatformFiles.IsRestrictedToCurrentUser(profile));
        Assert.False(PlatformFiles.IsRestrictedToCurrentUser(folder.Path)); // the parent is untouched
    }

    [Fact]
    public void CreateExclusiveCanRestrictTheFileFromTheStart()
    {
        using var folder = new TempDirectory();
        var path = folder.File("seed.json");
        using (var handle = PlatformFiles.CreateExclusive(path, currentUserOnly: true))
        {
            Assert.True(PlatformFiles.IsRestrictedToCurrentUser(path));
            PlatformFiles.Write(handle, [1]);
        }
        AssertOnlyCurrentUser(new FileInfo(path).GetAccessControl(), inherited: false);
        Assert.True(PlatformFiles.IsOwnedByCurrentUser(path));
        Assert.Equal([1], File.ReadAllBytes(path));
    }

    [Fact]
    public async Task SecurityChangesRefuseALinkAndLeaveItsTargetAlone()
    {
        using var folder = new TempDirectory();
        var target = folder.File("target");
        var link = folder.File("link");
        Directory.CreateDirectory(target);
        await PlatformTestSupport.CreateJunctionAsync(link, target);
        try
        {
            var restrict = Assert.Throws<PlatformException>(() => PlatformFiles.RestrictToCurrentUser(link));
            Assert.Equal(PlatformNative.ErrorReparsePointEncountered, restrict.NativeErrorCode);
            var label = Assert.Throws<PlatformException>(() => PlatformFiles.AllowLowIntegrityWrites(link));
            Assert.Equal(PlatformNative.ErrorReparsePointEncountered, label.NativeErrorCode);
            Assert.False(PlatformFiles.IsRestrictedToCurrentUser(link));
            Assert.False(PlatformFiles.IsRestrictedToCurrentUser(target));
            Assert.True(PlatformFiles.IsOwnedByCurrentUser(link)); // the link's own owner: we made it
        }
        finally { PlatformTestSupport.RemoveJunction(link); }
    }

    [Fact]
    public async Task AllowRestrictedAccessAddsOneReadEntryForTheUsersGroupAndChangesNothingElse()
    {
        using var folder = new TempDirectory();
        var tree = folder.File("helper");
        Directory.CreateDirectory(Path.Combine(tree, "inner"));
        File.WriteAllText(Path.Combine(tree, "inner", "existing.js"), "x");
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        static List<FileSystemAccessRule> Rules(FileSystemSecurity security) =>
            [.. security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()];
        var before = Rules(new DirectoryInfo(tree).GetAccessControl());
        Assert.DoesNotContain(before, rule => rule.IdentityReference.Equals(users));

        PlatformFiles.AllowRestrictedAccess(tree);
        PlatformFiles.AllowRestrictedAccess(tree); // again: nothing is added twice
        var after = Rules(new DirectoryInfo(tree).GetAccessControl());
        var added = Assert.Single(after, rule => rule.IdentityReference.Equals(users));
        Assert.Equal(AccessControlType.Allow, added.AccessControlType);
        // Read and execute, never more: a restricted child can write nowhere.
        Assert.Equal(FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize, added.FileSystemRights);
        Assert.Equal(InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, added.InheritanceFlags);
        Assert.False(added.IsInherited);
        // Every entry that was there before is still there, unchanged.
        Assert.Equal(before.Count + 1, after.Count);
        foreach (var rule in before)
        {
            Assert.Contains(after, kept => kept.IdentityReference.Equals(rule.IdentityReference) && kept.FileSystemRights == rule.FileSystemRights
                && kept.AccessControlType == rule.AccessControlType && kept.IsInherited == rule.IsInherited && kept.InheritanceFlags == rule.InheritanceFlags);
        }
        Assert.False(new DirectoryInfo(tree).GetAccessControl().AreAccessRulesProtected); // it still inherits from its parent

        // What is inside, and what is created later, gets it by inheritance.
        File.WriteAllText(Path.Combine(tree, "later.js"), "x");
        foreach (var file in new[] { Path.Combine(tree, "inner", "existing.js"), Path.Combine(tree, "later.js") })
        {
            var inherited = Assert.Single(Rules(new FileInfo(file).GetAccessControl()), rule => rule.IdentityReference.Equals(users));
            Assert.True(inherited.IsInherited);
            Assert.Equal(FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize, inherited.FileSystemRights);
        }
        // Inside an opened tree there is nothing to add, for a folder or for a file.
        PlatformFiles.AllowRestrictedAccess(Path.Combine(tree, "inner"));
        PlatformFiles.AllowRestrictedAccess(Path.Combine(tree, "later.js"));
        Assert.All(Rules(new DirectoryInfo(Path.Combine(tree, "inner")).GetAccessControl()), rule => Assert.True(rule.IsInherited));
        Assert.All(Rules(new FileInfo(Path.Combine(tree, "later.js")).GetAccessControl()), rule => Assert.True(rule.IsInherited));

        // A single file gets an entry that is not inheritable.
        var single = folder.File("single.bin");
        File.WriteAllText(single, "x");
        PlatformFiles.AllowRestrictedAccess(single);
        var onFile = Assert.Single(Rules(new FileInfo(single).GetAccessControl()), rule => rule.IdentityReference.Equals(users));
        Assert.Equal(InheritanceFlags.None, onFile.InheritanceFlags);
        Assert.False(onFile.IsInherited);

        // A folder that the Users group can already read, in the two-entry shape Windows gives Program Files
        // (one entry for the folder, one with generic rights for what is inside), is left exactly as it is.
        var installed = folder.File("installed");
        Directory.CreateDirectory(installed);
        var shape = new DirectorySecurity();
        shape.SetSecurityDescriptorSddlForm($"D:P(A;;0x1200a9;;;BU)(A;OICIIO;GXGR;;;BU)(A;OICI;FA;;;{PlatformFiles.CurrentUserSid})");
        new DirectoryInfo(installed).SetAccessControl(shape);
        var shaped = new DirectoryInfo(installed).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        PlatformFiles.AllowRestrictedAccess(installed);
        Assert.Equal(shaped, new DirectoryInfo(installed).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access));
        // Readable for the folder alone is not enough: the content would stay closed, so the entry is added.
        var shallow = folder.File("shallow");
        Directory.CreateDirectory(shallow);
        shape.SetSecurityDescriptorSddlForm($"D:P(A;;0x1200a9;;;BU)(A;OICI;FA;;;{PlatformFiles.CurrentUserSid})");
        new DirectoryInfo(shallow).SetAccessControl(shape);
        PlatformFiles.AllowRestrictedAccess(shallow);
        Assert.Contains(Rules(new DirectoryInfo(shallow).GetAccessControl()), rule => rule.IdentityReference.Equals(users)
            && rule.InheritanceFlags == (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit));

        // It combines with the owner-only list, and the result is no longer "the user alone".
        var locked = folder.File("locked");
        Directory.CreateDirectory(locked);
        PlatformFiles.RestrictToCurrentUser(locked);
        Assert.True(PlatformFiles.IsRestrictedToCurrentUser(locked));
        PlatformFiles.AllowRestrictedAccess(locked);
        Assert.False(PlatformFiles.IsRestrictedToCurrentUser(locked));
        Assert.Equal(2, Rules(new DirectoryInfo(locked).GetAccessControl()).Count);
        Assert.True(new DirectoryInfo(locked).GetAccessControl().AreAccessRulesProtected);

        Assert.True(Assert.Throws<PlatformException>(() => PlatformFiles.AllowRestrictedAccess(folder.File("absent"))).IsNotFound);
        var link = folder.File("link");
        await PlatformTestSupport.CreateJunctionAsync(link, tree);
        try
        {
            var refused = Assert.Throws<PlatformException>(() => PlatformFiles.AllowRestrictedAccess(link));
            Assert.Equal(PlatformNative.ErrorReparsePointEncountered, refused.NativeErrorCode);
            refused = Assert.Throws<PlatformException>(() => PlatformFiles.DenyLowIntegrityAccess(link));
            Assert.Equal(PlatformNative.ErrorReparsePointEncountered, refused.NativeErrorCode);
            Assert.False(PlatformFiles.IsLowIntegrityAccessDenied(link));
        }
        finally { PlatformTestSupport.RemoveJunction(link); }
    }

    /// <summary>
    /// The label on Vault's data folder must hold for every file in it, however the storage code creates and
    /// replaces them. The steps are those of AtomicFileWriter and VaultRecovery; that a low-integrity process is
    /// really kept out of such files is tested with the real helper in PlatformSandboxedProcessTests and
    /// HelperConfinementTests.
    /// </summary>
    [Fact]
    public void DenyLowIntegrityAccessCoversATreeThroughEveryWayVaultWritesItsFiles()
    {
        using var folder = new TempDirectory();
        var vault = folder.File("Vault");
        var store = Path.Combine(vault, "vault.bin");
        Directory.CreateDirectory(Path.Combine(vault, "Kept", "2026"));
        Directory.CreateDirectory(Path.Combine(vault, "Attachments"));
        File.WriteAllText(store, "first");
        File.WriteAllText(Path.Combine(vault, "Kept", "2026", "old.bin"), "x");
        Assert.False(PlatformFiles.IsLowIntegrityAccessDenied(vault));
        Assert.False(PlatformFiles.IsLowIntegrityAccessDenied(store));

        PlatformFiles.DenyLowIntegrityAccess(vault);
        // Everything that was there.
        foreach (var inside in new[] { "", "vault.bin", "Kept", Path.Combine("Kept", "2026"), Path.Combine("Kept", "2026", "old.bin"), "Attachments" })
            Assert.True(PlatformFiles.IsLowIntegrityAccessDenied(Path.Combine(vault, inside)), inside);
        Assert.False(PlatformFiles.IsLowIntegrityAccessDenied(folder.Path)); // the parent is untouched

        // Everything created later, with or without an access list of its own.
        File.WriteAllText(Path.Combine(vault, "Attachments", "new.png"), "x");
        Directory.CreateDirectory(Path.Combine(vault, "Attachments", "sub"));
        File.WriteAllText(Path.Combine(vault, "Attachments", "sub", "deep.png"), "x");
        foreach (var inside in new[] { Path.Combine("Attachments", "new.png"), Path.Combine("Attachments", "sub"), Path.Combine("Attachments", "sub", "deep.png") })
            Assert.True(PlatformFiles.IsLowIntegrityAccessDenied(Path.Combine(vault, inside)), inside);

        // The atomic replace of AtomicFileWriter: staged file (user-only access list), hard link to the old
        // bytes, rename over the target. The new file, the kept old one and the target name are all labelled.
        var staged = Path.Combine(vault, ".vault.bin.staged.tmp");
        var previous = Path.Combine(vault, "vault.bin.previous");
        using (var descriptor = PlatformFiles.CreateExclusive(staged, currentUserOnly: true))
        {
            Assert.True(PlatformFiles.IsLowIntegrityAccessDenied(staged));
            PlatformFiles.Write(descriptor, "second"u8);
            PlatformFiles.Flush(descriptor);
            PlatformFiles.CreateHardLink(store, previous);
            PlatformFiles.Rename(staged, store);
        }
        Assert.Equal("second", File.ReadAllText(store));
        Assert.Equal("first", File.ReadAllText(previous));
        Assert.True(PlatformFiles.IsLowIntegrityAccessDenied(store));
        Assert.True(PlatformFiles.IsLowIntegrityAccessDenied(previous));
        Assert.True(PlatformFiles.IsRestrictedToCurrentUser(store)); // the replacement kept its own access list as well

        // Changing access lists, renaming and exchanging inside the tree leave the label alone.
        PlatformFiles.RestrictToCurrentUser(previous);
        PlatformFiles.RestrictToCurrentUser(vault);
        PlatformFiles.RenameNoReplace(previous, Path.Combine(vault, "Kept", "vault.bin.1"));
        PlatformFiles.Exchange(Path.Combine(vault, "Kept"), Path.Combine(vault, "Attachments"));
        foreach (var inside in new[] { "", "vault.bin", "Kept", "Attachments", Path.Combine("Attachments", "vault.bin.1"), Path.Combine("Attachments", "2026", "old.bin"),
                     Path.Combine("Kept", "new.png"), Path.Combine("Kept", "sub", "deep.png") })
            Assert.True(PlatformFiles.IsLowIntegrityAccessDenied(Path.Combine(vault, inside)), inside);

        // The one gap, by the design of Windows: what is MOVED in from outside keeps having no label, and a
        // second call on the (already labelled) folder does nothing, so it does not repair that either.
        var movedFile = Path.Combine(vault, "moved.bin");
        var movedFolder = Path.Combine(vault, "Restored");
        File.WriteAllText(folder.File("outside.bin"), "x");
        Directory.CreateDirectory(folder.File("outside"));
        File.WriteAllText(Path.Combine(folder.File("outside"), "inner.bin"), "x");
        PlatformFiles.Rename(folder.File("outside.bin"), movedFile);
        PlatformFiles.RenameNoReplace(folder.File("outside"), movedFolder);
        PlatformFiles.DenyLowIntegrityAccess(vault);
        Assert.False(PlatformFiles.IsLowIntegrityAccessDenied(movedFile));
        Assert.False(PlatformFiles.IsLowIntegrityAccessDenied(movedFolder));
        Assert.False(PlatformFiles.IsLowIntegrityAccessDenied(Path.Combine(movedFolder, "inner.bin")));
        // The remedy: label the moved item itself.
        PlatformFiles.DenyLowIntegrityAccess(movedFile);
        PlatformFiles.DenyLowIntegrityAccess(movedFolder);
        Assert.True(PlatformFiles.IsLowIntegrityAccessDenied(movedFile));
        Assert.True(PlatformFiles.IsLowIntegrityAccessDenied(movedFolder));
        Assert.True(PlatformFiles.IsLowIntegrityAccessDenied(Path.Combine(movedFolder, "inner.bin")));

        // A folder that only allows low-integrity writes is not "denied"; the user still reads and writes everything.
        var scratch = folder.File("scratch");
        Directory.CreateDirectory(scratch);
        PlatformFiles.AllowLowIntegrityWrites(scratch);
        Assert.False(PlatformFiles.IsLowIntegrityAccessDenied(scratch));
        File.WriteAllText(store, "third");
        Assert.Equal("third", File.ReadAllText(store));
        Assert.True(Assert.Throws<PlatformException>(() => PlatformFiles.IsLowIntegrityAccessDenied(folder.File("absent"))).IsNotFound);
    }

    /// <summary>
    /// Vault keeps the Chrome profiles inside its data folder, and Chrome's sandboxed processes must reach them: that
    /// one folder is taken out of the protection again. An item's own label must win over the one the folder above
    /// hands down, whichever call comes first and whatever happens to the folder above afterwards.
    /// </summary>
    [Fact]
    public async Task AllowLowIntegrityReadsTakesAFolderOutOfAProtectedTreeInEitherOrder()
    {
        using var folder = new TempDirectory();
        foreach (var exemptFirst in new[] { false, true })
        {
            var vault = folder.File(exemptFirst ? "second" : "first");
            var web = Path.Combine(vault, "Web"); // stands for the folder with the Chrome profiles
            Directory.CreateDirectory(Path.Combine(web, "Account", "Default"));
            File.WriteAllText(Path.Combine(web, "Account", "Default", "Preferences"), "{}");
            File.WriteAllText(Path.Combine(vault, "vault.bin"), "x");
            if (exemptFirst)
            {
                PlatformFiles.AllowLowIntegrityReads(web);
                PlatformFiles.DenyLowIntegrityAccess(vault);
            }
            else
            {
                PlatformFiles.DenyLowIntegrityAccess(vault);
                Assert.True(PlatformFiles.IsLowIntegrityAccessDenied(Path.Combine(web, "Account", "Default", "Preferences")));
                PlatformFiles.AllowLowIntegrityReads(web);
            }

            void AssertState(string step)
            {
                foreach (var inside in new[] { "", "vault.bin" })
                    Assert.True(PlatformFiles.IsLowIntegrityAccessDenied(Path.Combine(vault, inside)), $"{step}: {inside}");
                foreach (var inside in Directory.EnumerateFileSystemEntries(web, "*", SearchOption.AllDirectories).Append(web))
                    Assert.False(PlatformFiles.IsLowIntegrityAccessDenied(inside), $"{step}: {Path.GetRelativePath(vault, inside)}");
            }
            AssertState("after both calls");

            // What is created later, on either side of the border.
            Directory.CreateDirectory(Path.Combine(web, "Other", "Default"));
            File.WriteAllText(Path.Combine(web, "Other", "Default", "Cookies"), "x");
            File.WriteAllText(Path.Combine(web, "Account", "Local State"), "x");
            File.WriteAllText(Path.Combine(vault, "later.bin"), "x");
            Directory.CreateDirectory(Path.Combine(vault, "Kept"));
            AssertState("created later");
            Assert.True(PlatformFiles.IsLowIntegrityAccessDenied(Path.Combine(vault, "later.bin")));
            Assert.True(PlatformFiles.IsLowIntegrityAccessDenied(Path.Combine(vault, "Kept")));

            // Both calls again, as at every start of Vault: nothing changes.
            PlatformFiles.DenyLowIntegrityAccess(vault);
            PlatformFiles.AllowLowIntegrityReads(web);
            AssertState("called again");

            // The label of the folder above is replaced and set anew (Windows hands it down to everything inside
            // once more): the folder taken out keeps its own.
            PlatformFiles.AllowLowIntegrityWrites(vault);
            Assert.False(PlatformFiles.IsLowIntegrityAccessDenied(vault));
            PlatformFiles.DenyLowIntegrityAccess(vault);
            AssertState("label of the folder above set anew");
            Assert.True(PlatformFiles.IsLowIntegrityAccessDenied(Path.Combine(vault, "later.bin")));
        }

        // A single file can be taken out as well; the calls refuse a link and report a missing path.
        var single = Path.Combine(folder.File("first"), "vault.bin");
        PlatformFiles.AllowLowIntegrityReads(single);
        Assert.False(PlatformFiles.IsLowIntegrityAccessDenied(single));
        PlatformFiles.DenyLowIntegrityAccess(single);
        Assert.True(PlatformFiles.IsLowIntegrityAccessDenied(single));
        Assert.True(Assert.Throws<PlatformException>(() => PlatformFiles.AllowLowIntegrityReads(folder.File("absent"))).IsNotFound);
        var link = folder.File("link");
        await PlatformTestSupport.CreateJunctionAsync(link, folder.File("first"));
        try
        {
            var refused = Assert.Throws<PlatformException>(() => PlatformFiles.AllowLowIntegrityReads(link));
            Assert.Equal(PlatformNative.ErrorReparsePointEncountered, refused.NativeErrorCode);
        }
        finally { PlatformTestSupport.RemoveJunction(link); }
    }

    private static void AssertOnlyCurrentUser(FileSystemSecurity security, bool inherited)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        var rule = Assert.Single(rules.Cast<FileSystemAccessRule>());
        Assert.Equal(identity.User, rule.IdentityReference);
        Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
        Assert.Equal(FileSystemRights.FullControl, rule.FileSystemRights);
        Assert.Equal(inherited, rule.IsInherited);
        if (!inherited) Assert.True(security.AreAccessRulesProtected);
    }
}
