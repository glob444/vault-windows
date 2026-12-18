using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using Microsoft.Web.WebView2.Core;

namespace Vault.App.Platform;

/// <summary>
/// The browser engine behind every <see cref="WebContentView"/>: one WebView2 environment with its own
/// user-data folder under the temporary files, started when the first view needs it and taken down, with
/// its folder, when the engine has exited after the last view closed. Used on the user-interface thread only.
/// </summary>
internal sealed class WebContentSession
{
    private static readonly List<WebContentSession> Live = [];
    private static WebContentSession? shared;
    private static Task<WebContentSession>? creating;

    private readonly TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly LoopbackSink? sink;
    private int users;
    private bool engineRunning;
    private bool closed;

    private WebContentSession(CoreWebView2Environment environment, string userDataFolder, LoopbackSink? sink)
    {
        Environment = environment;
        UserDataFolder = userDataFolder;
        this.sink = sink;
        environment.BrowserProcessExited += OnBrowserProcessExited;
        Live.Add(this);
    }

    public CoreWebView2Environment Environment { get; }

    /// <summary>The folder the engine keeps its files in while it runs. Deleted afterwards.</summary>
    public string UserDataFolder { get; }

    /// <summary>How many connections the engine tried to make to the network (all refused); for tests.</summary>
    public int RefusedConnections => sink?.Connections ?? 0;

    /// <summary>True once the session is over: its engine has exited and its folder is being deleted.</summary>
    public bool IsClosed => closed;

    /// <summary>Completes when the session is over and its folder is gone (or could not be deleted in four seconds).</summary>
    public Task Finished => finished.Task;

    /// <summary>Completes when no session is left at all; for tests.</summary>
    internal static Task WhenIdle => Task.WhenAll(Live.ConvertAll(session => session.Finished));

    /// <summary>The folder that holds one sub-folder per engine session of every running copy of the app.</summary>
    internal static string DefaultRootFolder => Path.Combine(Path.GetTempPath(), AppInfo.Current.Name, "WebView");

    /// <summary>The installed WebView2 Runtime's version, or null when there is none.</summary>
    public static string? RuntimeVersion(string? browserExecutableFolder = null)
    {
        try
        {
            var version = CoreWebView2Environment.GetAvailableBrowserVersionString(browserExecutableFolder);
            return string.IsNullOrEmpty(version) ? null : version;
        }
        catch (Exception error) when (IsRuntimeMissing(error))
        {
            return null;
        }
    }

    /// <summary>
    /// The session all views share, created on first use and already retained for the caller: pair every
    /// call with <see cref="Release"/>. When its last view lets go it is retired and the next call starts
    /// a new one, so a view never has to start an engine in a folder whose previous engine is still exiting.
    /// </summary>
    public static async Task<WebContentSession> AcquireAsync()
    {
        var pending = creating ??= CreateSharedAsync();
        WebContentSession session;
        try
        {
            session = await pending;
        }
        catch
        {
            if (ReferenceEquals(creating, pending)) creating = null;
            throw;
        }
        session.users++;
        return session;
    }

    private static async Task<WebContentSession> CreateSharedAsync()
    {
        var session = await CreateAsync(new WebContentSessionOptions());
        shared = session;
        return session;
    }

    /// <summary>A session of its own with other settings, not retained; for tests that need to switch a protection off.</summary>
    internal static Task<WebContentSession> CreateIsolatedAsync(WebContentSessionOptions options) => CreateAsync(options);

    public void Retain() => users++;

    /// <summary>A view is about to start (or restart) the engine of this session.</summary>
    public void MarkEngineStarted() => engineRunning = true;

    public void Release()
    {
        if (users > 0) users--;
        if (users > 0 || closed) return;
        Retire();
        // With its last view closed a running engine exits by itself; OnBrowserProcessExited then finishes.
        if (!engineRunning) Close();
    }

    private void Retire()
    {
        if (!ReferenceEquals(shared, this)) return;
        shared = null;
        creating = null;
    }

    private void OnBrowserProcessExited(object? sender, CoreWebView2BrowserProcessExitedEventArgs e)
    {
        engineRunning = false;
        // Still in use means the engine crashed: its views report the failure and let go, which ends here too.
        if (users == 0) Close();
    }

    private void Close()
    {
        if (closed) return;
        closed = true;
        Retire();
        Environment.BrowserProcessExited -= OnBrowserProcessExited;
        sink?.Dispose();
        _ = Live.Remove(this);
        DeleteFolderInBackground(UserDataFolder, finished);
    }

