using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Vault.App.Platform;

/// <summary>What a <see cref="WebContentView"/> is doing.</summary>
public enum WebContentState
{
    /// <summary>No document to show.</summary>
    Empty,

    /// <summary>The engine is starting or the document is being laid out.</summary>
    Loading,

    /// <summary>The document is on screen.</summary>
    Ready,

    /// <summary>The document could not be shown. Nothing of it is on screen.</summary>
    Failed,

    /// <summary>The Microsoft Edge WebView2 Runtime is not installed, so no document can be shown.</summary>
    RuntimeMissing,
}

/// <summary>
/// Shows one HTML document given as a string, passively: no scripts, no network, no navigation, nothing
/// kept on disk. The counterpart of the Swift app's <c>SteamConfirmationPage</c> (a <c>WKWebView</c>).
/// </summary>
/// <remarks>
/// Set <see cref="Html"/>; <see cref="Ready"/> or <see cref="Failed"/> follows. The view fills the space it
/// is given. It is a window of its own inside the app's window, so nothing of WPF can be drawn over it and
/// opacity, transforms and clips of its parents do not apply to it; use <see cref="CornerRadius"/> for
/// rounded corners. See the README of this folder for everything it guarantees.
/// </remarks>
public sealed class WebContentView : FrameworkElement
{
    /// <summary>The text the Swift app shows when the page cannot be loaded.</summary>
    public const string FailedMessage = "The details viewer could not load. Try again.";

    /// <summary>The text for a PC without the WebView2 Runtime.</summary>
    public const string RuntimeMissingMessage =
        "The details viewer needs the Microsoft Edge WebView2 Runtime, which is not installed on this PC.";

    public static readonly DependencyProperty HtmlProperty = DependencyProperty.Register(
        nameof(Html), typeof(string), typeof(WebContentView),
        new PropertyMetadata(null, (view, _) => ((WebContentView)view).Start()));

    public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.Register(
        nameof(CornerRadius), typeof(double), typeof(WebContentView),
        new PropertyMetadata(0.0, (view, _) => ((WebContentView)view).ApplyCorners()));

    public static readonly DependencyProperty PageBackgroundProperty = DependencyProperty.Register(
        nameof(PageBackground), typeof(Color), typeof(WebContentView),
        new PropertyMetadata(Color.FromRgb(0x20, 0x22, 0x23), (view, _) => ((WebContentView)view).ApplyBackground()));

    private WebView2? browser;
    private CoreWebView2? core;
    private Task<CoreWebView2>? browserTask;
    private WebContentSession? session;
    private int epoch;       // Counts browsers taken down: work begun for an earlier one stops.
    private int generation;  // Counts loads: an answer to an earlier one is ignored.
    private string? expectedAddress;   // The one navigation that is allowed next.
    private string? servedAddress;     // The one request that is answered with the document next.
    private byte[]? servedDocument;
    private ulong? navigationId;
    private bool cornersPending;

    public WebContentView()
    {
        Focusable = false;
        Loaded += (_, _) => Start();
        Unloaded += (_, _) => Stop();
        SizeChanged += (_, _) => ApplyCornersSoon();
    }

    /// <summary>Raised each time a document has been loaded and is on screen (Swift: <c>onReady</c>).</summary>
    public event EventHandler? Ready;

    /// <summary>
    /// Raised when the document cannot be shown: the engine is missing or did not start, the protections
    /// could not be installed, loading failed, or the engine's process ended (Swift: <c>onFailure</c>).
    /// <see cref="State"/> and <see cref="FailureMessage"/> tell which.
    /// </summary>
    public event EventHandler? Failed;

    /// <summary>Raised after <see cref="State"/> changed.</summary>
    public event EventHandler? StateChanged;

    /// <summary>The document to show. Null or empty shows nothing. Setting the same text again does not reload.</summary>
    public string? Html
    {
        get => (string?)GetValue(HtmlProperty);
        set => SetValue(HtmlProperty, value);
    }

