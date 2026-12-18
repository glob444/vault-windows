using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Vault.App.Platform;
using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;
using Xunit;

namespace Vault.App.Tests.Views;

/// <summary>AppWindows: size, resizing and position of the main, Settings and Confirmations windows.</summary>
[Collection(WpfCollection.Name)]
public sealed class AppWindowsTests
{
    private const double Wide = 992;
    private const double Narrow = 300;
    private const double High = 598;

    private static readonly Size Expanded = new(Wide, High);

    /// <summary>A monitor of the test: 1920 x 1080 with a taskbar of 40 at the bottom, at the origin.</summary>
    private static DisplayInfo Monitor(int left = 0, int top = 0, int width = 1920, int height = 1080, double scale = 1, int taskbar = 40) =>
        new(1, new PixelRect(left, top, width, height), new PixelRect(left, top, width, height - taskbar), scale, left == 0 && top == 0);

    /// <summary>A place no real monitor shows, large enough for every window of a test: the windows never appear on the PC's screen.</summary>
    private static readonly PixelRect Nowhere = new(-30_000, -30_000, 20_000, 20_000);

    private sealed class Bench : IDisposable
    {
        public Bench(VaultModel model, bool offersNowhereAsMonitor = true)
        {
            Windows = new AppWindows(model, () => Quits++)
            {
                Defaults = Defaults,
                DisplaysNow = () => offersNowhereAsMonitor && Scale is { } scale ? [new DisplayInfo(1, Nowhere, Nowhere, scale, false)] : [],
                Configure = window =>
                {
                    StartupLocations.Add(window.WindowStartupLocation);
                    // Off the screen and never activated: a test must not take the keyboard from the person at the PC.
                    if (window.WindowStartupLocation != WindowStartupLocation.Manual)
                    {
                        window.WindowStartupLocation = WindowStartupLocation.Manual;
                        window.Left = -20_000;
                        window.Top = -20_000;
                    }
                    window.ShowInTaskbar = false;
                    window.ShowActivated = false;
                    window.SourceInitialized += (_, _) =>
                    {
                        var handle = new WindowInteropHelper(window).Handle;
                        _ = AppNative.SetWindowLongPtr(handle, AppNative.GwlExStyle, (nint)(AppNative.WindowExStyle(handle) | AppNative.WsExNoActivate));
                    };
                },
                BringToFront = window =>
                {
                    if (!window.IsVisible) window.Show();
                    Raised.Add(window);
                    return true;
                },
            };
        }

        public AppWindows Windows { get; }

        public UserDefaults Defaults { get; } = new();

        public List<WindowStartupLocation> StartupLocations { get; } = [];

        public List<Window> Raised { get; } = [];

        public int Quits { get; private set; }

        /// <summary>The scaling of the place the test windows are at, known once one was shown.</summary>
        public double? Scale { get; set; }

        public Window Open(string id, Guid? value = null)
        {
            Windows.OpenWindow(id, value);
            AppTest.Drain();
            var window = Windows.Find(id, value) ?? throw new InvalidOperationException($"No window '{id}' was opened.");
            Scale ??= ScreenUnits.ScaleOf(new WindowInteropHelper(window).Handle);
            return window;
        }

        public void Dispose()
        {
            foreach (var window in Application.Current.Windows.OfType<VaultWindow>().ToList())
            {
                if (ReferenceEquals(VaultScope.GetWindows(window), Windows)) window.Close();
            }
            AppTest.Drain();
        }
    }

    private static FrameworkElement Content(Window window) => (FrameworkElement)window.Content;

    private static void AssertContent(Window window, double width, double height)
    {
        AppTest.Drain();
        // A frame is a whole number of pixels: up to one unit off on a scaled display.
        Assert.InRange(Content(window).ActualWidth, width - 1, width + 1);
        Assert.InRange(Content(window).ActualHeight, height - 1, height + 1);
    }

    // MARK: The main window

    [Fact]
    public void TheMainWindowOpensAtTheSizeOfItsPanes() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        using var bench = new Bench(vault.Model);
        var main = bench.Open(WindowID.Main);
        Assert.IsType<MainWindowView>(main.Content);
        Assert.Equal("Vault", main.Title);
        // First start: the middle of the primary monitor.
        Assert.Equal([WindowStartupLocation.CenterScreen], bench.StartupLocations);
        Assert.Null(bench.Defaults.String(AppWindows.MainFrameKey));

