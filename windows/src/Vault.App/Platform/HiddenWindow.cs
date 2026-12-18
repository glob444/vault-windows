using System.Windows.Interop;
using System.Windows.Threading;

namespace Vault.App.Platform;

/// <summary>
/// A top-level window that is never shown and only receives messages. It is a real top-level window,
/// not a message-only one, because Windows broadcasts (<c>TaskbarCreated</c>, <c>WM_SETTINGCHANGE</c>,
/// <c>WM_QUERYENDSESSION</c>) reach top-level windows only. It belongs to the thread that creates it,
/// which must be a thread with a dispatcher (the user-interface thread).
/// </summary>
internal sealed class HiddenWindow : IDisposable
{
    /// <summary>Handles one message; set <c>handled</c> to stop WPF's default handling and return the result.</summary>
    public delegate nint MessageHandler(int message, nint wParam, nint lParam, ref bool handled);

    private readonly HwndSource source;
    private readonly MessageHandler handler;
    private readonly HwndSourceHook hook;
    private bool disposed;

    public HiddenWindow(string name, MessageHandler handler)
    {
        this.handler = handler;
        var parameters = new HwndSourceParameters(name)
        {
            WindowStyle = unchecked((int)AppNative.WsPopup),
            ExtendedWindowStyle = (int)(AppNative.WsExToolWindow | AppNative.WsExNoActivate),
            Width = 0,
            Height = 0,
            PositionX = 0,
            PositionY = 0,
        };
        source = new HwndSource(parameters);
        hook = Hook;
        source.AddHook(hook);
    }

    /// <summary>The window handle; 0 after <see cref="Dispose"/>.</summary>
    public nint Handle => disposed ? 0 : source.Handle;

    public Dispatcher Dispatcher => source.Dispatcher;

    private nint Hook(nint window, int message, nint wParam, nint lParam, ref bool handled) =>
        disposed ? 0 : handler(message, wParam, lParam, ref handled);

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (source.Dispatcher.CheckAccess()) Close();
        else if (!source.Dispatcher.HasShutdownStarted) source.Dispatcher.Invoke(Close);
    }

    private void Close()
    {
        if (source.IsDisposed) return;
        source.RemoveHook(hook);
        source.Dispose();
    }
}
