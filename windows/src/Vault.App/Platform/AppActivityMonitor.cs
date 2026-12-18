using System.Windows.Input;
using System.Windows.Threading;

namespace Vault.App.Platform;

/// <summary>
/// Tells when the user does something in the app: the counterpart of
/// <c>NSEvent.addLocalMonitorForEvents(matching: [.keyDown, .leftMouseDown, .rightMouseDown, .otherMouseDown,
/// .scrollWheel, .mouseMoved, .leftMouseDragged])</c> in VaultSecurity.swift, which resets the idle time
/// before auto-lock. Create it on the user-interface thread; <see cref="Activity"/> is raised there.
/// </summary>
/// <remarks>
/// Two sources, because not every part of the app is drawn by WPF:
/// <list type="bullet">
/// <item>Key presses, mouse buttons, the wheel and real pointer movement in WPF windows, at once. (WPF
/// also reports a "mouse move" whenever content changes under a resting pointer; those are not counted,
/// or a ticking code under the pointer would keep the vault open for ever.)</item>
/// <item>Once a second: any input Windows has seen since the last look while a window of this app is in
/// front. This covers the web view and system dialogs, whose input never reaches WPF.</item>
/// </list>
/// Input given to other programs never counts.
/// </remarks>
public sealed unsafe class AppActivityMonitor : IDisposable
{
    private readonly InputManager input;
    private readonly DispatcherTimer timer;
    private PixelPoint lastPointer;
    private uint lastInputTick;
    private bool disposed;

    public AppActivityMonitor()
    {
        input = InputManager.Current;
        lastPointer = ScreenUnits.CursorPosition();
        lastInputTick = LastInputTick() ?? 0;
        input.PreProcessInput += OnPreProcessInput;
        timer = new DispatcherTimer(DispatcherPriority.Background, input.Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => CheckSystemInput();
        timer.Start();
    }

    /// <summary>The user pressed a key, clicked, scrolled or moved the pointer in the app (<c>activity()</c>).</summary>
    public event EventHandler? Activity;

    private void OnPreProcessInput(object sender, PreProcessInputEventArgs e)
    {
        var routed = e.StagingItem.Input;
        var routedEvent = routed.RoutedEvent;
        if (routedEvent == Keyboard.PreviewKeyDownEvent || routedEvent == Mouse.PreviewMouseDownEvent || routedEvent == Mouse.PreviewMouseWheelEvent)
        {
            Raise();
        }
        else if (routedEvent == Mouse.PreviewMouseMoveEvent)
        {
            var pointer = ScreenUnits.CursorPosition();
            if (pointer == lastPointer) return; // WPF re-sent the position; the pointer did not move.
            lastPointer = pointer;
            Raise();
        }
    }

    /// <summary>The once-a-second look at what Windows saw. Internal so that tests need not wait for the timer.</summary>
    internal void CheckSystemInput() => CheckSystemInput(LastInputTick(), ExternalWindows.IsThisAppInForeground());

    internal void CheckSystemInput(uint? inputTick, bool appInForeground)
    {
        if (disposed || inputTick is not { } tick || tick == lastInputTick) return;
        lastInputTick = tick;
        if (appInForeground) Raise();
    }

    private void Raise()
    {
        if (!disposed) Activity?.Invoke(this, EventArgs.Empty);
    }

    private static uint? LastInputTick()
    {
        var info = new AppNative.LastInputInfo { Size = (uint)sizeof(AppNative.LastInputInfo) };
        return AppNative.GetLastInputInfo(&info) ? info.Time : null;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        timer.Stop();
        input.PreProcessInput -= OnPreProcessInput;
    }
}
