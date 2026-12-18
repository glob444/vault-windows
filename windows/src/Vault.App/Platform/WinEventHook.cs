using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Vault.App.Platform;

/// <summary>
/// One <c>SetWinEventHook</c> subscription: Windows tells this process when windows (of any program) are
/// shown, hidden, moved, minimised, destroyed or brought to the front. Nothing is injected into other
/// programs; the notifications arrive as messages on the thread that created the hook, which therefore
/// must run a message loop (the user-interface thread) and must also be the thread that disposes it.
/// </summary>
internal sealed unsafe class WinEventHook : IDisposable
{
    /// <summary>Receives (event, window, object id, child id). Object id 0 means the window itself.</summary>
    public delegate void Handler(uint eventId, nint window, int objectId, int childId);

    // Hooks call back on the thread that set them, so each thread keeps its own table.
    [ThreadStatic]
    private static Dictionary<nint, WinEventHook>? live;

    private readonly Handler handler;
    private readonly Dispatcher dispatcher;
    private SafeWinEventHook? hook;
    private nint key;

    /// <param name="eventMin">The lowest event constant wanted.</param>
    /// <param name="eventMax">The highest event constant wanted.</param>
    /// <param name="processId">Only events of this process; 0 for all.</param>
    /// <param name="threadId">Only events of this thread; 0 for all.</param>
    /// <param name="handler">Called on the creating thread.</param>
    public WinEventHook(uint eventMin, uint eventMax, uint processId, uint threadId, Handler handler)
    {
        this.handler = handler;
        dispatcher = Dispatcher.CurrentDispatcher;
        hook = AppNative.SetWinEventHook(eventMin, eventMax, 0, &Callback, processId, threadId, AppNative.WinEventOutOfContext);
        if (hook.IsInvalid)
        {
            hook.Dispose();
            hook = null;
            throw new Vault.Core.PlatformException("SetWinEventHook", 87);
        }
        key = hook.DangerousGetHandle();
        (live ??= []).Add(key, this);
    }

    /// <summary>How many hooks the calling thread holds; for tests that check nothing is left behind.</summary>
    internal static int LiveCountOnThisThread => live?.Count ?? 0;

    public void Dispose()
    {
        if (hook is null) return;
        if (!dispatcher.CheckAccess())
        {
            // Windows only lets the creating thread remove a hook.
            if (!dispatcher.HasShutdownStarted) dispatcher.Invoke(Dispose);
            return;
        }
        _ = live?.Remove(key);
        hook.Dispose();
        hook = null;
        key = 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void Callback(nint hookHandle, uint eventId, nint window, int objectId, int childId, uint thread, uint time)
    {
        if (live is null || !live.TryGetValue(hookHandle, out var target)) return;
        try
        {
            target.handler(eventId, window, objectId, childId);
        }
        catch (Exception error)
        {
            // An exception must not unwind into Windows. It is raised again from the dispatcher, where the
            // app's usual handling of unexpected errors sees it.
            var captured = ExceptionDispatchInfo.Capture(error);
            _ = target.dispatcher.BeginInvoke(DispatcherPriority.Send, () => captured.Throw());
        }
    }
}
