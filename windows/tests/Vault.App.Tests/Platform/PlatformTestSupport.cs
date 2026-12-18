using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;
using Vault.App.Platform;
using Vault.App.Tests.Support;

namespace Vault.App.Tests;

/// <summary>A real window for tests that nobody sees and that never takes the keyboard: far off every screen, not activated, not in the taskbar.</summary>
internal static class PlatformTestWindow
{
    public const double OffScreen = -30000;

    public static Window Show(UIElement? content = null, double width = 420, double height = 320, double left = OffScreen, double top = OffScreen)
    {
        var window = new Window
        {
            Content = content,
            Width = width,
            Height = height,
            Left = left,
            Top = top,
            WindowStartupLocation = WindowStartupLocation.Manual,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowActivated = false,
            ShowInTaskbar = false,
            Focusable = false,
            Title = "Vault platform test window",
        };
        window.SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(window).Handle;
            var style = PlatformTestNative.GetWindowLongPtrW(handle, PlatformTestNative.GwlExStyle);
            _ = PlatformTestNative.SetWindowLongPtrW(handle, PlatformTestNative.GwlExStyle,
                (nint)(style.ToInt64() | PlatformTestNative.WsExNoActivate | PlatformTestNative.WsExToolWindow));
        };
        window.Show();
        return window;
    }

    public static nint HandleOf(Window window) => new WindowInteropHelper(window).Handle;
}

/// <summary>A folder of this test under the temporary files, deleted when the test is over.</summary>
internal sealed class PlatformTempFolder : IDisposable
{
    public PlatformTempFolder()
    {
        // Directly under the temporary files: no folder of the tests' own that would stay behind empty.
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Vault platform test " + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string name, string text = "x")
    {
        var path = System.IO.Path.Combine(Path, name);
        System.IO.File.WriteAllText(path, text);
        return path;
    }

    public string File(string name, byte[] data)
    {
        var path = System.IO.Path.Combine(Path, name);
        System.IO.File.WriteAllBytes(path, data);
        return path;
    }

    public string Folder(string name)
    {
        var path = System.IO.Path.Combine(Path, name);
        _ = Directory.CreateDirectory(path);
        return path;
    }

    public void Dispose()
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            try
            {
                if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(20); // A watcher or a just-ended process is letting go of the folder.
            }
        }
        Directory.Delete(Path, recursive: true);
    }
}

/// <summary>A registry key of this test: HKCU\Software\Vault Tests\&lt;random&gt;, deleted when the test is over. Never a real key.</summary>
internal sealed class PlatformTestRegistry : IDisposable
{
    private const string Parent = @"Software\Vault Tests";

    // Tests run side by side: one must not remove the shared parent key while another is creating its own key in it.
    private static readonly Lock Gate = new();
    private static int live;

    private readonly string name = Guid.NewGuid().ToString("N");

    public PlatformTestRegistry()
    {
        lock (Gate)
        {
            Root = Create();
            live++;
        }
    }

    private RegistryKey Create()
    {
        // The tests of the core project, in another process, share the parent key and remove it when it is
        // empty. If that happens between the two steps of creating this key, creating is simply done again.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return Registry.CurrentUser.CreateSubKey(Parent + "\\" + name, writable: true);
            }
            catch (IOException) when (attempt < 20)
            {
                Thread.Yield();
            }
        }
    }

    public RegistryKey Root { get; }

    public void Dispose()
    {
        lock (Gate)
        {
            Root.Dispose();
            Registry.CurrentUser.DeleteSubKeyTree(Parent + "\\" + name, throwOnMissingSubKey: false);
            if (--live > 0) return;
            try
            {
                using (var parent = Registry.CurrentUser.OpenSubKey(Parent, writable: false))
                {
                    if (parent is null || parent.SubKeyCount != 0 || parent.ValueCount != 0) return;
                }
                Registry.CurrentUser.DeleteSubKey(Parent, throwOnMissingSubKey: false);
            }
            catch (Exception error) when (error is InvalidOperationException or IOException)
            {
                // Another process added its key to the parent, or removed the parent, in this very moment: it stays, or is gone.
            }
        }
    }
}

