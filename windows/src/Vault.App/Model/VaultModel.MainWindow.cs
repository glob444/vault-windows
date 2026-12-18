using System.Windows;

namespace Vault.App;

// Skeleton only: fields that the unwritten method bodies will use. Remove this line when they are ported.
#pragma warning disable CS0169, CS0414, CS0649

// Port of Sources/VaultApp/VaultModel.swift, "MARK: Main window".
public sealed partial class VaultModel
{
    private WeakReference<Window>? mainWindow;
    private bool detailsAnimating;
    private double? resizeLockWidth;
    private bool debugHooksInstalled;

    /// <summary>Width the user last gave the expanded window, restored when leaving compact view.</summary>
    private const string ExpandedWidthKey = "VaultExpandedWindowWidth";

    /// <summary>
    /// The main window, given by <see cref="Attach"/>, so expand/collapse can
    /// animate the frame instead of letting the layout snap it. Held weakly, as in Swift.
    /// </summary>
    public Window? MainWindow
    {
        get => mainWindow is not null && mainWindow.TryGetTarget(out var window) ? window : null;
        set => mainWindow = value is null ? null : new WeakReference<Window>(value);
    }

    /// <summary>
    /// Set only while the window animates between compact and expanded: the content
    /// keeps this width so it does not stretch with the moving frame.
    /// </summary>
    public double? ResizeLockWidth
    {
        get => resizeLockWidth;
        private set => SetProperty(ref resizeLockWidth, value);
    }

    /// <summary>
    /// Window content width for the current pane state, in device-independent pixels. Unlike macOS, a
    /// Windows window has borders: this is the width of the client area, not of the frame.
    /// </summary>
    private double TargetWindowWidth => WindowWidth(ShowDetails);

    /// <summary>Expanded: sidebar + list + details with two 1 px dividers. Compact: the list alone.</summary>
    public static double WindowWidth(bool expanded) =>
        expanded ? Metrics.SidebarWidth + Metrics.ListWidth + Metrics.DetailsWidth + 2 : Metrics.ListWidth;

    /// <summary>
    /// Called whenever the main window is (re)created. Pins the
    /// window to the content width so a frame restored from a previous run
    /// cannot disagree with the pane state.
    /// </summary>
    public void Attach(Window window) => throw new NotImplementedException();

    private double LastExpandedWidth
    {
        get => throw new NotImplementedException();
        set => throw new NotImplementedException();
    }

    public void ToggleDetails() => throw new NotImplementedException();

    public void ApplyAppearance() => throw new NotImplementedException();

    /// <summary>
    /// Swift's Dock visibility (<c>keepInDock</c>): on Windows, whether Vault keeps a taskbar button while
    /// no window is open. See PORTING.md, "App architecture".
    /// </summary>
    private void UpdateDockVisibility() => throw new NotImplementedException();

    public void WindowDidAppear(string kind = "main") => throw new NotImplementedException();

    public void WindowDidDisappear(string kind = "main") => throw new NotImplementedException();

    /// <summary>
    /// Starting Vault with the environment variable VAULT_DEBUG_HOOKS=1 lets a script toggle the pane
    /// (used to check the resize animation). Swift listens on DistributedNotificationCenter; here it is
    /// <c>LocalNotificationCenter</c> with the same names.
    /// </summary>
    private void InstallDebugHooks() => throw new NotImplementedException();
}