    /// <summary>Radius of the view's corners, in WPF units (Swift: <c>.clipShape(RoundedRectangle(cornerRadius:))</c>).</summary>
    public double CornerRadius
    {
        get => (double)GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    /// <summary>
    /// The colour shown until the document has painted and wherever it paints nothing. The engine cannot be
    /// see-through here as it is in the Swift app, so this is the page colour of the Swift app's documents.
    /// </summary>
    public Color PageBackground
    {
        get => (Color)GetValue(PageBackgroundProperty);
        set => SetValue(PageBackgroundProperty, value);
    }

    public WebContentState State { get; private set; }

    /// <summary>What to tell the user in the states Failed and RuntimeMissing; otherwise null.</summary>
    public string? FailureMessage => State switch
    {
        WebContentState.Failed => FailedMessage,
        WebContentState.RuntimeMissing => RuntimeMissingMessage,
        _ => null,
    };

    /// <summary>For a diagnostic log: what went wrong. Never contains anything of the document.</summary>
    public string? FailureDetail { get; private set; }

    /// <summary>Whether the WebView2 Runtime is installed. Reads the registry; call it off the screen's hot path.</summary>
    public static bool IsRuntimeAvailable => WebContentSession.RuntimeVersion() is not null;

    /// <summary>The installed WebView2 Runtime's version, or null.</summary>
    public static string? RuntimeVersion => WebContentSession.RuntimeVersion();

    /// <summary>Microsoft's installer of the WebView2 Runtime, for <see cref="Shell.OpenInDefaultBrowserAsync"/>.</summary>
    public static Uri RuntimeInstallerAddress { get; } = new("https://go.microsoft.com/fwlink/p/?LinkId=2124703");

    /// <summary>
    /// Deletes engine folders that copies of the app left in the temporary files when they ended with a view
    /// open or crashed. Also done whenever an engine starts; the app may call it once at start. Never throws.
    /// </summary>
    public static void RemoveLeftoverFiles() => WebContentSession.PurgeAbandonedFolders();

    /// <summary>Loads the current document again from the start, with a new engine view. For a "Try again" button.</summary>
    public void Reload()
    {
        Stop();
        Start();
    }

    // For tests.
    internal Func<Task<WebContentSession>>? SessionSource { get; init; }
    internal bool UnsafeAllowRequestsForTests { get; init; }
    internal int BlockedRequests { get; private set; }
    internal int BlockedNavigations { get; private set; }
    internal int AnsweredRequests { get; private set; }
    internal int RemovedMenuItems { get; private set; }
    internal WebView2? Browser => browser;
    internal CoreWebView2? Core => core;
    internal WebContentSession? Session => session;

    protected override int VisualChildrenCount => browser is null ? 0 : 1;

    protected override Visual GetVisualChild(int index) =>
        browser is { } child && index == 0 ? child : throw new ArgumentOutOfRangeException(nameof(index));

    protected override Size MeasureOverride(Size availableSize)
    {
        browser?.Measure(availableSize);
        // Like the Swift view: takes what it is offered and asks for nothing itself.
        return new Size(
            double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width,
            double.IsInfinity(availableSize.Height) ? 0 : availableSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        browser?.Arrange(new Rect(finalSize));
        return finalSize;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        ApplyCornersSoon();
    }

    private void Start()
    {
        var load = ++generation;
        var html = Html;
        FailureDetail = null;
        if (string.IsNullOrEmpty(html))
        {
            Stop();
            return;
        }
        SetState(WebContentState.Loading);
        if (IsLoaded) _ = LoadAsync(load, html);
    }

    /// <summary>Takes the engine view down (Swift: <c>dismantleNSView</c>). The document stays set and loads again when the view is shown again.</summary>
    private void Stop()
    {
        TakeDown();
        SetState(string.IsNullOrEmpty(Html) ? WebContentState.Empty : WebContentState.Loading);
    }

    private void TakeDown()
    {
        epoch++;
        generation++;
        expectedAddress = null;
        servedAddress = null;
        servedDocument = null;
        navigationId = null;
        browserTask = null;
        if (core is { } oldCore)
        {
            core = null;
            Unsubscribe(oldCore);
        }
        if (browser is { } oldBrowser)
        {
            browser = null;
            oldBrowser.SizeChanged -= OnBrowserSizeChanged;
            RemoveLogicalChild(oldBrowser);
            RemoveVisualChild(oldBrowser);
            oldBrowser.Dispose();
            InvalidateMeasure();
        }
        if (session is { } oldSession)
        {
            session = null;
            oldSession.Release();
        }
    }

    private async Task LoadAsync(int load, string html)
    {
        try
        {
            var target = await (browserTask ??= CreateBrowserAsync());
            if (load != generation) return;
            target.Stop();
            navigationId = null;
            servedDocument = Encoding.UTF8.GetBytes(html);
            servedAddress = null;
            // An address nobody can guess or reach: the engine asks this view for it and gets the document.
            expectedAddress = "https://" + Guid.NewGuid().ToString("N") + ".vault.invalid/";
            target.Navigate(expectedAddress);
        }
        catch (Exception) when (load != generation)
        {
            // The view was closed or given another document meanwhile; what the abandoned load ran into
            // (usually "the control was disposed") no longer concerns anybody.
        }
        catch (Exception error)
        {
            Fail(WebContentSession.IsRuntimeMissing(error) ? WebContentState.RuntimeMissing : WebContentState.Failed, Describe(error));
        }
    }

    private async Task<CoreWebView2> CreateBrowserAsync()
    {
        var mine = epoch;
        WebContentSession acquired;
        if (SessionSource is { } source)
        {
            acquired = await source();
            acquired.Retain();
        }
        else
        {
            acquired = await WebContentSession.AcquireAsync();
        }
        if (mine != epoch)
        {
            acquired.Release();
            throw new OperationCanceledException();
        }
        session = acquired;

        var view = new WebView2
        {
            AllowExternalDrop = false,
            DefaultBackgroundColor = ToDrawingColor(PageBackground),
        };
        AutomationProperties.SetName(view, AutomationProperties.GetName(this));
        browser = view;
        view.SizeChanged += OnBrowserSizeChanged;
        AddVisualChild(view);
        AddLogicalChild(view);
        InvalidateMeasure();

        var options = acquired.Environment.CreateCoreWebView2ControllerOptions();
        // Swift: WKWebsiteDataStore.nonPersistent(). Cookies, cache and storage live in memory only.
        options.IsInPrivateModeEnabled = true;
        acquired.MarkEngineStarted();
        await view.EnsureCoreWebView2Async(acquired.Environment, options);
        if (mine != epoch) throw new OperationCanceledException();

        var created = view.CoreWebView2;
        // Before any markup is loaded. If one of the protections cannot be installed this throws and
        // nothing is loaded (Swift: "Do not load any supplied markup if the blocker cannot be installed").
        Protect(created);
        core = created;
        ApplyCorners();
        return created;
    }

    private void Protect(CoreWebView2 target)
    {
        var settings = target.Settings;
        settings.IsScriptEnabled = false;                 // Swift: allowsContentJavaScript = false
        settings.AreDefaultScriptDialogsEnabled = false;
        settings.IsWebMessageEnabled = false;
        settings.AreHostObjectsAllowed = false;
        settings.AreDevToolsEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false; // No reload, find, print, zoom, back; copy and select all stay.
        settings.IsBuiltInErrorPageEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsZoomControlEnabled = false;
        settings.IsPinchZoomEnabled = false;
        settings.IsSwipeNavigationEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsReputationCheckingRequired = false;     // Otherwise SmartScreen would be asked about addresses.

        target.WebResourceRequested += OnWebResourceRequested;
        target.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
        target.NavigationStarting += OnNavigationStarting;
        target.FrameNavigationStarting += OnFrameNavigationStarting;
        target.NavigationCompleted += OnNavigationCompleted;
        target.NewWindowRequested += OnNewWindowRequested;
        target.DownloadStarting += OnDownloadStarting;
        target.PermissionRequested += OnPermissionRequested;
        target.LaunchingExternalUriScheme += OnLaunchingExternalUriScheme;
        target.BasicAuthenticationRequested += OnBasicAuthenticationRequested;
        target.ClientCertificateRequested += OnClientCertificateRequested;
        target.ServerCertificateErrorDetected += OnServerCertificateErrorDetected;
        target.ContextMenuRequested += OnContextMenuRequested;
        target.ProcessFailed += OnProcessFailed;
    }

    private void Unsubscribe(CoreWebView2 target)
    {
        try
        {
            target.WebResourceRequested -= OnWebResourceRequested;
            target.NavigationStarting -= OnNavigationStarting;
            target.FrameNavigationStarting -= OnFrameNavigationStarting;
            target.NavigationCompleted -= OnNavigationCompleted;
            target.NewWindowRequested -= OnNewWindowRequested;
            target.DownloadStarting -= OnDownloadStarting;
            target.PermissionRequested -= OnPermissionRequested;
            target.LaunchingExternalUriScheme -= OnLaunchingExternalUriScheme;
            target.BasicAuthenticationRequested -= OnBasicAuthenticationRequested;
            target.ClientCertificateRequested -= OnClientCertificateRequested;
            target.ServerCertificateErrorDetected -= OnServerCertificateErrorDetected;
            target.ContextMenuRequested -= OnContextMenuRequested;
            target.ProcessFailed -= OnProcessFailed;
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException or InvalidCastException)
        {
            // The engine's process is already gone and its objects with it; there is nothing left to unsubscribe from.
        }
    }

    /// <summary>
    /// The Swift app's content rule <c>^[a-zA-Z]+://</c> with the action "block": every address with a
    /// scheme and "//", so http, https, ws, ftp, file. In-document <c>data:</c> pictures have no "//".
    /// </summary>
    internal static bool IsBlockedAddress(string address)
    {
        var letters = 0;
        while (letters < address.Length && char.IsAsciiLetter(address[letters])) letters++;
        return letters > 0 && address.AsSpan(letters).StartsWith("://", StringComparison.Ordinal);
    }

    /// <summary>
    /// Sent with the document. "sandbox" gives it an origin of its own and stops what a page may do by
    /// itself (refresh to another address, forms, pop-ups, scripts); frames are refused before the engine
    /// connects anywhere for them. Without this the engine opens a connection for such a navigation before
    /// it asks whether the navigation is allowed.
    /// </summary>
    internal const string DocumentHeaders =
        "Content-Type: text/html; charset=utf-8\r\n"
        + "Cache-Control: no-store\r\n"
        + "Referrer-Policy: no-referrer\r\n"
        + "Content-Security-Policy: sandbox; frame-src 'none'; child-src 'none'";

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var address = e.Request.Uri;
        var environment = session?.Environment;
        if (environment is null) return;
        if (servedAddress is not null && servedDocument is { } document
            && e.ResourceContext == CoreWebView2WebResourceContext.Document
            && string.Equals(address, servedAddress, StringComparison.Ordinal))
        {
            // Answered once: the document cannot be fetched a second time, by a reload or by itself.
            servedAddress = null;
            servedDocument = null;
            AnsweredRequests++;
            e.Response = environment.CreateWebResourceResponse(
                new MemoryStream(document, writable: false), 200, "OK",
                DocumentHeaders);
            return;
        }
        if (UnsafeAllowRequestsForTests || !IsBlockedAddress(address)) return;
        BlockedRequests++;
        e.Response = environment.CreateWebResourceResponse(null, 403, "Blocked", "");
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        // Swift: "Permit only the initial in-memory page, then block navigation."
        if (expectedAddress is { } expected && string.Equals(e.Uri, expected, StringComparison.Ordinal) && !e.IsRedirected)
        {
            expectedAddress = null;
            servedAddress = expected;
            navigationId = e.NavigationId;
            return;
        }
        e.Cancel = true;
        BlockedNavigations++;
    }

    private void OnFrameNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        e.Cancel = true;
        BlockedNavigations++;
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (navigationId is not { } current || e.NavigationId != current) return;
        navigationId = null;
        servedAddress = null;
        servedDocument = null;
        if (e.IsSuccess)
        {
            SetState(WebContentState.Ready);
            Ready?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            Fail(WebContentState.Failed, "Loading ended with " + e.WebErrorStatus + ".");
        }
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true; // Handled without a window: nothing opens.
        BlockedNavigations++;
    }