    private static async Task<WebContentSession> CreateAsync(WebContentSessionOptions options)
    {
        var root = options.RootFolder ?? DefaultRootFolder;
        PurgeAbandonedFolders(root);
        var folder = Path.Combine(root, FolderName(System.Environment.ProcessId, ProcessStartTicks()) + "-" + Guid.NewGuid().ToString("N")[..8]);
        _ = Directory.CreateDirectory(folder);
        LoopbackSink? sink = null;
        try
        {
            if (options.RefuseNetwork) sink = new LoopbackSink();
            var environmentOptions = new CoreWebView2EnvironmentOptions(BrowserArguments(sink?.Port))
            {
                // No crash reports to Microsoft, no extensions, nobody else in this folder.
                IsCustomCrashReportingEnabled = true,
                AreBrowserExtensionsEnabled = false,
                ExclusiveUserDataFolderAccess = true,
            };
            var environment = await CoreWebView2Environment.CreateAsync(options.BrowserExecutableFolder, folder, environmentOptions);
            return new WebContentSession(environment, folder, sink);
        }
        catch
        {
            sink?.Dispose();
            DeleteFolderInBackground(folder, null);
            throw;
        }
    }

    /// <summary>
    /// The engine's command line. Beyond what each view blocks itself, the whole engine is cut off from the
    /// network: every connection goes to a "proxy" that is a local port of this app which closes it at once,
    /// and no host name is ever looked up. So nothing an HTML document can make the engine do (preconnect,
    /// name prefetch) and none of the engine's own background traffic leaves the PC.
    /// </summary>
    internal static string BrowserArguments(int? sinkPort)
    {
        var arguments = new List<string>
        {
            "--disable-background-networking",
            "--disable-component-update",
            "--disable-domain-reliability",
            "--disable-sync",
            "--disable-default-apps",
            "--no-pings",
            "--no-first-run",
        };
        if (sinkPort is { } port)
        {
            arguments.Add("--proxy-server=http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture));
            // Without this Chromium would connect to local addresses directly.
            arguments.Add("--proxy-bypass-list=<-loopback>");
            arguments.Add("--host-resolver-rules=\"MAP * ~NOTFOUND , EXCLUDE 127.0.0.1\"");
        }
        return string.Join(' ', arguments);
    }

    private static void DeleteFolderInBackground(string folder, TaskCompletionSource? done) => _ = Task.Run(async () =>
    {
        // The engine's helper processes let go of their files a moment after the main one has exited.
        for (var attempt = 0; attempt < 40; attempt++)
        {
            if (TryDelete(folder)) break;
            await Task.Delay(100);
        }
        _ = done?.TrySetResult();
    });

    private static bool TryDelete(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Removes the folders of copies of the app that ended without cleaning up (a crash, a kill, a view still open at exit).</summary>
    internal static void PurgeAbandonedFolders(string? rootFolder = null)
    {
        var root = rootFolder ?? DefaultRootFolder;
        string[] folders;
        try
        {
            if (!Directory.Exists(root)) return;
            folders = Directory.GetDirectories(root);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return;
        }
        foreach (var folder in folders)
        {
            if (!IsFolderOfRunningProcess(Path.GetFileName(folder))) DeleteFolderInBackground(folder, null);
        }
    }

    internal static string FolderName(int processId, long startTicks) =>
        processId.ToString(CultureInfo.InvariantCulture) + "-" + startTicks.ToString(CultureInfo.InvariantCulture);

    /// <summary>Whether a folder named by <see cref="FolderName"/> (plus a suffix) belongs to a process that is still running.</summary>
    internal static bool IsFolderOfRunningProcess(string name)
    {
        var parts = name.Split('-');
        if (parts.Length < 2
            || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var processId)
            || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var startTicks)) return false;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            return process.StartTime.ToUniversalTime().Ticks == startTicks;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false; // No such process, or it ended while being asked.
        }
    }

    private static long ProcessStartTicks()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return process.StartTime.ToUniversalTime().Ticks;
    }

    internal static bool IsRuntimeMissing(Exception error) =>
        error is WebView2RuntimeNotFoundException or DllNotFoundException or FileNotFoundException or DirectoryNotFoundException;
}

/// <param name="RefuseNetwork">Route every connection of the engine into a local port that closes it.</param>
/// <param name="BrowserExecutableFolder">A fixed runtime to use instead of the installed one; tests pass a folder without one.</param>
/// <param name="RootFolder">Where the session's folder is made; tests pass a folder of their own.</param>
internal sealed record WebContentSessionOptions(bool RefuseNetwork = true, string? BrowserExecutableFolder = null, string? RootFolder = null);

/// <summary>A local port that accepts every connection and closes it at once, counting them.</summary>
internal sealed class LoopbackSink : IDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private int connections;

    public LoopbackSink()
    {
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var token = stop.Token;
        _ = Task.Run(() => AcceptAsync(token));
    }

    public int Port { get; }

    public int Connections => Volatile.Read(ref connections);

    private async Task AcceptAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                using var socket = await listener.AcceptSocketAsync(cancellationToken);
                _ = Interlocked.Increment(ref connections);
                // Reset rather than a polite close: the engine gives up at once.
                socket.LingerState = new LingerOption(true, 0);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // Stopped.
        }
    }

    public void Dispose()
    {
        if (stop.IsCancellationRequested) return;
        stop.Cancel();
        listener.Stop();
    }
}
