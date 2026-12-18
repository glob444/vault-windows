using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Windows;
using System.Windows.Input;
using Vault.App.Platform;
using Vault.App.Tests.Support;

namespace Vault.App.Tests;

[Collection(WpfCollection.Name)]
public sealed class PlatformFolderWatcherTests
{
    private static readonly TimeSpan Quick = TimeSpan.FromMilliseconds(150);

    /// <summary>Counts the callbacks of a watcher and remembers when and where they came.</summary>
    private sealed class Calls
    {
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly List<TimeSpan> times = [];
        private readonly List<int> threads = [];

        public void Add()
        {
            lock (times)
            {
                times.Add(clock.Elapsed);
                threads.Add(Environment.CurrentManagedThreadId);
            }
        }

        public TimeSpan Now => clock.Elapsed;

        public int Count
        {
            get { lock (times) return times.Count; }
        }

        public IReadOnlyList<TimeSpan> Times
        {
            get { lock (times) return times.ToArray(); }
        }

        public IReadOnlyList<int> Threads
        {
            get { lock (times) return threads.ToArray(); }
        }

        /// <summary>Waits for at least one callback after this moment, and for the watcher to fall quiet again.</summary>
        public void ExpectMore(int after, string what)
        {
            PlatformWait.Until(() => Count > after, what);
            Settle();
        }

        /// <summary>Lets the trailing callback of a series arrive, so that the next step starts from quiet.</summary>
        public void Settle()
        {
            int before;
            do
            {
                before = Count;
                PlatformWait.For(Quick * 3);
            }
            while (Count != before);
        }
    }

    [Fact]
    public void AFolderThatIsNotThereCannotBeWatched()
    {
        using var root = new PlatformTempFolder();
        Assert.Null(FolderWatcher.Create(Path.Combine(root.Path, "missing"), () => { }));
        Assert.Null(FolderWatcher.Create(root.File("a-file.txt"), () => { }));
        Assert.Null(FolderWatcher.Create("C:\\this|is<not>a*path?", () => { }));
        _ = Assert.Throws<ArgumentException>(() => FolderWatcher.Create("", () => { }));
        _ = Assert.Throws<ArgumentNullException>(() => FolderWatcher.Create(root.Path, null!));
        Assert.Equal(TimeSpan.FromSeconds(1), FolderWatcher.Latency);
    }

    [Fact]
    public void EveryKindOfChangeIsReportedOnTheThreadThatMadeTheWatcher() => StaTest.Run(() =>
    {
        using var root = new PlatformTempFolder();
        var existing = root.File("existing.txt", "before");
        var deep = root.Folder("one\\two");
        var calls = new Calls();
        using var watcher = FolderWatcher.Create(root.Path + "\\", calls.Add, Quick) ?? throw new InvalidOperationException("Not watching.");
        calls.Settle();
        Assert.Equal(0, calls.Count); // Nothing from before the watcher existed.

        var seen = calls.Count;
        _ = root.File("new.txt");
        calls.ExpectMore(seen, "a new file to be reported");

        seen = calls.Count;
        File.AppendAllText(existing, " and after");
        calls.ExpectMore(seen, "a changed file to be reported");

        seen = calls.Count;
        File.Move(existing, Path.Combine(root.Path, "renamed.txt"));
        calls.ExpectMore(seen, "a renamed file to be reported");

        seen = calls.Count;
        File.Delete(Path.Combine(root.Path, "renamed.txt"));
        calls.ExpectMore(seen, "a deleted file to be reported");

        seen = calls.Count;
        File.WriteAllText(Path.Combine(deep, "deep.txt"), "x");
        calls.ExpectMore(seen, "a file two folders down to be reported");

        seen = calls.Count;
        _ = root.Folder("one\\three");
        calls.ExpectMore(seen, "a new folder to be reported");

        seen = calls.Count;
        Directory.Delete(Path.Combine(root.Path, "one"), recursive: true);
        calls.ExpectMore(seen, "a deleted folder to be reported");

        Assert.All(calls.Threads, thread => Assert.Equal(Environment.CurrentManagedThreadId, thread));
    });