/// <summary>A web server inside the test on a local port. It answers everything with "not found" and remembers what was asked.</summary>
internal sealed class PlatformHttpCounter : IDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly List<string> paths = [];
    private int connections;

    public PlatformHttpCounter()
    {
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptAsync);
    }

    public int Port { get; }

    public string Address(string path) => "http://127.0.0.1:" + Port + "/" + path;

    /// <summary>Connections made, whether or not a request followed.</summary>
    public int Connections => Volatile.Read(ref connections);

    public IReadOnlyList<string> Paths
    {
        get { lock (paths) return paths.ToArray(); }
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync(stop.Token);
                _ = Interlocked.Increment(ref connections);
                _ = Task.Run(() => AnswerAsync(client));
            }
        }
        catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // Stopped.
        }
    }

    private async Task AnswerAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                var stream = client.GetStream();
                var buffer = new byte[4096];
                var text = new StringBuilder();
                while (!text.ToString().Contains("\r\n", StringComparison.Ordinal))
                {
                    var read = await stream.ReadAsync(buffer, stop.Token);
                    if (read == 0) break;
                    _ = text.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }
                var parts = text.ToString().Split("\r\n")[0].Split(' ');
                if (parts.Length >= 2)
                {
                    lock (paths) paths.Add(parts[1]);
                }
                await stream.WriteAsync("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), stop.Token);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
            // The other side went away.
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        listener.Stop();
    }
}

/// <summary>A test that needs the Microsoft Edge WebView2 Runtime; skipped, saying so, on a PC without it.</summary>
internal sealed class PlatformWebViewFactAttribute : FactAttribute
{
    public PlatformWebViewFactAttribute()
    {
        if (WebContentView.RuntimeVersion is null)
        {
            Skip = "The Microsoft Edge WebView2 Runtime is not installed on this PC, so the web content view cannot be tested here.";
        }
    }
}

internal static partial class PlatformTestNative
{
    public const int GwlStyle = -16;
    public const int GwlExStyle = -20;
    public const long WsExNoActivate = 0x08000000;
    public const long WsExToolWindow = 0x00000080;
    public const long WsExTopmost = 0x00000008;
    public const long WsExTransparent = 0x00000020;
    public const long WsExAppWindow = 0x00040000;

    [LibraryImport("user32.dll")]
    public static partial nint GetWindowLongPtrW(nint window, int index);

    [LibraryImport("user32.dll")]
    public static partial nint SetWindowLongPtrW(nint window, int index, nint value);

    [LibraryImport("user32.dll")]
    public static partial nint SendMessageW(nint window, int message, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    public static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsWindow(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool EnableWindow(nint window, [MarshalAs(UnmanagedType.Bool)] bool enable);

    [LibraryImport("user32.dll")]
    public static partial int GetWindowRgn(nint window, nint region);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsClipboardFormatAvailable(uint format);

    [LibraryImport("user32.dll")]
    public static partial int CountClipboardFormats();

    [LibraryImport("gdi32.dll")]
    public static partial nint CreateRectRgn(int left, int top, int right, int bottom);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeleteObject(nint handle);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool PtInRegion(nint region, int x, int y);

    /// <summary>The kind of the window's region: 0 none, 2 a rectangle, 3 anything else; and whether a point is inside it.</summary>
    public static (int Kind, bool ContainsPoint) RegionOf(nint window, int x, int y)
    {
        var region = CreateRectRgn(0, 0, 0, 0);
        try
        {
            var kind = GetWindowRgn(window, region);
            return (kind, kind != 0 && PtInRegion(region, x, y));
        }
        finally
        {
            _ = DeleteObject(region);
        }
    }
}

internal static class PlatformWait
{
    public static readonly TimeSpan Short = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan Long = TimeSpan.FromSeconds(60);

    /// <summary>Waits, pumping the user-interface thread, for something another thread or process does.</summary>
    public static void Until(Func<bool> condition, string what, TimeSpan? timeout = null) =>
        StaTest.PumpUntil(condition, timeout ?? Short, what);

    /// <summary>
    /// Lets the user-interface thread run for a while: only for showing that something does not happen,
    /// which no event can announce.
    /// </summary>
    public static void For(TimeSpan time)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        StaTest.PumpUntil(() => watch.Elapsed >= time, time + Short, "time to pass");
    }
}
