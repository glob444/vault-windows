using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Vault.App.Platform;

/// <summary>
/// One running copy of Vault per Windows user and per app variant (Vault and Vault Test are separate):
/// the counterpart of <c>SingleInstance.handOffIfAlreadyRunning()</c> in AppLaunch.swift. The first copy
/// is the primary one; a later copy asks it to show its main window and then quits.
/// </summary>
/// <remarks>
/// The marker is a named Windows mutex that the primary copy holds. Windows gives it to exactly one
/// taker, so two copies started in the same instant can never both become primary, and takes it back
/// when the process ends, however that happens: the next copy started is then the primary one, even
/// while an earlier second copy is still on its way out. The names are in the machine-wide namespace: a
/// copy in another session of the same user (fast user switching, Remote Desktop) counts too, because it
/// would open the same vault files.
/// <para>
/// Windows ties a held mutex to a thread. Call <see cref="Acquire"/> (or <see cref="HandOffIfAlreadyRunning"/>)
/// on the thread that lives as long as the app, the one that runs <c>Main</c>, and dispose there.
/// </para>
/// </remarks>
public sealed class SingleInstance : IDisposable
{
    /// <summary>How long a second copy waits for the first to answer (5 s in the Swift app).</summary>
    public static readonly TimeSpan DefaultHandOffTimeout = TimeSpan.FromSeconds(5);

    // The markers this process holds. A mutex can be taken again by the thread that has it, so a second
    // Acquire in the same process must not ask Windows.
    private static readonly HashSet<string> HeldHere = new(StringComparer.Ordinal);

    private readonly Mutex? marker;
    private readonly string markerName;
    private readonly EventWaitHandle? activate;
    private readonly EventWaitHandle? acknowledge;
    private readonly Lock gate = new();
    private RegisteredWaitHandle? registration;
    private Dispatcher? dispatcher;
    private bool disposed;

    private SingleInstance(bool isPrimary, Mutex? marker, string markerName, EventWaitHandle? activate, EventWaitHandle? acknowledge)
    {
        IsPrimary = isPrimary;
        this.marker = marker;
        this.markerName = markerName;
        this.activate = activate;
        this.acknowledge = acknowledge;
    }

    /// <summary>True when this process is the copy that stays.</summary>
    public bool IsPrimary { get; }

    /// <summary>
    /// Raised in the primary copy, on the thread given to <see cref="Listen"/>, when another copy was
    /// started: show the main window (<c>applicationShouldHandleReopen</c>).
    /// </summary>
    public event EventHandler? ActivationRequested;

    /// <summary>
    /// Claims the single-instance marker for <paramref name="identity"/> (the bundle identifier:
    /// "local.vault" or "local.vault.testing") and the current Windows user. Never throws for a state of
    /// the system: when another copy holds the marker, or the marker may not even be opened (the first
    /// copy runs with other rights), this process is not the primary one.
    /// </summary>
    public static SingleInstance Acquire(string identity)
    {
        ArgumentException.ThrowIfNullOrEmpty(identity);
        var sid = CurrentUser.Sid;
        // The events first: whoever wins the mutex, a later copy always finds them.
        var activate = OpenEvent(ObjectName("activate", identity, sid), sid);
        var acknowledge = OpenEvent(ObjectName("acknowledge", identity, sid), sid);
        var name = ObjectName("instance", identity, sid);
        Mutex? marker = null;
        var isPrimary = false;
        try
        {
            marker = MutexAcl.Create(initiallyOwned: false, name, out _, MutexRules(sid));
            lock (HeldHere)
            {
                if (!HeldHere.Contains(name))
                {
                    try
                    {
                        isPrimary = marker.WaitOne(0);
                    }
                    catch (AbandonedMutexException)
                    {
                        // The copy that held it ended without letting go (it crashed or was ended): it is ours now.
                        isPrimary = true;
                    }
                    if (isPrimary) _ = HeldHere.Add(name);
                }
            }
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            // It exists and this process may not use it: another copy is running with other rights.
            isPrimary = false;
        }
        return new SingleInstance(isPrimary, marker, name, activate, acknowledge);
    }

    /// <summary>
    /// The whole of <c>SingleInstance.handOffIfAlreadyRunning()</c> except <c>exit(0)</c>. Returns null when
    /// this is the copy that stays: keep <paramref name="instance"/> for the life of the app, call
    /// <see cref="Listen"/> on it and dispose it on exit. Returns the exit code to quit with at once when
    /// another copy is already running; that copy has then been asked to show its main window.
    /// Without a bundle identifier (no Info.json) there is no rule and the app just runs, as in Swift;
    /// <paramref name="instance"/> is then null as well.
    /// </summary>
    public static int? HandOffIfAlreadyRunning(AppInfo app, out SingleInstance? instance)
    {
        ArgumentNullException.ThrowIfNull(app);
        instance = null;
        if (app.BundleIdentifier is not { Length: > 0 } identity) return null;
        var acquired = Acquire(identity);
        if (acquired.IsPrimary)
        {
            instance = acquired;
            return null;
        }
        using (acquired)
        {
            _ = acquired.NotifyPrimary(DefaultHandOffTimeout);
        }
        return 0;
    }