    [Fact]
    public void ManyChangesGiveFewCallsNeverCloserThanTheLatencyAndOneAfterTheLast() => StaTest.Run(() =>
    {
        using var root = new PlatformTempFolder();
        var latency = TimeSpan.FromMilliseconds(600);
        var calls = new Calls();
        using var watcher = FolderWatcher.Create(root.Path, calls.Add, latency) ?? throw new InvalidOperationException("Not watching.");

        // Written by a worker, so that this thread is free to receive the calls as they come.
        var lastWrite = TimeSpan.Zero;
        var burst = Task.Run(() =>
        {
            for (var index = 0; index < 40; index++)
            {
                if (index == 39) lastWrite = calls.Now;
                File.WriteAllText(Path.Combine(root.Path, "file " + index + ".txt"), "x");
            }
            return calls.Now;
        });
        PlatformWait.Until(() => calls.Count >= 2 && burst.IsCompleted, "the first and the last call of a burst");
        var finished = burst.GetAwaiter().GetResult();
        PlatformWait.For(latency * 2);

        var times = calls.Times;
        // One at once, one after the last change, and at most one per latency in between.
        Assert.InRange(times.Count, 2, 2 + (int)(finished / latency) + 1);
        Assert.True(times[^1] >= lastWrite, "No call after the last change.");
        // Never two calls in quick succession (half the latency allows for a call that was received late).
        for (var index = 1; index < times.Count; index++) Assert.InRange(times[index] - times[index - 1], latency / 2, TimeSpan.FromMinutes(1));
    });

    [Fact]
    public void TheFirstChangeIsReportedAtOnceAndTheNextNotBeforeTheLatency() => StaTest.Run(() =>
    {
        using var root = new PlatformTempFolder();
        var latency = TimeSpan.FromSeconds(3);
        var calls = new Calls();
        using var watcher = FolderWatcher.Create(root.Path, calls.Add, latency) ?? throw new InvalidOperationException("Not watching.");

        var start = calls.Now;
        _ = root.File("first.txt");
        PlatformWait.Until(() => calls.Count >= 1, "the first change to be reported");
        Assert.InRange(calls.Times[0] - start, TimeSpan.Zero, latency / 2);

        _ = root.File("second.txt");
        PlatformWait.Until(() => calls.Count >= 2, "the second change to be reported");
        Assert.InRange(calls.Times[1] - calls.Times[0], latency - TimeSpan.FromMilliseconds(500), TimeSpan.FromMinutes(1));
    });