        // The content is exactly the panes and the toolbar; the window is that plus its frame.
        AssertContent(main, Wide, High);
        var chrome = AppWindows.ChromeOf(main)!.Value;
        Assert.True(chrome.Width > 0 && chrome.Height > 20, $"a framed window has borders and a title bar, got {chrome}");
        Assert.Equal(Wide + chrome.Width, main.ActualWidth, 1.0);
        Assert.Equal(High + chrome.Height, main.ActualHeight, 1.0);

        // From then on the window keeps its size and the content follows it.
        Assert.Equal(SizeToContent.Manual, main.SizeToContent);
        Assert.Equal(ResizeMode.CanResize, main.ResizeMode);
        Assert.True(double.IsNaN(Content(main).Width));
        Assert.True(double.IsNaN(Content(main).Height));
        Assert.Same(main, vault.Model.MainWindow);

        // The limits of the expanded window: no narrower or lower than the panes, as wide and high as wanted.
        Assert.Equal(Wide + chrome.Width, main.MinWidth, 0.01);
        Assert.Equal(High + chrome.Height, main.MinHeight, 0.01);
        Assert.Equal(double.PositiveInfinity, main.MaxWidth);
        Assert.Equal(double.PositiveInfinity, main.MaxHeight);
        main.Width += 200;
        main.Height += 100;
        AssertContent(main, Wide + 200, High + 100);
        main.Width = 400;
        main.Height = 200;
        AssertContent(main, Wide, High);
    });

    [Fact]
    public void TheCompactMainWindowIsTheListWide() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        vault.Model.ShowDetails = false;
        using var bench = new Bench(vault.Model);
        var main = bench.Open(WindowID.Main);
        AssertContent(main, Narrow, High);
        var chrome = AppWindows.ChromeOf(main)!.Value;
        Assert.Equal(Narrow + chrome.Width, main.MinWidth, 0.01);
        Assert.Equal(Narrow + chrome.Width, main.MaxWidth, 0.01);
        Assert.Equal(High + chrome.Height, main.MinHeight, 0.01);
        Assert.Equal(double.PositiveInfinity, main.MaxHeight);
        // Only taller.
        main.Width += 300;
        main.Height += 120;
        AssertContent(main, Narrow, High + 120);
    });

    [Fact]
    public void TheMainWindowComesBackWhereAndAsLargeAsItWasClosed() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        using var bench = new Bench(vault.Model);
        var main = bench.Open(WindowID.Main);
        // The user drags the window somewhere and makes it larger.
        Assert.True(ScreenUnits.Move(main, new PixelPoint(-19_000, -19_500)));
        main.Width += 130;
        main.Height += 70;
        AssertContent(main, Wide + 130, High + 70);
        var bounds = ScreenUnits.BoundsOf(main)!.Value;
        Assert.Equal((-19_000, -19_500), (bounds.Left, bounds.Top));
        var size = new Size(Content(main).ActualWidth, Content(main).ActualHeight);

        // Minimised on the way: the frame that counts is the one it had as an ordinary window.
        main.WindowState = WindowState.Minimized;
        AppTest.Drain();
        main.Close();
        AppTest.Drain();
        Assert.Null(bench.Windows.Find(WindowID.Main));
        var saved = AppWindows.SavedFrame.Parse(bench.Defaults.String(AppWindows.MainFrameKey));
        Assert.NotNull(saved);
        Assert.Equal((bounds.Left, bounds.Top), (saved.Value.Left, saved.Value.Top));
        Assert.Equal(size.Width, saved.Value.Width, 0.01);
        Assert.Equal(size.Height, saved.Value.Height, 0.01);

        // Opened again: the same place, the same size, not the middle of the screen.
        var again = bench.Open(WindowID.Main);
        Assert.NotSame(main, again);
        Assert.Equal(WindowStartupLocation.Manual, bench.StartupLocations[^1]);
        var restored = ScreenUnits.BoundsOf(again)!.Value;
        Assert.Equal((bounds.Left, bounds.Top), (restored.Left, restored.Top));
        AssertContent(again, size.Width, size.Height);
        Assert.InRange(restored.Width, bounds.Width - 1, bounds.Width + 1);
        Assert.InRange(restored.Height, bounds.Height - 1, bounds.Height + 1);
        Assert.Equal(SizeToContent.Manual, again.SizeToContent);
    });

    [Fact]
    public void ARememberedPlaceThatNoMonitorShowsIsNotUsed() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        // No monitor shows the place the test windows are at (the monitor the window was on is gone).
        using var bench = new Bench(vault.Model, offersNowhereAsMonitor: false);
        bench.Defaults.Set(new AppWindows.SavedFrame(-19_000, -19_500, 1300, 800).ToString(), AppWindows.MainFrameKey);
        var main = bench.Open(WindowID.Main);
        // As on a first start: the middle of the primary monitor, the size of the panes.
        Assert.Equal([WindowStartupLocation.CenterScreen], bench.StartupLocations);
        AssertContent(main, Wide, High);
    });

    [Fact]
    public void ARememberedExpandedWidthIsNotGivenToTheCompactWindow() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        vault.Model.ShowDetails = false;
        using var bench = new Bench(vault.Model);
        // Find the scaling first: the remembered frame is checked against the monitor of the test.
        bench.Open(WindowID.Confirmations, ShellFix.Alpha).Close();
        bench.Defaults.Set(new AppWindows.SavedFrame(-19_000, -19_500, 1300, 800).ToString(), AppWindows.MainFrameKey);
        var main = bench.Open(WindowID.Main);
        AssertContent(main, Narrow, 800);
        var bounds = ScreenUnits.BoundsOf(main)!.Value;
        Assert.Equal((-19_000, -19_500), (bounds.Left, bounds.Top));
    });

    [Fact]
    public void GarbageInThePreferencesIsNoFrame() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        using var bench = new Bench(vault.Model);
        bench.Defaults.Set("12,13,wide,high", AppWindows.MainFrameKey);
        var main = bench.Open(WindowID.Main);
        Assert.Equal([WindowStartupLocation.CenterScreen], bench.StartupLocations);
        AssertContent(main, Wide, High);
    });

    // MARK: Settings and Confirmations

    [Fact]
    public void SettingsAndConfirmationsFollowTheirContentAndCannotBeResized() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        using var bench = new Bench(vault.Model);
        bench.Windows.ContentFactory = (_, _) => new Border { Width = 420, Height = 260 };

        var settings = bench.Open(WindowID.Settings);
        Assert.Equal("Vault Settings", settings.Title);
        Assert.Equal(SizeToContent.WidthAndHeight, settings.SizeToContent);
        Assert.Equal(ResizeMode.CanMinimize, settings.ResizeMode);
        AssertContent(settings, 420, 260);
        var chrome = AppWindows.ChromeOf(settings)!.Value;
        Assert.Equal(420 + chrome.Width, settings.ActualWidth, 1.0);
        // Another page of the settings is larger: the window grows with it.
        Content(settings).Width = 560;
        Content(settings).Height = 340;
        AssertContent(settings, 560, 340);
        Assert.Equal(560 + chrome.Width, settings.ActualWidth, 1.0);
        Assert.Equal(340 + chrome.Height, settings.ActualHeight, 1.0);

        var confirmations = bench.Open(WindowID.Confirmations, ShellFix.Alpha);
        Assert.Equal("Confirmations", confirmations.Title);
        Assert.Equal(SizeToContent.WidthAndHeight, confirmations.SizeToContent);
        Assert.Equal(ResizeMode.CanMinimize, confirmations.ResizeMode);
        AssertContent(confirmations, 420, 260);

        // Both open in the middle of the primary monitor, and their place is not remembered.
        Assert.Equal([WindowStartupLocation.CenterScreen, WindowStartupLocation.CenterScreen], bench.StartupLocations);
        settings.Close();
        confirmations.Close();
        AppTest.Drain();
        Assert.Null(bench.Defaults.String(AppWindows.MainFrameKey));
        _ = bench.Open(WindowID.Settings);
        Assert.Equal(WindowStartupLocation.CenterScreen, bench.StartupLocations[^1]);
    });

    [Fact]
    public void ConfirmationsWindowsOfTwoAccountsDoNotOpenOnTopOfEachOther() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        using var bench = new Bench(vault.Model);
        bench.Windows.ContentFactory = (_, _) => new Border { Width = 420, Height = 260 };

        var first = bench.Open(WindowID.Confirmations, ShellFix.Alpha);
        var second = bench.Open(WindowID.Confirmations, ShellFix.Bravo);
        var third = bench.Open(WindowID.Confirmations, ShellFix.Charlie);
        var step = ScreenUnits.ToPixels(26, bench.Scale!.Value);
        var origin = ScreenUnits.BoundsOf(first)!.Value;
        Assert.Equal(new PixelPoint(origin.Left + step, origin.Top + step), Corner(second));
        Assert.Equal(new PixelPoint(origin.Left + 2 * step, origin.Top + 2 * step), Corner(third));
        Assert.Equal(origin.Size, ScreenUnits.BoundsOf(third)!.Value.Size);

        // A place that became free is used again; the same account's window is raised, not opened a second time.
        second.Close();
        AppTest.Drain();
        var again = bench.Open(WindowID.Confirmations, ShellFix.Bravo);
        Assert.Equal(new PixelPoint(origin.Left + step, origin.Top + step), Corner(again));
        Assert.Same(again, bench.Open(WindowID.Confirmations, ShellFix.Bravo));
        Assert.Equal(new PixelPoint(origin.Left + step, origin.Top + step), Corner(again));

        static PixelPoint Corner(Window window)
        {
            var bounds = ScreenUnits.BoundsOf(window)!.Value;
            return new PixelPoint(bounds.Left, bounds.Top);
        }
    });

    [Fact]
    public void ACascadedWindowStaysOnItsMonitor()
    {
        var work = new PixelRect(0, 0, 1920, 1040);
        var frame = new PixelRect(700, 270, 516, 499);
        // Free: where it is.
        Assert.Equal(new PixelPoint(700, 270), AppWindows.Cascaded(frame, [], work, 26));
        Assert.Equal(new PixelPoint(700, 270), AppWindows.Cascaded(frame, [new PixelPoint(726, 296)], work, 26));
        // Taken once, twice.
        Assert.Equal(new PixelPoint(726, 296), AppWindows.Cascaded(frame, [new PixelPoint(700, 270)], work, 26));
        Assert.Equal(new PixelPoint(752, 322), AppWindows.Cascaded(frame, [new PixelPoint(726, 296), new PixelPoint(700, 270)], work, 26));
        // No further than the work area allows: 270 + 499 + 10 * 26 = 1029 fits, one more step does not.
        var many = Enumerable.Range(0, 30).Select(index => new PixelPoint(700 + index * 26, 270 + index * 26)).ToList();
        Assert.Equal(new PixelPoint(700 + 10 * 26, 270 + 10 * 26), AppWindows.Cascaded(frame, many, work, 26));
        // A window that does not fit at all stays where it is, and a step of nothing moves nothing.
        Assert.Equal(new PixelPoint(700, 270), AppWindows.Cascaded(frame, [new PixelPoint(700, 270)], new PixelRect(0, 0, 1000, 700), 26));
        Assert.Equal(new PixelPoint(700, 270), AppWindows.Cascaded(frame, [new PixelPoint(700, 270)], work, 0));
    }

    [Fact]
    public void TheRealSettingsAndConfirmationsWindowsAreAsLargeAsTheirViews() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        using var bench = new Bench(vault.Model);

        var settings = bench.Open(WindowID.Settings);
        var settingsView = Assert.IsType<VaultSettingsView>(settings.Content);
        Assert.True(settingsView.ActualWidth > 300 && settingsView.ActualHeight > 200, $"Settings is {settingsView.ActualWidth} x {settingsView.ActualHeight}");
        var chrome = AppWindows.ChromeOf(settings)!.Value;
        Assert.Equal(settingsView.ActualWidth + chrome.Width, settings.ActualWidth, 1.0);
        Assert.Equal(settingsView.ActualHeight + chrome.Height, settings.ActualHeight, 1.0);
        _ = ViewHarness.SavePng(settingsView, ShellFix.Pictures, "window-settings");

        var confirmations = bench.Open(WindowID.Confirmations, ShellFix.Alpha);
        var confirmationsView = Assert.IsType<AccountConfirmationsWindow>(confirmations.Content);
        Assert.True(confirmationsView.ActualWidth > 300 && confirmationsView.ActualHeight > 200,
            $"Confirmations is {confirmationsView.ActualWidth} x {confirmationsView.ActualHeight}");
        Assert.Equal(confirmationsView.ActualWidth + chrome.Width, confirmations.ActualWidth, 1.0);
        Assert.Equal(confirmationsView.ActualHeight + chrome.Height, confirmations.ActualHeight, 1.0);
        _ = ViewHarness.SavePng(confirmationsView, ShellFix.Pictures, "window-confirmations");

        // A second account has a window of its own; asking for the first again raises it.
        var other = bench.Open(WindowID.Confirmations, ShellFix.Bravo);
        Assert.NotSame(confirmations, other);
        bench.Raised.Clear();
        Assert.Same(confirmations, bench.Open(WindowID.Confirmations, ShellFix.Alpha));
        Assert.Equal([confirmations], bench.Raised);
        // Settings is one window.
        Assert.Same(settings, bench.Open(WindowID.Settings));
    });

    // MARK: Activate and quit

    [Fact]
    public void ActivateRaisesTheNewestWindowAndQuitGoesToTheApp() => AppTest.Run(() =>
    {
        using var vault = ShellFix.Vault();
        using var bench = new Bench(vault.Model);
        bench.Windows.ContentFactory = (_, _) => new Border { Width = 200, Height = 120 };
        var main = bench.Open(WindowID.Main);
        var settings = bench.Open(WindowID.Settings);
        bench.Raised.Clear();
        bench.Windows.Activate();
        Assert.Equal([settings], bench.Raised);
        settings.Close();
        AppTest.Drain();
        bench.Raised.Clear();
        bench.Windows.Activate();
        Assert.Equal([main], bench.Raised);

        Assert.Equal(0, bench.Quits);
        bench.Windows.Quit();
        Assert.Equal(1, bench.Quits);
        // Quitting is the app's (the ordered shutdown): the windows are not closed here.
        Assert.True(main.IsVisible);
    });

    // MARK: Placement

    [Fact]
    public void AFrameOnItsMonitorIsUsedAsItIs() =>
        Assert.Equal(new AppWindows.SavedFrame(100, 80, 1200, 700),
            AppWindows.Placement(new AppWindows.SavedFrame(100, 80, 1200, 700), Expanded, widthIsFixed: false, [Monitor()]));

    [Fact]
    public void AFrameIsNeverSmallerThanThePanes()
    {
        Assert.Equal(new AppWindows.SavedFrame(100, 80, Wide, High),
            AppWindows.Placement(new AppWindows.SavedFrame(100, 80, 200, 100), Expanded, widthIsFixed: false, [Monitor()]));
        // The compact window is exactly the list wide, whatever was remembered, and as tall as it was.
        Assert.Equal(new AppWindows.SavedFrame(100, 80, Narrow, 700),
            AppWindows.Placement(new AppWindows.SavedFrame(100, 80, 1200, 700), new Size(Narrow, High), widthIsFixed: true, [Monitor()]));
        Assert.Equal(new AppWindows.SavedFrame(100, 80, Narrow, High),
            AppWindows.Placement(new AppWindows.SavedFrame(100, 80, 120, 300), new Size(Narrow, High), widthIsFixed: true, [Monitor()]));
    }

    [Fact]
    public void AFrameLargerThanTheMonitorIsCutToItsWorkArea() =>
        // 1920 x 1040 of work area: the content is that less the frame (16 x 40), and the window starts at the
        // edge (a window at the edge hangs over by its invisible border of 8).
        Assert.Equal(new AppWindows.SavedFrame(8, 8, 1904, 1000),
            AppWindows.Placement(new AppWindows.SavedFrame(100, 80, 5000, 5000), Expanded, widthIsFixed: false, [Monitor()]));

    [Fact]
    public void AFrameHangingOverTheEdgeIsMovedBackInside()
    {
        // Right and bottom: 1008 x 638 with the frame, so the corner goes to 1928 - 1008 and 1048 - 638.
        Assert.Equal(new AppWindows.SavedFrame(920, 410, Wide, High),
            AppWindows.Placement(new AppWindows.SavedFrame(1500, 900, Wide, High), Expanded, widthIsFixed: false, [Monitor()]));
        // Left and top: the title bar is never above the screen.
        Assert.Equal(new AppWindows.SavedFrame(-8, 0, Wide, High),
            AppWindows.Placement(new AppWindows.SavedFrame(-500, -50, Wide, High), Expanded, widthIsFixed: false, [Monitor()]));
    }

    [Fact]
    public void AFrameNoMonitorShowsIsDropped()
    {
        Assert.Null(AppWindows.Placement(new AppWindows.SavedFrame(5000, 5000, Wide, High), Expanded, widthIsFixed: false, [Monitor()]));
        Assert.Null(AppWindows.Placement(new AppWindows.SavedFrame(100, 80, Wide, High), Expanded, widthIsFixed: false, []));
        // Only under the taskbar: not on the work area.
        Assert.Null(AppWindows.Placement(new AppWindows.SavedFrame(100, 1045, Wide, High), Expanded, widthIsFixed: false, [Monitor()]));
    }

    [Fact]
    public void TheMonitorThatShowsMostOfTheFrameDecides()
    {
        // A second monitor to the right, 2560 x 1440 at 150 %. The frame starts on the first and lies mostly on the second.
        DisplayInfo[] monitors = [Monitor(), Monitor(left: 1920, width: 2560, height: 1440, scale: 1.5)];
        // There the window is 1512 x 957 pixels and may hang over the left edge by 12 pixels.
        Assert.Equal(new AppWindows.SavedFrame(1908, 100, Wide, High),
            AppWindows.Placement(new AppWindows.SavedFrame(1800, 100, Wide, High), Expanded, widthIsFixed: false, monitors));
        // Mostly on the first: it stays there and is moved back inside it.
        Assert.Equal(new AppWindows.SavedFrame(920, 100, Wide, High),
            AppWindows.Placement(new AppWindows.SavedFrame(1000, 100, Wide, High), Expanded, widthIsFixed: false, monitors));
        // A size is in units, so on the scaled monitor a large frame is cut to its work area in units.
        var cut = AppWindows.Placement(new AppWindows.SavedFrame(2000, 100, 3000, 2000), Expanded, widthIsFixed: false, monitors);
        Assert.NotNull(cut);
        Assert.Equal(2560 / 1.5 - 16, cut.Value.Width, 0.001);
        Assert.Equal(1400 / 1.5 - 40, cut.Value.Height, 0.001);
    }

    [Fact]
    public void ASavedFrameIsWrittenAndReadTheSameInEveryLanguage()
    {
        var frame = new AppWindows.SavedFrame(-1280, 37, 1122.5, 668.25);
        var culture = Thread.CurrentThread.CurrentCulture;
        try
        {
            // A comma as decimal separator must not end up in the text.
            Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            Assert.Equal("-1280,37,1122.5,668.25", frame.ToString());
            Assert.Equal(frame, AppWindows.SavedFrame.Parse(frame.ToString()));
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = culture;
        }
        Assert.Equal(new AppWindows.SavedFrame(0, 0, 992, 598), AppWindows.SavedFrame.Parse("0,0,992,598"));
        Assert.Null(AppWindows.SavedFrame.Parse(null));
        Assert.Null(AppWindows.SavedFrame.Parse(""));
        Assert.Null(AppWindows.SavedFrame.Parse("1,2,3"));
        Assert.Null(AppWindows.SavedFrame.Parse("1,2,3,4,5"));
        Assert.Null(AppWindows.SavedFrame.Parse("a,2,3,4"));
        Assert.Null(AppWindows.SavedFrame.Parse("1.5,2,3,4"));
        Assert.Null(AppWindows.SavedFrame.Parse("1,2,0,4"));
        Assert.Null(AppWindows.SavedFrame.Parse("1,2,3,-4"));
        Assert.Null(AppWindows.SavedFrame.Parse("1,2,NaN,4"));
        Assert.Null(AppWindows.SavedFrame.Parse("1,2,Infinity,4"));
    }

    [Fact]
    public void AWindowThatIsNotLaidOutHasNoMeasuredFrame() => AppTest.Run(() => Assert.Null(AppWindows.ChromeOf(new Window())));
}
