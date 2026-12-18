namespace Vault.Core;

// Helpers for the Exchange package that have no Swift file of their own: what only Windows needs
// around the renames of Exporter and VaultRecovery.

internal static class ExchangeSupport
{
    private static readonly int[] RetryPauses = [10, 20, 40, 80, 160, 250];

    /// <summary>
    /// Runs a rename. On Windows a virus scanner or the search indexer may hold a file that was
    /// just written open for a moment, and Windows then refuses to rename it, or any folder above
    /// it ("sharing violation" or "access denied"). Such a refusal is tried again after 10, 20,
    /// 40, 80, 160 and then every 250 milliseconds until <paramref name="limitMilliseconds"/> have
    /// been waited in total; then, and for every other error at once, the error is thrown
    /// unchanged. This is the allowance <see cref="AtomicFileWriter"/> gives its own renames.
    /// macOS renames open files and folders freely, so the Swift code has no counterpart.
    /// </summary>
    /// <remarks>
    /// <paramref name="operation"/> must leave everything as it was when it throws a
    /// <see cref="PlatformException"/>: a single rename does, and so does
    /// <see cref="PlatformFiles.Exchange"/> (which reports a failed undo with another exception type).
    /// </remarks>
    public static void RetryWhileBusy(int limitMilliseconds, Action operation)
    {
        var waited = 0;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                operation();
                return;
            }
            catch (PlatformException error) when ((error.IsSharingViolation || error.IsAccessDenied) && waited < limitMilliseconds)
            {
                var pause = Math.Min(RetryPauses[Math.Min(attempt, RetryPauses.Length - 1)], limitMilliseconds - waited);
                Thread.Sleep(pause);
                waited += pause;
            }
        }
    }

    /// <summary><c>url.deletingLastPathComponent()</c> of a file or folder: the full path of the folder that holds it.</summary>
    public static string Parent(string path)
    {
        var parent = Path.GetDirectoryName(Normalized(path));
        if (string.IsNullOrEmpty(parent)) throw new IOException("The path has no parent folder.");
        return parent;
    }

    /// <summary><c>url.lastPathComponent</c>.</summary>
    public static string LastPathComponent(string path) => Path.GetFileName(Normalized(path));

    /// <summary>The full path without a trailing separator, so that its last component is the item's own name.</summary>
    public static string Normalized(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    /// <summary>
    /// <c>try? FileManager.default.removeItem(at:)</c>: removes a file, or a folder with everything in
    /// it. A missing item and a failed removal are both ignored, as in Swift.
    /// </summary>
    public static void TryRemoveItem(string path)
    {
        try
        {
            AtomicFileWriter.RemoveItem(path);
        }
        catch (Exception error) when (error is PlatformException or IOException or UnauthorizedAccessException)
        {
        }
    }
}