    [Fact]
    public void ADisposedWatcherIsSilent() => StaTest.Run(() =>
    {
        using var root = new PlatformTempFolder();
        var calls = new Calls();
        var watcher = FolderWatcher.Create(root.Path, calls.Add, Quick) ?? throw new InvalidOperationException("Not watching.");
        _ = root.File("first.txt");
        calls.ExpectMore(0, "the first change");

        // Disposed while a trailing call is still due.
        var seen = calls.Count;
        _ = root.File("second.txt");
        _ = root.File("third.txt");
        watcher.Dispose();
        watcher.Dispose();
        seen = Math.Max(seen, calls.Count);
        _ = root.File("fourth.txt");
        PlatformWait.For(Quick * 4);
        Assert.Equal(seen, calls.Count);

        // And the folder is free again.
        Directory.Delete(root.Path, recursive: true);
        Assert.False(Directory.Exists(root.Path));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheWatchBelongsToThePath(bool rename) => StaTest.Run(() =>
    {
        using var root = new PlatformTempFolder();
        var folder = root.Folder("accounts");
        _ = Directory.CreateDirectory(Path.Combine(folder, "inner"));
        var calls = new Calls();
        using var watcher = FolderWatcher.Create(folder, calls.Add, Quick) ?? throw new InvalidOperationException("Not watching.");

        // The folder goes away: the caller hears of it.
        if (rename) Directory.Move(folder, Path.Combine(root.Path, "moved"));
        else Directory.Delete(folder, recursive: true);
        calls.ExpectMore(0, "the loss of the folder to be reported");
        Assert.False(Directory.Exists(folder));

        // What happens to the folder under its new name is no longer this watcher's business.
        var seen = calls.Count;
        if (rename)
        {
            File.WriteAllText(Path.Combine(root.Path, "moved", "elsewhere.txt"), "x");
            PlatformWait.For(Quick * 4);
            Assert.Equal(seen, calls.Count);
        }

        // A folder of that name is there again: reported, and watched like the first.
        _ = Directory.CreateDirectory(folder);
        calls.ExpectMore(seen, "the return of the folder to be reported");

        seen = calls.Count;
        File.WriteAllText(Path.Combine(folder, "again.txt"), "x");
        calls.ExpectMore(seen, "a change in the folder that came back");

        // And once more, to show that it was not a single chance.
        seen = calls.Count;
        Directory.Delete(folder, recursive: true);
        calls.ExpectMore(seen, "the second loss of the folder");
        seen = calls.Count;
        _ = Directory.CreateDirectory(folder);
        calls.ExpectMore(seen, "the second return of the folder");
        seen = calls.Count;
        _ = Directory.CreateDirectory(Path.Combine(folder, "sub"));
        calls.ExpectMore(seen, "a change after the second return");
    });

    [Fact]
    public void TheFolderAboveMayGoAndComeBackToo() => StaTest.Run(() =>
    {
        using var root = new PlatformTempFolder();
        var above = root.Folder("above");
        var folder = Path.Combine(above, "middle", "accounts");
        _ = Directory.CreateDirectory(folder);
        var calls = new Calls();
        using var watcher = FolderWatcher.Create(folder, calls.Add, Quick) ?? throw new InvalidOperationException("Not watching.");

        // Windows removes a watched folder only when the watch lets go of it, which it does as soon as it
        // is told; the folders above it can be removed after that. File Explorer tries again in the same way.
        PlatformWait.Until(() =>
        {
            try
            {
                if (Directory.Exists(above)) Directory.Delete(above, recursive: true);
                return !Directory.Exists(above);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }, "the folders above to be deleted");
        calls.ExpectMore(0, "the loss of the folders above to be reported");

        // Coming back step by step: nothing to report until the folder itself is there.
        var seen = calls.Count;
        _ = Directory.CreateDirectory(above);
        _ = Directory.CreateDirectory(Path.Combine(above, "unrelated"));
        PlatformWait.For(Quick * 4);
        Assert.Equal(seen, calls.Count);
        _ = Directory.CreateDirectory(Path.Combine(above, "middle"));
        PlatformWait.For(Quick * 4);
        Assert.Equal(seen, calls.Count);

        _ = Directory.CreateDirectory(folder);
        calls.ExpectMore(seen, "the return of the folder to be reported");
        seen = calls.Count;
        File.WriteAllText(Path.Combine(folder, "file.txt"), "x");
        calls.ExpectMore(seen, "a change in the folder that came back");
    });

    [Fact]
    public void WithoutAUserInterfaceThreadTheCallComesOnABackgroundThread()
    {
        using var root = new PlatformTempFolder();
        using var called = new ManualResetEventSlim();
        var thread = 0;
        var maker = 0;
        FolderWatcher? watcher = null;
        var making = new Thread(() =>
        {
            maker = Environment.CurrentManagedThreadId;
            watcher = FolderWatcher.Create(root.Path, () =>
            {
                thread = Environment.CurrentManagedThreadId;
                called.Set();
            }, Quick);
        });
        making.Start();
        making.Join();
        try
        {
            Assert.NotNull(watcher);
            _ = root.File("x.txt");
            Assert.True(called.Wait(PlatformWait.Short), "No call within ten seconds.");
            Assert.NotEqual(0, thread);
            Assert.NotEqual(maker, thread);
        }
        finally
        {
            watcher?.Dispose();
        }
    }
}

[Collection(WpfCollection.Name)]
public sealed class PlatformLocalNotificationTests
{
    private static string Channel() => "local.vault.tests." + Guid.NewGuid().ToString("N");

    /// <summary>What observers were told, in order.</summary>
    private sealed class Heard
    {
        private readonly List<string> items = [];
        private TaskCompletionSource more = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<string> Items => [.. items];

        public Action<string?> As(string label) => @object =>
        {
            items.Add(label + "=" + (@object ?? "(none)"));
            var waiting = more;
            more = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.SetResult();
        };

        public async Task CountAsync(int count)
        {
            var deadline = Stopwatch.StartNew();
            while (items.Count < count)
            {
                Assert.True(deadline.Elapsed < PlatformWait.Short, $"Only {items.Count} of {count} notifications arrived: {string.Join(", ", items)}");
                _ = await Task.WhenAny(more.Task, Task.Delay(TimeSpan.FromMilliseconds(200)));
            }
        }
    }

    private static async Task WriteRawAsync(string channel, byte[] bytes)
    {
        await using var pipe = new NamedPipeClientStream(".", LocalNotificationCenter.PipeName(channel), PipeDirection.Out, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(5000);
        try
        {
            await pipe.WriteAsync(bytes);
            await pipe.FlushAsync();
        }
        catch (IOException)
        {
            // The listener stopped reading a message that was too long: what the test is about.
        }
    }

    [Fact]
    public void ThePipeNameComesFromTheChannel()
    {
        Assert.Equal("Vault.Notifications.local.vault", LocalNotificationCenter.PipeName("local.vault"));
        Assert.Equal("Vault.Notifications.local.vault-test", LocalNotificationCenter.PipeName("local.vault-test"));
        Assert.Equal("Vault.Notifications.a_b_c__d_", LocalNotificationCenter.PipeName("a\\b/c: d\u00e9"));
        _ = Assert.Throws<ArgumentException>(() => LocalNotificationCenter.PipeName(""));
        Assert.Equal(4096, LocalNotificationCenter.MaximumLength);
    }

    [Fact]
    public void APostedNotificationReachesItsObserversOnTheUserInterfaceThread() => StaTest.RunAsync(async () =>
    {
        var channel = Channel();
        using var center = new LocalNotificationCenter(channel);
        Assert.True(center.IsListening);
        var heard = new Heard();
        var threads = new List<int>();
        using var resize = center.AddObserver("local.vault.debug.resize", heard.As("resize"));
        using var second = center.AddObserver("local.vault.debug.resize", _ => threads.Add(Environment.CurrentManagedThreadId));
        using var toggle = center.AddObserver("local.vault.debug.toggleDetails", heard.As("toggle"));
        using var close = center.AddObserver("local.vault.debug.closeMain", heard.As("close"));

        Assert.True(await LocalNotificationCenter.PostAsync(channel, "local.vault.debug.resize", "900x640"));
        Assert.True(await LocalNotificationCenter.PostAsync(channel, "local.vault.debug.toggleDetails"));
        Assert.True(await LocalNotificationCenter.PostAsync(channel, "local.vault.debug.unknown", "ignored"));
        Assert.True(await LocalNotificationCenter.PostAsync(channel, "LOCAL.VAULT.DEBUG.CLOSEMAIN")); // Names are exact.
        Assert.True(await LocalNotificationCenter.PostAsync(channel, "local.vault.debug.closeMain", "ünï 密 🔐\nsecond line"));
        await heard.CountAsync(3);

        Assert.Equal(["resize=900x640", "toggle=(none)", "close=ünï 密 🔐\nsecond line"], heard.Items);
        Assert.Equal([Environment.CurrentManagedThreadId], threads);
    });

    [Fact]
    public void NotificationsInQuickSuccessionAllArriveInOrder() => StaTest.RunAsync(async () =>
    {
        var channel = Channel();
        using var center = new LocalNotificationCenter(channel);
        var heard = new Heard();
        using var observer = center.AddObserver("tick", heard.As("tick"));

        for (var index = 0; index < 40; index++) Assert.True(await LocalNotificationCenter.PostAsync(channel, "tick", index.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        await heard.CountAsync(40);

        Assert.Equal(Enumerable.Range(0, 40).Select(index => "tick=" + index), heard.Items);
    }, PlatformWait.Long);

    [Fact]
    public void WritesStraightToThePipeInQuickSuccessionAllArriveInOrder() => StaTest.RunAsync(async () =>
    {
        var channel = Channel();
        using var center = new LocalNotificationCenter(channel);
        var heard = new Heard();
        using var observer = center.AddObserver("tick", heard.As("tick"));

        // Each sender connects, writes and closes without waiting for anything.
        for (var index = 0; index < 150; index++) await WriteRawAsync(channel, Encoding.UTF8.GetBytes("tick\n" + index));
        await heard.CountAsync(150);

        Assert.Equal(Enumerable.Range(0, 150).Select(index => "tick=" + index), heard.Items);
        Assert.True(center.IsListening);
    }, PlatformWait.Long);

    [Fact]
    public void ARemovedObserverHearsNothingMore() => StaTest.RunAsync(async () =>
    {
        var channel = Channel();
        using var center = new LocalNotificationCenter(channel);
        var heard = new Heard();
        var removed = center.AddObserver("name", heard.As("removed"));
        using var kept = center.AddObserver("name", heard.As("kept"));

        Assert.True(await LocalNotificationCenter.PostAsync(channel, "name", "1"));
        await heard.CountAsync(2);
        removed.Dispose();
        removed.Dispose();
        Assert.True(await LocalNotificationCenter.PostAsync(channel, "name", "2"));
        await heard.CountAsync(3);

        Assert.Equal(["removed=1", "kept=1", "kept=2"], heard.Items);
        _ = Assert.Throws<ArgumentException>(() => center.AddObserver("", _ => { }));
        _ = Assert.Throws<ArgumentNullException>(() => center.AddObserver("name", null!));
    });

    [Fact]
    public void AScriptCanWriteToThePipeDirectly() => StaTest.RunAsync(async () =>
    {
        var channel = Channel();
        using var center = new LocalNotificationCenter(channel);
        var heard = new Heard();
        using var observer = center.AddObserver("local.vault.debug.resize", heard.As("resize"));

        // As `echo` writes it: with a line end after the name or after the object.
        await WriteRawAsync(channel, Encoding.UTF8.GetBytes("local.vault.debug.resize\r\n1200x800\r\n"));
        await WriteRawAsync(channel, Encoding.UTF8.GetBytes("local.vault.debug.resize\n"));
        await WriteRawAsync(channel, Encoding.UTF8.GetBytes("local.vault.debug.resize"));
        await heard.CountAsync(3);

        Assert.Equal(["resize=1200x800", "resize=", "resize=(none)"], heard.Items);
    });

    [Fact]
    public void WhatIsNotANotificationIsDroppedAndTheNextOneStillArrives() => StaTest.RunAsync(async () =>
    {
        var channel = Channel();
        using var center = new LocalNotificationCenter(channel);
        var heard = new Heard();
        using var observer = center.AddObserver("ok", heard.As("ok"));
        using var long1 = center.AddObserver(new string('n', 100), heard.As("long"));

        await WriteRawAsync(channel, []); // Nothing at all.
        await WriteRawAsync(channel, [0x6F, 0x6B, 0x0A, 0xFF, 0xFE, 0xC0]); // Not UTF-8.
        await WriteRawAsync(channel, Encoding.UTF8.GetBytes("\nonly an object"));
        await WriteRawAsync(channel, Encoding.UTF8.GetBytes(new string('n', 100) + "\n" + new string('x', LocalNotificationCenter.MaximumLength))); // Too long.
        Assert.True(await LocalNotificationCenter.PostAsync(channel, "ok", "after"));
        await heard.CountAsync(1);
        Assert.Equal(["ok=after"], heard.Items);

        // The longest one allowed does arrive.
        var longest = new string('x', LocalNotificationCenter.MaximumLength - 101);
        Assert.True(await LocalNotificationCenter.PostAsync(channel, new string('n', 100), longest));
        await heard.CountAsync(2);
        Assert.Equal("long=" + longest, heard.Items[1]);

        _ = await Assert.ThrowsAsync<ArgumentException>(() => LocalNotificationCenter.PostAsync(channel, "ok", new string('x', LocalNotificationCenter.MaximumLength)));
        _ = await Assert.ThrowsAsync<ArgumentException>(() => LocalNotificationCenter.PostAsync(channel, "two\nlines"));
        _ = await Assert.ThrowsAsync<ArgumentException>(() => LocalNotificationCenter.PostAsync(channel, ""));
    });

    [Fact]
    public void WhenNobodyListensThePostSaysSoAndDoesNotThrow() => StaTest.RunAsync(async () =>
    {
        var channel = Channel();
        Assert.False(await LocalNotificationCenter.PostAsync(channel, "anything"));

        var center = new LocalNotificationCenter(channel);
        var heard = new Heard();
        _ = center.AddObserver("anything", heard.As("heard"));
        Assert.True(await LocalNotificationCenter.PostAsync(channel, "anything", "1"));
        await heard.CountAsync(1);

        center.Dispose();
        center.Dispose();
        Assert.False(center.IsListening);
        await center.Completion.WaitAsync(PlatformWait.Short);
        Assert.False(await LocalNotificationCenter.PostAsync(channel, "anything", "2"));
        Assert.Equal(["heard=1"], heard.Items);

        // The channel is free for the next start of the app.
        using var next = new LocalNotificationCenter(channel);
        Assert.True(next.IsListening);
        using var observer = next.AddObserver("anything", heard.As("next"));
        Assert.True(await LocalNotificationCenter.PostAsync(channel, "anything", "3"));
        await heard.CountAsync(2);
        Assert.Equal(["heard=1", "next=3"], heard.Items);
    }, PlatformWait.Long);

    [Fact]
    public void APostCanBeCancelled() => StaTest.RunAsync(async () =>
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LocalNotificationCenter.PostAsync(Channel(), "anything", null, cancelled.Token));
    });
}

[Collection(WpfCollection.Name)]
public sealed class PlatformAppActivityTests
{
    [Fact]
    public void InputThatWindowsSawCountsOnlyWhileTheAppIsInFront() => StaTest.Run(() =>
    {
        using var monitor = new AppActivityMonitor();
        var count = 0;
        monitor.Activity += (sender, _) =>
        {
            Assert.Same(monitor, sender);
            count++;
        };

        monitor.CheckSystemInput(1, appInForeground: false); // A known starting point.
        count = 0;

        monitor.CheckSystemInput(2, appInForeground: true);
        Assert.Equal(1, count);
        // Nothing new since the last look.
        monitor.CheckSystemInput(2, appInForeground: true);
        Assert.Equal(1, count);
        // Input given to another program: not counted now, and not counted later when Vault comes to the front.
        monitor.CheckSystemInput(3, appInForeground: false);
        monitor.CheckSystemInput(3, appInForeground: true);
        Assert.Equal(1, count);
        // Windows could not say.
        monitor.CheckSystemInput(null, appInForeground: true);
        Assert.Equal(1, count);
        // The tick counter of Windows starts over after 49 days: any other value is new input.
        monitor.CheckSystemInput(0, appInForeground: true);
        Assert.Equal(2, count);

        // The look the timer takes: whatever it finds, it does not throw.
        monitor.CheckSystemInput();

        monitor.Dispose();
        var after = count;
        monitor.CheckSystemInput(99, appInForeground: true);
        monitor.CheckSystemInput();
        Assert.Equal(after, count);
        monitor.Dispose();
    });

    [Fact]
    public void KeysButtonsAndTheWheelInAWindowOfTheAppCount() => StaTest.Run(() =>
    {
        var window = PlatformTestWindow.Show();
        try
        {
            var source = PresentationSource.FromVisual(window) ?? throw new InvalidOperationException("The window has no source.");
            var monitor = new AppActivityMonitor();
            var count = 0;
            monitor.Activity += (_, _) => count++;
            var input = InputManager.Current;

            _ = input.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.F13) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Assert.Equal(1, count);
            // Releasing a key is not activity of its own, as on the Mac (.keyDown only).
            _ = input.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.F13) { RoutedEvent = Keyboard.PreviewKeyUpEvent });
            Assert.Equal(1, count);

            _ = input.ProcessInput(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseDownEvent });
            Assert.Equal(2, count);
            _ = input.ProcessInput(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right) { RoutedEvent = Mouse.PreviewMouseDownEvent });
            Assert.Equal(3, count);
            _ = input.ProcessInput(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Middle) { RoutedEvent = Mouse.PreviewMouseDownEvent });
            Assert.Equal(4, count);
            _ = input.ProcessInput(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseUpEvent });
            Assert.Equal(4, count);
            _ = input.ProcessInput(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120) { RoutedEvent = Mouse.PreviewMouseWheelEvent });
            Assert.Equal(5, count);

            // The "mouse move" WPF sends when content changes under a resting pointer: the pointer is where it was.
            // The first one brings the monitor up to date in case the person at this PC moved the mouse since
            // the monitor was made; the next two must then count for nothing.
            var pointer = ScreenUnits.CursorPosition();
            _ = input.ProcessInput(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.PreviewMouseMoveEvent });
            var before = count;
            _ = input.ProcessInput(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.PreviewMouseMoveEvent });
            _ = input.ProcessInput(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.PreviewMouseMoveEvent });
            if (ScreenUnits.CursorPosition() == pointer) Assert.Equal(before, count);

            monitor.Dispose();
            var after = count;
            _ = input.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.F13) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            _ = input.ProcessInput(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120) { RoutedEvent = Mouse.PreviewMouseWheelEvent });
            Assert.Equal(after, count);
        }
        finally
        {
            window.Close();
        }
    });
}
