namespace Vault.App.Platform;

/// <summary>What a tracked window looks like now.</summary>
/// <param name="Bounds">Its visible frame in screen pixels (the last known one once it is gone).</param>
/// <param name="IsVisible">Shown, possibly minimised.</param>
/// <param name="IsMinimized">Minimised to the taskbar.</param>
/// <param name="IsCloaked">Hidden by Windows (another virtual desktop).</param>
/// <param name="IsEnabled">Takes input; false while a dialog of its own is open in front of it.</param>
/// <param name="IsForeground">It is the window the user is working in.</param>
/// <param name="IsDestroyed">The window no longer exists.</param>
public sealed record TrackedWindowState(PixelRect Bounds, bool IsVisible, bool IsMinimized, bool IsCloaked, bool IsEnabled, bool IsForeground, bool IsDestroyed)
{
    /// <summary>Really on the screen: exists, shown, not minimised, not on another virtual desktop.</summary>
    public bool IsOnScreen => !IsDestroyed && IsVisible && !IsMinimized && !IsCloaked;
}

/// <summary>
/// Follows one window of another program (or of this one): its position and size, whether it is shown,
/// minimised, in front, or gone. Windows reports each change as it happens (accessibility events); nothing
/// is polled and nothing runs inside the other program. This replaces the half-second timer with which
/// the Swift overlay re-reads the browser's frame.
/// </summary>
/// <remarks>
/// Create it on the user-interface thread; <see cref="Changed"/> and <see cref="Destroyed"/> are raised on
/// that thread. Dispose it on the same thread when the overlay closes: it holds system hooks.
/// </remarks>
public sealed class WindowTracker : IDisposable
{
    private const int ObjectIdWindow = 0;

    private readonly List<WinEventHook> hooks = [];
    private bool disposed;

    public WindowTracker(nint window)
    {
        Window = window;
        var described = ExternalWindows.Describe(window);
        State = Read(described, previous: null);
        if (described is null) return;
        var process = (uint)described.ProcessId;
        var thread = (uint)described.ThreadId;
        try
        {
            // Scoped to the window's own thread, so other programs cost nothing; narrow ranges, so that the
            // many events a busy program raises about its content are never delivered.
            hooks.Add(new WinEventHook(AppNative.EventObjectDestroy, AppNative.EventObjectHide, process, thread, OnWindowEvent));
            hooks.Add(new WinEventHook(AppNative.EventObjectLocationChange, AppNative.EventObjectLocationChange, process, thread, OnWindowEvent));
            hooks.Add(new WinEventHook(AppNative.EventObjectCloaked, AppNative.EventObjectUncloaked, process, thread, OnWindowEvent));
            hooks.Add(new WinEventHook(AppNative.EventSystemMinimizeStart, AppNative.EventSystemMinimizeEnd, process, thread, OnWindowEvent));
            hooks.Add(new WinEventHook(AppNative.EventObjectStateChange, AppNative.EventObjectStateChange, process, thread, OnWindowEvent));
            // Which window is in front can change through any program.
            hooks.Add(new WinEventHook(AppNative.EventSystemForeground, AppNative.EventSystemForeground, 0, 0, (_, _, _, _) => Refresh()));
        }
        catch
        {
            Unhook();
            throw;
        }
    }

    /// <summary>The tracked window.</summary>
    public nint Window { get; }

    /// <summary>The latest state. A new object on every change; compare with the previous one to see what changed.</summary>
    public TrackedWindowState State { get; private set; }

    /// <summary>The state changed (moved, resized, shown, hidden, minimised, restored, came to the front or left it, was destroyed).</summary>
    public event EventHandler? Changed;

    /// <summary>The window was destroyed. Raised once, after the last <see cref="Changed"/>.</summary>
    public event EventHandler? Destroyed;

    /// <summary>Reads the state again now. Not needed normally; for a caller that wants to be sure after its own action.</summary>
    public void Refresh()
    {
        if (disposed || State.IsDestroyed) return;
        Update(Read(ExternalWindows.Describe(Window), State));
    }

    private void OnWindowEvent(uint eventId, nint window, int objectId, int childId)
    {
        // Only the window itself: not its children, its caret, its scroll bars.
        if (disposed || window != Window || objectId != ObjectIdWindow || childId != 0) return;
        if (eventId == AppNative.EventObjectDestroy)
        {
            Update(State with { IsDestroyed = true, IsVisible = false, IsForeground = false });
            return;
        }
        Refresh();
    }

    private void Update(TrackedWindowState next)
    {
        if (next == State) return;
        State = next;
        if (next.IsDestroyed) Unhook();
        Changed?.Invoke(this, EventArgs.Empty);
        if (next.IsDestroyed) Destroyed?.Invoke(this, EventArgs.Empty);
    }

    private TrackedWindowState Read(ExternalWindow? window, TrackedWindowState? previous) =>
        window is null
            ? new TrackedWindowState(previous?.Bounds ?? default, false, false, false, false, false, IsDestroyed: true)
            : new TrackedWindowState(window.Bounds, window.IsVisible, window.IsMinimized, window.IsCloaked, window.IsEnabled,
                IsForeground: AppNative.GetForegroundWindow() == Window, IsDestroyed: false);

    private void Unhook()
    {
        foreach (var hook in hooks) hook.Dispose();
        hooks.Clear();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Unhook();
    }
}

/// <summary>
/// Tells when another window becomes the one in use: the event behind
/// <c>NSWorkspace.shared.frontmostApplication</c>. Create and dispose it on the user-interface thread;
/// <see cref="Changed"/> is raised there.
/// </summary>
public sealed class ForegroundWatcher : IDisposable
{
    private WinEventHook? hook;

    public ForegroundWatcher()
    {
        hook = new WinEventHook(AppNative.EventSystemForeground, AppNative.EventSystemForeground, 0, 0, (_, _, _, _) =>
            Changed?.Invoke(this, EventArgs.Empty));
    }

    /// <summary>A window came to the front. Read <see cref="ExternalWindows.Foreground"/> for which one.</summary>
    public event EventHandler? Changed;

    public void Dispose()
    {
        hook?.Dispose();
        hook = null;
    }
}
