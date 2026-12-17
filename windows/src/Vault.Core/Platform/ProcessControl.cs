using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Vault.Core;

/// <summary>A top-level window (one with no parent window) of some process.</summary>
/// <param name="Handle">The window handle (HWND).</param>
/// <param name="IsVisible">False for the hidden helper windows most programs keep.</param>
/// <param name="ClassName">The window class, for example <c>Chrome_WidgetWin_1</c> for a Chrome browser window.</param>
internal readonly record struct TopLevelWindow(nint Handle, bool IsVisible, string ClassName);

/// <summary>Why the session "ends": the value Windows passes along with its end-of-session messages.</summary>
[Flags]
internal enum EndSessionReason : uint
{
    /// <summary>The PC is shutting down or restarting.</summary>
    Shutdown = 0,
    /// <summary>The program is being closed to replace its files (Restart Manager) and may be restarted.</summary>
    CloseApplication = 0x00000001,
    /// <summary>The program must end even if it would rather not.</summary>
    Critical = 0x40000000,
    /// <summary>The user is signing out.</summary>
    Logoff = 0x80000000,
}

/// <summary>What happened to one end-of-session request (see <see cref="ProcessControl.RequestEndSession"/>).</summary>
/// <param name="Windows">How many top-level windows the process had.</param>
/// <param name="Agreed">Windows that answered "yes" to the question.</param>
/// <param name="Refused">Windows that answered "no".</param>
/// <param name="Unanswered">Windows that did not answer in time, are hung, or went away.</param>
/// <param name="EndSent">
/// True when the windows were then told the session is ending; false when a window refused (they
/// were told it is not ending) or the process has no window or is gone (nothing was sent).
/// </param>
internal readonly record struct EndSessionResult(int Windows, int Agreed, int Refused, int Unanswered, bool EndSent);

/// <summary>The result of <see cref="ProcessControl.Terminate"/>.</summary>
internal enum TerminateOutcome
{
    /// <summary>The process was told to end. It is gone as soon as <see cref="ProcessControl.WaitForExitAsync"/> says so.</summary>
    Terminated,
    /// <summary>That process is not running any more (or its id now belongs to another process, which was left alone).</summary>
    NotRunning,
    /// <summary>Windows did not allow it.</summary>
    Refused,
}

/// <summary>
/// The building blocks for closing a browser, in place of <c>kill(pid, SIGINT)</c> /
/// <c>SIGTERM</c> in AccountBrowser.swift. Every call that takes a <see cref="ProcessIdentity"/>
/// acts only on that exact process and does nothing when its id has been reused. None of them
/// throws because a process has exited or may not be touched. See README.md.
/// </summary>
internal static unsafe class ProcessControl
{
    private const uint ProcessAccess = PlatformNative.ProcessQueryLimitedInformation | PlatformNative.Synchronize;

    /// <summary>The top-level windows of the process, hidden ones included; empty when it has none or is gone.</summary>
    public static IReadOnlyList<TopLevelWindow> TopLevelWindows(ProcessIdentity process)
    {
        // While this handle is open Windows cannot give the id to another process.
        using var pinned = Open(process, PlatformNative.ProcessQueryLimitedInformation);
        return pinned is null ? [] : WindowsOf(process.ProcessId);
    }

    /// <summary>The id of the process that owns the window the user is working in, or null when no window is in front.</summary>
    public static int? ForegroundProcessId()
    {
        var window = PlatformNative.GetForegroundWindow();
        if (window == 0) return null;
        return PlatformNative.GetWindowThreadProcessId(window, out var processId) != 0 && processId != 0 ? (int)processId : null;
    }

