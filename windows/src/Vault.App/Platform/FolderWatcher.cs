using System.IO;

namespace Vault.App.Platform;

/// <summary>
/// Calls back whenever anything changes in a folder or below it: the counterpart of the FSEvents wrapper
/// <c>FolderWatcher</c> in AccountFolders.swift (file events, no deferral, latency 1 s).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>The callback runs on the thread that created the watcher when that thread has a dispatcher (the
/// user-interface thread), otherwise on a background thread.</item>
/// <item>The first change is reported at once; while changes keep coming there is at most one callback per
/// <see cref="Latency"/>, and always one after the last change. The callback does not say what changed.</item>
/// <item>If Windows loses track (too many changes at once) one callback is made, so the caller rescans.</item>
/// <item>The watch belongs to the path, as on the Mac: when the folder itself (or a folder above it) is
/// deleted, moved or renamed there is one callback, and watching resumes, with one more callback, as soon
/// as a folder exists at that path again.</item>
/// <item>Nothing is reported for changes made before the watcher was created or after it was disposed.</item>
/// </list>
/// </remarks>
public sealed class FolderWatcher : IDisposable
{
    /// <summary>The least time between two callbacks (the FSEvents latency of the Swift app).</summary>
    public static readonly TimeSpan Latency = TimeSpan.FromSeconds(1);

    private readonly string root;
    private readonly Action onChange;
    private readonly SynchronizationContext? context;
    private readonly TimeSpan latency;
    private readonly Lock gate = new();
    private readonly Timer timer;
    private FileSystemWatcher? inner; // On the folder itself, while it exists.
    private FileSystemWatcher? above; // On the nearest existing folder above it: sees the folder come, go or change its name.
    private long lastFired = long.MinValue / 2;
    private bool pending;
    private bool disposed;

    private FolderWatcher(string root, Action onChange, TimeSpan latency)
    {
        this.root = root;
        this.onChange = onChange;
        this.latency = latency;
        context = SynchronizationContext.Current;
        timer = new Timer(_ => OnTimer(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>
    /// <c>FolderWatcher(path:onChange:)</c>: starts watching. Null when the folder does not exist or cannot be
    /// watched (the Swift initialiser is failable too).
    /// </summary>
    public static FolderWatcher? Create(string path, Action onChange) => Create(path, onChange, Latency);

    internal static FolderWatcher? Create(string path, Action onChange, TimeSpan latency)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(onChange);
        string full;
        try
        {
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
        if (!Directory.Exists(full)) return null;
        var watcher = new FolderWatcher(full, onChange, latency);
        lock (watcher.gate)
        {
            watcher.Arm();
            if (watcher.inner is not null) return watcher;
        }
        watcher.Dispose();
        return null;
    }

    /// <summary>Starts both watches anew for what exists now. Call with the lock held.</summary>
    private void Arm()
    {
        inner?.Dispose();
        inner = null;
        above?.Dispose();
        above = null;
        if (disposed) return;
        for (var attempt = 0; ; attempt++)
        {
            // The folder above first: from then on the folder cannot come or go unseen.
            above = WatchAbove();
            inner = WatchRoot();
            // Folders may have come or gone while the watches were being started. The watch above must sit
            // directly above what exists now, or a later change of name would pass unseen.
            var (parent, _) = NearestAbove();
            if (attempt >= 3 || string.Equals(parent, above?.Path, StringComparison.OrdinalIgnoreCase)) return;
            inner?.Dispose();
            inner = null;
            above?.Dispose();
            above = null;
        }
    }

    /// <summary>The nearest existing folder above the watched one, and the path directly below it that leads to the watched one. No folder for a drive, which has nothing above it.</summary>
    private (string? Parent, string Child) NearestAbove()
    {
        var child = root;
        var parent = Path.GetDirectoryName(child);
        while (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
        {
            child = parent;
            parent = Path.GetDirectoryName(child);
        }
        return (string.IsNullOrEmpty(parent) ? null : parent, child);
    }

    private FileSystemWatcher? WatchRoot()
    {
        if (!Directory.Exists(root)) return null;
        FileSystemWatcher? created = null;
        try
        {
            created = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
                InternalBufferSize = 64 * 1024,
            };
            created.Changed += (_, _) => Signal();
            created.Created += (_, _) => Signal();
            created.Deleted += (_, _) => Signal();
            created.Renamed += (_, _) => Signal();
            created.Error += (_, _) => Rearm();
            created.EnableRaisingEvents = true;
            return created;
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
        {
            // The folder vanished between the check and the start, or may not be read. The watch above
            // reports when it is there again.
            created?.Dispose();
            return null;
        }
    }

    /// <summary>
    /// Watches, in the nearest existing folder above the watched one, the single name that leads to it: only
    /// a folder of that name being created, deleted or renamed is reported. Null for a drive.
    /// </summary>
    private FileSystemWatcher? WatchAbove()
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var (parent, child) = NearestAbove();
            if (parent is null) return null;
            FileSystemWatcher? created = null;
            try
            {
                created = new FileSystemWatcher(parent)
                {
                    Filter = Path.GetFileName(child),
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.DirectoryName,
                };
                created.Created += (_, _) => Rearm();
                created.Deleted += (_, _) => Rearm();
                created.Renamed += (_, _) => Rearm();
                created.Error += (_, _) => Rearm();
                created.EnableRaisingEvents = true;
                return created;
            }
            catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
            {
                // That folder vanished between the check and the start: look again.
                created?.Dispose();
            }
        }
        return null;
    }

    /// <summary>
    /// A watch broke (the folder is gone, or Windows lost track of the changes), or the folder or one above
    /// it came, went or changed its name: watch what exists now, and have the caller rescan when the folder
    /// was there before or is there now.
    /// </summary>
    private void Rearm()
    {
        bool changed;
        lock (gate)
        {
            if (disposed) return;
            var had = inner is not null;
            Arm();
            changed = had || inner is not null;
        }
        if (changed) Signal();
    }

    private void Signal()
    {
        var fireNow = false;
        lock (gate)
        {
            if (disposed) return;
            var now = Environment.TickCount64;
            var since = now - lastFired;
            if (since >= (long)latency.TotalMilliseconds && !pending)
            {
                lastFired = now;
                fireNow = true;
            }
            else if (!pending)
            {
                pending = true;
                var due = Math.Max(1, (long)latency.TotalMilliseconds - since);
                _ = timer.Change(due, Timeout.Infinite);
            }
        }
        if (fireNow) Deliver();
    }

    private void OnTimer()
    {
        lock (gate)
        {
            if (disposed || !pending) return;
            pending = false;
            lastFired = Environment.TickCount64;
        }
        Deliver();
    }

    private void Deliver()
    {
        if (context is null)
        {
            Invoke();
            return;
        }
        context.Post(static state => ((FolderWatcher)state!).Invoke(), this);
    }

    private void Invoke()
    {
        lock (gate)
        {
            if (disposed) return;
        }
        onChange();
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            inner?.Dispose();
            inner = null;
            above?.Dispose();
            above = null;
        }
        timer.Dispose();
    }
}