    private static void OnDownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs e)
    {
        e.Cancel = true;
        e.Handled = true;
    }

    private static void OnPermissionRequested(object? sender, CoreWebView2PermissionRequestedEventArgs e)
    {
        e.State = CoreWebView2PermissionState.Deny;
        e.Handled = true;
    }

    private static void OnLaunchingExternalUriScheme(object? sender, CoreWebView2LaunchingExternalUriSchemeEventArgs e) => e.Cancel = true;

    private static void OnBasicAuthenticationRequested(object? sender, CoreWebView2BasicAuthenticationRequestedEventArgs e) => e.Cancel = true;

    private static void OnClientCertificateRequested(object? sender, CoreWebView2ClientCertificateRequestedEventArgs e)
    {
        e.Cancel = true;
        e.Handled = true;
    }

    private static void OnServerCertificateErrorDetected(object? sender, CoreWebView2ServerCertificateErrorDetectedEventArgs e) =>
        e.Action = CoreWebView2ServerCertificateErrorAction.Cancel;

    /// <summary>Of the engine's own right-click menu only what a read-only page needs stays.</summary>
    internal static bool IsAllowedMenuItem(string name) => name is "copy" or "selectAll";

    private void OnContextMenuRequested(object? sender, CoreWebView2ContextMenuRequestedEventArgs e)
    {
        var items = e.MenuItems;
        for (var index = items.Count - 1; index >= 0; index--)
        {
            var item = items[index];
            if (item.Kind == CoreWebView2ContextMenuItemKind.Command && IsAllowedMenuItem(item.Name)) continue;
            items.RemoveAt(index);
            RemovedMenuItems++;
        }
        if (items.Count == 0) e.Handled = true;
    }

    private void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        // Swift: webViewWebContentProcessDidTerminate. The engine restarts its graphics and helper processes
        // by itself; those are not a failure of the page.
        if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited
            or CoreWebView2ProcessFailedKind.RenderProcessExited
            or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive
            or CoreWebView2ProcessFailedKind.FrameRenderProcessExited)
        {
            Fail(WebContentState.Failed, "The engine reported " + e.ProcessFailedKind + ".");
        }
    }

    private void Fail(WebContentState state, string detail)
    {
        // Nothing of a half-loaded or crashed page stays on screen, and the next attempt starts clean.
        TakeDown();
        FailureDetail = detail;
        SetState(state);
        Failed?.Invoke(this, EventArgs.Empty);
    }

    private void SetState(WebContentState state)
    {
        if (State == state) return;
        State = state;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private static string Describe(Exception error) =>
        error.GetType().Name + " (0x" + error.HResult.ToString("X8", System.Globalization.CultureInfo.InvariantCulture) + "): " + error.Message;

    private static System.Drawing.Color ToDrawingColor(Color color) => System.Drawing.Color.FromArgb(255, color.R, color.G, color.B);

    private void ApplyBackground()
    {
        if (browser is { } view) view.DefaultBackgroundColor = ToDrawingColor(PageBackground);
    }

    private void OnBrowserSizeChanged(object sender, SizeChangedEventArgs e) => ApplyCornersSoon();

    /// <summary>After layout has moved the engine's window, so its real size is known.</summary>
    private void ApplyCornersSoon()
    {
        if (cornersPending) return;
        cornersPending = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            cornersPending = false;
            ApplyCorners();
        });
    }

    /// <summary>
    /// Rounds the engine's window itself, the only way to clip a window inside a WPF window. The edge of
    /// the curve is not smoothed.
    /// </summary>
    private void ApplyCorners()
    {
        if (browser is not { } view) return;
        var window = view.Handle;
        if (window == 0 || !AppNative.GetWindowRect(window, out var bounds)) return;
        var width = bounds.Right - bounds.Left;
        var height = bounds.Bottom - bounds.Top;
        var diameter = 2 * ScreenUnits.ToPixels(Math.Max(0, CornerRadius), ScreenUnits.ScaleOf(window));
        if (diameter <= 0 || width <= 0 || height <= 0)
        {
            _ = AppNative.SetWindowRgn(window, 0, redraw: true);
            return;
        }
        diameter = Math.Min(diameter, Math.Min(width, height));
        var region = AppNative.CreateRoundRectRgn(0, 0, width + 1, height + 1, diameter, diameter);
        if (region == 0) return;
        // On success the window owns the region.
        if (AppNative.SetWindowRgn(window, region, redraw: true) == 0) _ = AppNative.DeleteObject(region);
    }
}