    /// <summary>
    /// Asks the process to end its session the way Windows does when the user signs out: every
    /// top-level window is first asked (<c>WM_QUERYENDSESSION</c>), then told
    /// (<c>WM_ENDSESSION</c>). If any window answers "no", the windows are told that the session
    /// is <i>not</i> ending, as Windows does. A well-behaved program saves its state and exits by
    /// itself afterwards; this call does not wait for that (use <see cref="WaitForExitAsync"/>).
    /// </summary>
    /// <param name="process">The process to ask.</param>
    /// <param name="timeout">
    /// The time budget for the whole call. A window that does not answer (or is hung) uses it up
    /// and is counted as unanswered; it never blocks the call for longer. Windows that could not
    /// be asked in time are still told, without waiting for them.
    /// </param>
    /// <param name="reason">Passed to the program with both messages.</param>
    /// <remarks>
    /// Blocks the calling thread for up to <paramref name="timeout"/>: call it from a background
    /// thread (<c>Task.Run</c>), never from the user-interface thread.
    /// </remarks>
    public static EndSessionResult RequestEndSession(ProcessIdentity process, TimeSpan timeout, EndSessionReason reason = EndSessionReason.Logoff)
    {
        using var pinned = Open(process, PlatformNative.ProcessQueryLimitedInformation);
        if (pinned is null) return default;
        var windows = WindowsOf(process.ProcessId);
        if (windows.Count == 0) return default; // nothing to ask: a process without windows cannot be told this way
        var deadline = Stopwatch.GetTimestamp() + (long)(Math.Max(0, timeout.TotalSeconds) * Stopwatch.Frequency);
        var lParam = (nint)(long)(uint)reason;
        int agreed = 0, refused = 0, unanswered = 0;
        foreach (var window in windows)
        {
            switch (Send(window.Handle, process.ProcessId, PlatformNative.WmQueryEndSession, 0, lParam, deadline, out var answer))
            {
                case SendResult.Answered when answer != 0: agreed++; break;
                case SendResult.Answered: refused++; break;
                default: unanswered++; break;
            }
        }
        var ending = refused == 0;
        foreach (var window in windows)
        {
            if (Send(window.Handle, process.ProcessId, PlatformNative.WmEndSession, ending ? 1u : 0u, lParam, deadline, out _) == SendResult.OutOfTime
                && Owns(window.Handle, process.ProcessId))
            {
                // No time left to wait for this window: hand the message over without waiting.
                _ = PlatformNative.SendNotifyMessageW(window.Handle, PlatformNative.WmEndSession, ending ? 1u : 0u, lParam);
            }
        }
        return new EndSessionResult(windows.Count, agreed, refused, unanswered, ending);
    }

    /// <summary>
    /// Posts <c>WM_CLOSE</c> (what clicking the window's close button sends) to the process's
    /// top-level windows and returns how many it was posted to. Does not wait for anything.
    /// </summary>
    /// <param name="process">The process whose windows to close.</param>
    /// <param name="includeHidden">False posts to visible windows only, which is what a user could do by hand.</param>
    public static int PostClose(ProcessIdentity process, bool includeHidden = false)
    {
        using var pinned = Open(process, PlatformNative.ProcessQueryLimitedInformation);
        if (pinned is null) return 0;
        var posted = 0;
        foreach (var window in WindowsOf(process.ProcessId))
        {
            if (!includeHidden && !window.IsVisible) continue;
            if (Owns(window.Handle, process.ProcessId) && PlatformNative.PostMessageW(window.Handle, PlatformNative.WmClose, 0, 0)) posted++;
        }
        return posted;
    }