    /// <summary>
    /// In a later copy: asks the primary copy to show its main window, lets it come to the front, and
    /// waits until it has done so. False when it did not answer in time or cannot be reached (it runs
    /// elevated, or ended meanwhile); the caller quits either way. Blocks for up to <paramref name="timeout"/>;
    /// it is meant for the first lines of <c>Main</c>, before any window exists.
    /// </summary>
    public bool NotifyPrimary(TimeSpan timeout)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (IsPrimary) throw new InvalidOperationException("The primary copy has nobody to notify.");
        if (activate is null || acknowledge is null) return false;
        // The user started this copy, so it may hand its right to take the foreground to the first copy.
        _ = AppNative.AllowSetForegroundWindow(AppNative.AsfwAny);
        try
        {
            // An answer nobody waited for (an earlier copy gave up first) must not count as the answer to this request.
            _ = acknowledge.Reset();
            if (!activate.Set()) return false;
            return acknowledge.WaitOne(timeout);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>
    /// In the primary copy: starts raising <see cref="ActivationRequested"/> on <paramref name="uiDispatcher"/>.
    /// A request that arrived before this call is delivered right after it.
    /// </summary>
    public void Listen(Dispatcher uiDispatcher)
    {
        ArgumentNullException.ThrowIfNull(uiDispatcher);
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!IsPrimary) throw new InvalidOperationException("Only the primary copy listens.");
        lock (gate)
        {
            if (registration is not null) throw new InvalidOperationException("Already listening.");
            if (activate is null) return;
            dispatcher = uiDispatcher;
            registration = ThreadPool.RegisterWaitForSingleObject(activate, (_, _) => OnSignal(), null, Timeout.Infinite, executeOnlyOnce: false);
        }
    }

    private void OnSignal()
    {
        Dispatcher? target;
        lock (gate)
        {
            if (disposed) return;
            target = dispatcher;
        }
        if (target is null || target.HasShutdownStarted) return;
        _ = target.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            lock (gate)
            {
                if (disposed) return;
            }
            try
            {
                ActivationRequested?.Invoke(this, EventArgs.Empty);
            }
            finally
            {
                Acknowledge();
            }
        });
    }

    private void Acknowledge()
    {
        lock (gate)
        {
            if (disposed || acknowledge is null) return;
            _ = acknowledge.Set();
        }
    }

    public void Dispose()
    {
        RegisteredWaitHandle? pending;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            pending = registration;
            registration = null;
        }
        // Waits for a callback that is running right now, so none can touch the handles after this.
        if (pending is not null)
        {
            using var finished = new ManualResetEvent(false);
            if (pending.Unregister(finished)) _ = finished.WaitOne();
        }
        activate?.Dispose();
        acknowledge?.Dispose();
        if (IsPrimary && marker is not null)
        {
            lock (HeldHere)
            {
                try
                {
                    marker.ReleaseMutex();
                }
                catch (ApplicationException)
                {
                    // Disposed on another thread than the one that took it. Windows lets go of it when
                    // that thread ends, at the latest with the process.
                }
                _ = HeldHere.Remove(markerName);
            }
        }
        marker?.Dispose();
    }

    /// <summary>
    /// The name of one kernel object. It holds the app variant and the user, so Vault and Vault Test, and
    /// two Windows users, never meet.
    /// </summary>
    internal static string ObjectName(string kind, string identity, string userSid)
    {
        var text = new StringBuilder(@"Global\Vault.");
        foreach (var character in identity)
        {
            _ = text.Append(char.IsAsciiLetterOrDigit(character) || character is '.' or '-' ? character : '_');
        }
        return text.Append('.').Append(kind).Append('.').Append(userSid).ToString();
    }

    private static EventWaitHandle? OpenEvent(string name, string sid)
    {
        try
        {
            var rules = new EventWaitHandleSecurity();
            rules.AddAccessRule(new EventWaitHandleAccessRule(new SecurityIdentifier(sid), EventWaitHandleRights.FullControl, AccessControlType.Allow));
            return EventWaitHandleAcl.Create(initialState: false, EventResetMode.AutoReset, name, out _, rules);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            // Made by a copy with other rights: this copy cannot talk to it.
            return null;
        }
    }

    private static MutexSecurity MutexRules(string sid)
    {
        var rules = new MutexSecurity();
        rules.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(sid), MutexRights.FullControl, AccessControlType.Allow));
        return rules;
    }
}

/// <summary>Bringing windows of this app to the front: the counterpart of <c>MainWindowRequest.show()</c> and <c>NSApp.activate</c>.</summary>
public static class WindowActivation
{
    /// <summary>
    /// Shows the window if it is hidden, restores it if it is minimised, puts it in front and gives it the
    /// keyboard: <c>NSApp.unhide</c>, <c>deminiaturize</c>, <c>makeKeyAndOrderFront</c> and
    /// <c>NSApp.activate(ignoringOtherApps: true)</c> in one call.
    /// </summary>
    /// <returns>
    /// False when Windows refused to move the foreground (another program is in use and did not hand over):
    /// the window is then shown and its taskbar button flashes, which is how Windows asks for attention.
    /// </returns>
    public static bool BringToFront(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (!window.IsVisible) window.Show();
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == 0) return false;
        // SW_RESTORE gives back the size it had before it was minimised (also a maximised one).
        if (AppNative.IsIconic(handle)) _ = AppNative.ShowWindow(handle, AppNative.SwRestore);
        var front = AppNative.SetForegroundWindow(handle);
        _ = window.Activate();
        return front;
    }

    /// <summary>
    /// <c>NSApp.activate(ignoringOtherApps: true)</c> before a panel or a new window: makes this app the one
    /// in use, with its active (or else main) window in front. Does nothing when the app shows no window.
    /// </summary>
    public static bool ActivateApp()
    {
        var application = Application.Current;
        if (application is null) return false;
        Window? target = null;
        foreach (Window candidate in application.Windows)
        {
            if (!candidate.IsVisible) continue;
            if (candidate.IsActive)
            {
                target = candidate;
                break;
            }
            target ??= candidate;
        }
        if (application.MainWindow is { IsVisible: true } main && target is not { IsActive: true }) target = main;
        return target is not null && BringToFront(target);
    }
}