    /// <summary>
    /// Waits until every one of the processes has exited, or the time is up, and returns the ones
    /// that are still running then (empty when all are gone). A process whose id has been reused
    /// counts as exited. Cancellation throws <see cref="OperationCanceledException"/>.
    /// </summary>
    public static Task<IReadOnlyList<ProcessIdentity>> WaitForExitAsync(IEnumerable<ProcessIdentity> processes, TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(processes);
        var list = processes.Distinct().ToArray();
        return Task.Run(() => WaitForExit(list, timeout, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// Ends that exact process at once (<c>SIGKILL</c>: it gets no chance to save anything). The
    /// check and the kill use one handle, so a reused id is never killed.
    /// </summary>
    public static TerminateOutcome Terminate(ProcessIdentity process, int exitCode = 1)
    {
        using var handle = ProcessCatalog.Open(process.ProcessId, PlatformNative.ProcessTerminate | PlatformNative.ProcessQueryLimitedInformation, out var error);
        if (handle is null)
        {
            // "Invalid parameter" is how OpenProcess says that no process has this id.
            return error == PlatformNative.ErrorInvalidParameter || !ProcessCatalog.IsRunning(process)
                ? TerminateOutcome.NotRunning
                : TerminateOutcome.Refused;
        }
        if (!IsLive(handle, process)) return TerminateOutcome.NotRunning;
        if (PlatformNative.TerminateProcess(handle, unchecked((uint)exitCode))) return TerminateOutcome.Terminated;
        // Terminating a process that is already ending is refused with "access denied".
        return IsLive(handle, process) ? TerminateOutcome.Refused : TerminateOutcome.NotRunning;
    }

    // ---- helpers ----

    /// <summary>An open handle to exactly that running process, or null.</summary>
    private static SafeKernelHandle? Open(ProcessIdentity process, uint access)
    {
        var handle = ProcessCatalog.Open(process.ProcessId, access, out _);
        if (handle is not null && IsLive(handle, process)) return handle;
        handle?.Dispose();
        return null;
    }

    private static bool IsLive(SafeKernelHandle handle, ProcessIdentity process) =>
        PlatformNative.GetProcessTimes(handle, out var creation, out var exit, out _, out _) && exit == 0
        && PlatformNative.FromFileTime(creation) == process.StartTime;

    private static bool Owns(nint window, int processId) =>
        PlatformNative.GetWindowThreadProcessId(window, out var owner) != 0 && owner == (uint)processId;

    private static List<TopLevelWindow> WindowsOf(int processId)
    {
        var handles = new List<nint>();
        var state = GCHandle.Alloc(handles);
        try
        {
            // EnumWindows walks the top-level windows of the desktop; the callback keeps them all.
            if (!PlatformNative.EnumWindows(&CollectWindow, GCHandle.ToIntPtr(state))) return [];
        }
        finally
        {
            state.Free();
        }
        var windows = new List<TopLevelWindow>();
        var name = stackalloc char[256];
        foreach (var handle in handles)
        {
            if (!Owns(handle, processId)) continue;
            var length = PlatformNative.GetClassNameW(handle, name, 256);
            windows.Add(new TopLevelWindow(handle, PlatformNative.IsWindowVisible(handle), new string(name, 0, Math.Max(0, length))));
        }
        return windows;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int CollectWindow(nint window, nint parameter)
    {
        // Nothing here can throw except running out of memory; an exception must not cross into Windows.
        try
        {
            if (GCHandle.FromIntPtr(parameter).Target is List<nint> handles) handles.Add(window);
            return 1;
        }
        catch (OutOfMemoryException)
        {
            return 0;
        }
    }

    private enum SendResult { Answered, NoAnswer, OutOfTime }

    private static SendResult Send(nint window, int processId, uint message, nuint wParam, nint lParam, long deadline, out nuint answer)
    {
        answer = 0;
        // A window handle can be reused like a process id; never message a window of someone else.
        if (!Owns(window, processId)) return SendResult.NoAnswer;
        var remaining = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), deadline);
        if (remaining <= TimeSpan.Zero) return SendResult.OutOfTime;
        var milliseconds = (uint)Math.Clamp(Math.Ceiling(remaining.TotalMilliseconds), 1, int.MaxValue);
        // Abort if hung: do not wait for a window whose program has stopped answering.
        // Block: this thread handles no other window messages while it waits.
        // Error on exit: return as soon as the program ends while handling the message.
        const uint flags = PlatformNative.SmtoAbortIfHung | PlatformNative.SmtoBlock | PlatformNative.SmtoErrorOnExit;
        return PlatformNative.SendMessageTimeoutW(window, message, wParam, lParam, flags, milliseconds, out answer) != 0
            ? SendResult.Answered
            : SendResult.NoAnswer;
    }

    private static IReadOnlyList<ProcessIdentity> WaitForExit(ProcessIdentity[] processes, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(Math.Max(0, timeout.TotalSeconds) * Stopwatch.Frequency);
        var running = new List<ProcessIdentity>();
        var cancel = cancellationToken.WaitHandle.SafeWaitHandle;
        var cancelReferenced = false;
        var pair = stackalloc nint[2];
        try
        {
            cancel.DangerousAddRef(ref cancelReferenced);
            foreach (var process in processes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var handle = ProcessCatalog.Open(process.ProcessId, ProcessAccess, out var error);
                if (handle is null)
                {
                    // No such process: it has exited. Anything else: it is there but may not be
                    // waited for, so watch it the slow way.
                    if (error != PlatformNative.ErrorInvalidParameter && !Poll(process, deadline, cancellationToken)) running.Add(process);
                    continue;
                }
                if (!IsLive(handle, process)) continue;
                pair[0] = handle.DangerousGetHandle();
                pair[1] = cancel.DangerousGetHandle();
                var result = PlatformNative.WaitForMultipleObjects(2, pair, false, Remaining(deadline));
                if (result == PlatformNative.WaitObject0) continue;
                cancellationToken.ThrowIfCancellationRequested();
                if (result == PlatformNative.WaitFailed) throw PlatformException.FromLastError("WaitForMultipleObjects");
                running.Add(process);
            }
        }
        finally
        {
            if (cancelReferenced) cancel.DangerousRelease();
        }
        return running;
    }

    /// <summary>For a process that exists but grants no right to wait on it: look every 50 ms.</summary>
    private static bool Poll(ProcessIdentity process, long deadline, CancellationToken cancellationToken)
    {
        while (true)
        {
            if (!ProcessCatalog.IsRunning(process)) return true;
            var remaining = Remaining(deadline);
            if (remaining == 0) return false;
            if (cancellationToken.WaitHandle.WaitOne((int)Math.Min(remaining, 50))) cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private static uint Remaining(long deadline)
    {
        var remaining = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), deadline);
        return remaining <= TimeSpan.Zero ? 0 : (uint)Math.Clamp(Math.Ceiling(remaining.TotalMilliseconds), 1, int.MaxValue);
    }
}
