using System.Windows;
using Vault.App.Platform;
using Vault.App.Tests.Support;

namespace Vault.App.Tests;

public sealed class PlatformGeometryTests
{
    [Fact]
    public void RectanglesUseExclusiveRightAndBottomEdges()
    {
        var rect = new PixelRect(10, 20, 30, 40);
        Assert.Equal(40, rect.Right);
        Assert.Equal(60, rect.Bottom);
        Assert.Equal(new PixelSize(30, 40), rect.Size);
        Assert.Equal(1200, rect.Area);
        Assert.Equal(rect, PixelRect.FromEdges(10, 20, 40, 60));
        Assert.True(rect.Contains(new PixelPoint(10, 20)));
        Assert.True(rect.Contains(new PixelPoint(39, 59)));
        Assert.False(rect.Contains(new PixelPoint(40, 59)));
        Assert.False(rect.Contains(new PixelPoint(39, 60)));
        Assert.False(rect.IsEmpty);
        Assert.True(new PixelRect(0, 0, 0, 5).IsEmpty);
        Assert.True(new PixelRect(0, 0, 5, -1).IsEmpty);
        Assert.Equal(0, new PixelRect(0, 0, -5, 5).Area);
        // Larger than 32 bits of pixels.
        Assert.Equal(100_000L * 100_000L, new PixelRect(0, 0, 100_000, 100_000).Area);
    }

    [Fact]
    public void IntersectionIsEmptyWhenRectanglesOnlyTouch()
    {
        var a = new PixelRect(0, 0, 100, 100);
        Assert.Equal(new PixelRect(50, 50, 50, 50), a.Intersect(new PixelRect(50, 50, 100, 100)));
        Assert.Equal(default, new PixelRect(-10, 10, 10, 20).Intersect(a));
        Assert.True(a.Intersect(new PixelRect(100, 0, 50, 50)).IsEmpty);
        Assert.True(a.Intersect(new PixelRect(0, -50, 50, 50)).IsEmpty);
        Assert.Equal(new PixelRect(-1200, 0, 1000, 876), new PixelRect(-1200, 0, 1000, 900).Intersect(new PixelRect(-1440, 0, 1440, 876)));
    }

    [Fact]
    public void MovedInsideMovesAsLittleAsNeeded()
    {
        var bounds = new PixelRect(-100, 50, 400, 300);
        Assert.Equal(new PixelRect(0, 100, 50, 50), new PixelRect(0, 100, 50, 50).MovedInside(bounds));
        Assert.Equal(new PixelRect(250, 300, 50, 50), new PixelRect(900, 900, 50, 50).MovedInside(bounds));
        Assert.Equal(new PixelRect(-100, 50, 50, 50), new PixelRect(-900, -900, 50, 50).MovedInside(bounds));
        // Too large: the top-left corner stays inside.
        Assert.Equal(new PixelRect(-100, 50, 1000, 1000), new PixelRect(0, 0, 1000, 1000).MovedInside(bounds));
    }

    [Theory]
    [InlineData(8, 1.0, 8)]
    [InlineData(8, 1.25, 10)]
    [InlineData(8, 1.5, 12)]
    [InlineData(8, 1.75, 14)]
    [InlineData(8, 2.0, 16)]
    [InlineData(8, 2.25, 18)]
    [InlineData(8, 3.5, 28)]
    [InlineData(12, 1.25, 15)]
    [InlineData(0.5, 1.0, 1)]
    [InlineData(2.5, 1.0, 3)]
    [InlineData(-8, 1.25, -10)]
    [InlineData(-2.5, 1.0, -3)]
    [InlineData(0, 2.0, 0)]
    public void UnitsBecomePixelsRoundedAwayFromZero(double units, double scale, int pixels) =>
        Assert.Equal(pixels, ScreenUnits.ToPixels(units, scale));

    [Fact]
    public void SizesBecomePixelsThatHoldTheWholeContent()
    {
        Assert.Equal(150, ScreenUnits.ToPixelsCeiling(100, 1.5));
        Assert.Equal(101, ScreenUnits.ToPixelsCeiling(100.2, 1));
        Assert.Equal(126, ScreenUnits.ToPixelsCeiling(100.1, 1.25));
        // What floating point adds to a whole number is not a pixel.
        Assert.Equal(100, ScreenUnits.ToPixelsCeiling(100.0000001, 1));
        Assert.Equal(new PixelSize(450, 601), ScreenUnits.ToPixels(new Size(360, 480.5), 1.25));
        Assert.Equal(100, ScreenUnits.ToUnits(150, 1.5));
        Assert.Equal(new Size(240, 320), ScreenUnits.ToUnits(new PixelSize(360, 480), 1.5));
        Assert.Equal(new Rect(-800, 40, 240, 320), ScreenUnits.ToUnits(new PixelRect(-1200, 60, 360, 480), 1.5));
        Assert.Equal(new Rect(10, 10, 0, 0), ScreenUnits.ToUnits(new PixelRect(10, 10, -4, -4), 1));
    }

    [Fact]
    public void TheMonitorSharingTheMostAreaWinsAndTheLaterOneOnATie()
    {
        var left = new DisplayInfo(1, new PixelRect(-1440, 0, 1440, 900), new PixelRect(-1440, 0, 1440, 876), 1, false);
        var main = new DisplayInfo(2, new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040), 1.25, true);
        var right = new DisplayInfo(3, new PixelRect(1920, -200, 2560, 1440), new PixelRect(1920, -200, 2560, 1400), 1.5, false);
        DisplayInfo[] all = [left, main, right];

        Assert.Same(left, Displays.LargestIntersection(all, new PixelRect(-1200, 0, 1000, 900)));
        Assert.Same(main, Displays.LargestIntersection(all, new PixelRect(-100, 0, 1000, 900)));
        Assert.Same(right, Displays.LargestIntersection(all, new PixelRect(1500, 100, 1000, 500)));
        // Exactly half on each: Swift's max(by:) keeps the later element.
        Assert.Same(main, Displays.LargestIntersection(all, new PixelRect(-200, 100, 400, 400)));
        Assert.Same(right, Displays.LargestIntersection(all, new PixelRect(1720, 100, 400, 400)));
        // On none of them: still an answer, the last one, as in Swift.
        Assert.Same(right, Displays.LargestIntersection(all, new PixelRect(9000, 9000, 10, 10)));
        Assert.Null(Displays.LargestIntersection([], new PixelRect(0, 0, 10, 10)));
    }

    [Fact]
    public void TheRealMonitorsAreDescribedConsistently()
    {
        var all = Displays.All();
        Assert.NotEmpty(all);
        Assert.Single(all, display => display.IsPrimary);
        var primary = Displays.Primary();
        Assert.True(primary.IsPrimary);
        // Windows puts the origin of the screen coordinates at the primary monitor's top-left corner.
        Assert.Equal(0, primary.Bounds.Left);
        Assert.Equal(0, primary.Bounds.Top);
        foreach (var display in all)
        {
            Assert.NotEqual(0, display.Handle);
            Assert.False(display.Bounds.IsEmpty);
            Assert.Equal(display.WorkArea, display.WorkArea.Intersect(display.Bounds));
            Assert.InRange(display.Scale, 1.0, 5.0);
            // Scalings are steps of 96 dots per inch.
            Assert.Equal(Math.Round(display.Scale * 96), display.Scale * 96, 6);
            var centre = new PixelPoint(display.Bounds.Left + display.Bounds.Width / 2, display.Bounds.Top + display.Bounds.Height / 2);
            Assert.Equal(display.Handle, Displays.ForPoint(centre).Handle);
            Assert.Equal(display.Handle, Displays.ForRect(display.WorkArea).Handle);
        }
        // Off every screen: the nearest monitor, never nothing.
        Assert.Contains(all, display => display.Handle == Displays.ForPoint(new PixelPoint(-30000, -30000)).Handle);
        Assert.Contains(all, display => display.Handle == Displays.ForRect(new PixelRect(30000, 30000, 10, 10)).Handle);
        var cursor = ScreenUnits.CursorPosition();
        Assert.InRange(cursor.X, -100000, 100000);
    }
}

[Collection(WpfCollection.Name)]
public sealed class PlatformWindowGeometryTests
{
    [Fact]
    public void AWindowIsMeasuredAndMovedInPixels() => StaTest.Run(() =>
    {
        var window = new Window { Width = 300, Height = 200 };
        Assert.Null(ScreenUnits.BoundsOf(window));
        Assert.False(ScreenUnits.Move(window, new PixelPoint(0, 0)));
        window.Close();

        var shown = PlatformTestWindow.Show(width: 300, height: 200);
        try
        {
            var handle = PlatformTestWindow.HandleOf(shown);
            var scale = ScreenUnits.ScaleOf(handle);
            Assert.Equal(scale, ScreenUnits.ScaleOf(shown));
            Assert.Equal(Displays.ForWindow(handle).Handle, Displays.ForWindow(shown).Handle);
            Assert.Equal(Displays.ForWindow(shown).Scale, scale);

            var before = ScreenUnits.BoundsOf(shown)!.Value;
            Assert.Equal(ScreenUnits.ToPixelsCeiling(300, scale), before.Width);
            Assert.Equal(ScreenUnits.ToPixelsCeiling(200, scale), before.Height);

            Assert.True(ScreenUnits.Move(shown, new PixelPoint(-20000, -21000)));
            var after = ScreenUnits.BoundsOf(shown)!.Value;
            Assert.Equal(new PixelRect(-20000, -21000, before.Width, before.Height), after);
            // WPF follows.
            PlatformWait.Until(() => Math.Abs(shown.Left - (-20000 / scale)) < 1 && Math.Abs(shown.Top - (-21000 / scale)) < 1, "WPF to learn the new position");
        }
        finally
        {
            shown.Close();
        }
    });
}

public sealed class PlatformTrayPlacementTests
{
    private static readonly PixelRect Monitor = new(0, 0, 1920, 1080);
    private static readonly PixelSize Popup = new(360, 480);

    [Fact]
    public void TaskbarAtTheBottom()
    {
        var work = new PixelRect(0, 0, 1920, 1040);
        var icon = new PixelRect(1700, 1048, 24, 24);
        Assert.Equal(TaskbarEdge.Bottom, TrayPlacement.EdgeOf(Monitor, work, icon));
        // Centred on the icon (1712), 8 above the taskbar.
        Assert.Equal(new PixelRect(1532, 552, 360, 480), TrayPlacement.Place(Popup, icon, Monitor, work, 1));
        // An icon near the corner: the popup stops 8 from the screen edge.
        Assert.Equal(new PixelRect(1552, 552, 360, 480), TrayPlacement.Place(Popup, new PixelRect(1890, 1048, 24, 24), Monitor, work, 1));
        // A centred taskbar (Windows 11) with the icon at the far left.
        Assert.Equal(new PixelRect(8, 552, 360, 480), TrayPlacement.Place(Popup, new PixelRect(20, 1048, 24, 24), Monitor, work, 1));
    }

    [Fact]
    public void TaskbarAtTheTop()
    {
        var work = new PixelRect(0, 40, 1920, 1040);
        var icon = new PixelRect(1700, 8, 24, 24);
        Assert.Equal(TaskbarEdge.Top, TrayPlacement.EdgeOf(Monitor, work, icon));
        Assert.Equal(new PixelRect(1532, 48, 360, 480), TrayPlacement.Place(Popup, icon, Monitor, work, 1));
    }

    [Fact]
    public void TaskbarAtTheLeft()
    {
        var work = new PixelRect(48, 0, 1872, 1080);
        var icon = new PixelRect(12, 1000, 24, 24);
        Assert.Equal(TaskbarEdge.Left, TrayPlacement.EdgeOf(Monitor, work, icon));
        // Beside the taskbar, as close to the icon's height as the screen allows.
        Assert.Equal(new PixelRect(56, 592, 360, 480), TrayPlacement.Place(Popup, icon, Monitor, work, 1));
        Assert.Equal(new PixelRect(56, 172, 360, 480), TrayPlacement.Place(Popup, new PixelRect(12, 400, 24, 24), Monitor, work, 1));
    }

    [Fact]
    public void TaskbarAtTheRight()
    {
        var work = new PixelRect(0, 0, 1872, 1080);
        var icon = new PixelRect(1884, 1000, 24, 24);
        Assert.Equal(TaskbarEdge.Right, TrayPlacement.EdgeOf(Monitor, work, icon));
        Assert.Equal(new PixelRect(1504, 592, 360, 480), TrayPlacement.Place(Popup, icon, Monitor, work, 1));
        Assert.Equal(new PixelRect(1504, 8, 360, 480), TrayPlacement.Place(Popup, new PixelRect(1884, 10, 24, 24), Monitor, work, 1));
    }

    [Fact]
    public void ATaskbarThatHidesItselfReservesNoRoom()
    {
        // The work area is the whole monitor; the edge nearest to the icon is taken.
        Assert.Equal(TaskbarEdge.Bottom, TrayPlacement.EdgeOf(Monitor, Monitor, new PixelRect(1700, 1048, 24, 24)));
        Assert.Equal(new PixelRect(1532, 560, 360, 480), TrayPlacement.Place(Popup, new PixelRect(1700, 1048, 24, 24), Monitor, Monitor, 1));
        Assert.Equal(TaskbarEdge.Top, TrayPlacement.EdgeOf(Monitor, Monitor, new PixelRect(1700, 8, 24, 24)));
        Assert.Equal(new PixelRect(1532, 40, 360, 480), TrayPlacement.Place(Popup, new PixelRect(1700, 8, 24, 24), Monitor, Monitor, 1));
        Assert.Equal(TaskbarEdge.Left, TrayPlacement.EdgeOf(Monitor, Monitor, new PixelRect(8, 500, 24, 24)));
        Assert.Equal(new PixelRect(40, 272, 360, 480), TrayPlacement.Place(Popup, new PixelRect(8, 500, 24, 24), Monitor, Monitor, 1));
        Assert.Equal(TaskbarEdge.Right, TrayPlacement.EdgeOf(Monitor, Monitor, new PixelRect(1888, 500, 24, 24)));
        Assert.Equal(new PixelRect(1520, 272, 360, 480), TrayPlacement.Place(Popup, new PixelRect(1888, 500, 24, 24), Monitor, Monitor, 1));
    }

    [Fact]
    public void AnIconInTheOverflowPanelFloatsAboveTheTaskbar()
    {
        var work = new PixelRect(0, 0, 1920, 1040);
        var icon = new PixelRect(1750, 980, 24, 24);
        // Inside the work area: the taskbar is where the reserved strip is.
        Assert.Equal(TaskbarEdge.Bottom, TrayPlacement.EdgeOf(Monitor, work, icon));
        // Above the icon rather than over it.
        Assert.Equal(new PixelRect(1552, 492, 360, 480), TrayPlacement.Place(Popup, icon, Monitor, work, 1));
        // The same with the taskbar on the left: beside the icon.
        var leftWork = new PixelRect(48, 0, 1872, 1080);
        var leftIcon = new PixelRect(70, 900, 24, 24);
        Assert.Equal(TaskbarEdge.Left, TrayPlacement.EdgeOf(Monitor, leftWork, leftIcon));
        Assert.Equal(new PixelRect(102, 592, 360, 480), TrayPlacement.Place(Popup, leftIcon, Monitor, leftWork, 1));
    }

    [Theory]
    [InlineData(1.0, 8)]
    [InlineData(1.25, 10)]
    [InlineData(1.5, 12)]
    [InlineData(1.75, 14)]
    [InlineData(2.0, 16)]
    [InlineData(2.5, 20)]
    [InlineData(3.0, 24)]
    public void TheGapGrowsWithTheScaling(double scale, int gap)
    {
        // A monitor of 2560 x 1440 pixels at every scaling; everything given in pixels as Windows reports it.
        var monitor = new PixelRect(0, 0, 2560, 1440);
        var bar = ScreenUnits.ToPixels(40, scale);
        var work = new PixelRect(0, 0, 2560, 1440 - bar);
        var iconSize = ScreenUnits.ToPixels(24, scale);
        var icon = new PixelRect(1200, work.Bottom + (bar - iconSize) / 2, iconSize, iconSize);
        var popup = ScreenUnits.ToPixels(new Size(360, 300), scale);

        var placed = TrayPlacement.Place(popup, icon, monitor, work, scale);

        Assert.Equal(popup, placed.Size);
        Assert.Equal(work.Bottom - gap, placed.Bottom);
        Assert.Equal(icon.Left + icon.Width / 2 - popup.Width / 2, placed.Left);
    }

    [Fact]
    public void OnASecondMonitorLeftOfAndAboveThePrimaryOne()
    {
        var monitor = new PixelRect(-1920, -200, 1920, 1080);
        var work = new PixelRect(-1920, -200, 1920, 1040);
        var icon = new PixelRect(-300, 848, 24, 24);
        Assert.Equal(TaskbarEdge.Bottom, TrayPlacement.EdgeOf(monitor, work, icon));
        Assert.Equal(new PixelRect(-468, 352, 360, 480), TrayPlacement.Place(Popup, icon, monitor, work, 1));
        // Near that monitor's right edge, which is x = 0: the popup stays on that monitor.
        Assert.Equal(new PixelRect(-368, 352, 360, 480), TrayPlacement.Place(Popup, new PixelRect(-30, 848, 24, 24), monitor, work, 1));
    }

    [Fact]
    public void APopupLargerThanTheScreenKeepsItsTopLeftCornerVisible()
    {
        var work = new PixelRect(0, 0, 1920, 1040);
        Assert.Equal(new PixelRect(0, 0, 3000, 2000), TrayPlacement.Place(new PixelSize(3000, 2000), new PixelRect(1700, 1048, 24, 24), Monitor, work, 1));
        var shifted = new PixelRect(100, 50, 1820, 990);
        var monitor = new PixelRect(100, 50, 1820, 1030);
        Assert.Equal(new PixelRect(100, 50, 3000, 2000), TrayPlacement.Place(new PixelSize(3000, 2000), new PixelRect(1700, 1048, 24, 24), monitor, shifted, 1));
    }

    [Fact]
    public void WhereverTheTaskbarAndTheIconAreThePopupIsInsideTheWorkAreaAndOffTheIcon()
    {
        var random = new Random(20261217);
        double[] scales = [1, 1.25, 1.5, 1.75, 2, 2.5, 3];
        for (var round = 0; round < 4000; round++)
        {
            var scale = scales[random.Next(scales.Length)];
            var monitor = new PixelRect(random.Next(-4000, 4000), random.Next(-3000, 3000), random.Next(1280, 3841), random.Next(720, 2161));
            var bar = ScreenUnits.ToPixels(random.Next(30, 73), scale);
            var edge = (TaskbarEdge)random.Next(4);
            var work = edge switch
            {
                TaskbarEdge.Bottom => new PixelRect(monitor.Left, monitor.Top, monitor.Width, monitor.Height - bar),
                TaskbarEdge.Top => new PixelRect(monitor.Left, monitor.Top + bar, monitor.Width, monitor.Height - bar),
                TaskbarEdge.Left => new PixelRect(monitor.Left + bar, monitor.Top, monitor.Width - bar, monitor.Height),
                _ => new PixelRect(monitor.Left, monitor.Top, monitor.Width - bar, monitor.Height),
            };
            var iconSize = Math.Min(bar, ScreenUnits.ToPixels(24, scale));
            // Anywhere along the taskbar.
            var along = random.NextDouble();
            var icon = edge switch
            {
                TaskbarEdge.Bottom => new PixelRect(monitor.Left + (int)(along * (monitor.Width - iconSize)), work.Bottom + (bar - iconSize) / 2, iconSize, iconSize),
                TaskbarEdge.Top => new PixelRect(monitor.Left + (int)(along * (monitor.Width - iconSize)), monitor.Top + (bar - iconSize) / 2, iconSize, iconSize),
                TaskbarEdge.Left => new PixelRect(monitor.Left + (bar - iconSize) / 2, monitor.Top + (int)(along * (monitor.Height - iconSize)), iconSize, iconSize),
                _ => new PixelRect(work.Right + (bar - iconSize) / 2, monitor.Top + (int)(along * (monitor.Height - iconSize)), iconSize, iconSize),
            };
            var popup = new PixelSize(ScreenUnits.ToPixels(random.Next(200, 421), scale), ScreenUnits.ToPixels(random.Next(120, 601), scale));
            var gap = ScreenUnits.ToPixels(TrayPlacement.Margin, scale);
            var what = $"round {round}: monitor {monitor}, work {work}, icon {icon}, popup {popup}, scale {scale}";

            Assert.True(edge == TrayPlacement.EdgeOf(monitor, work, icon), what);
            var placed = TrayPlacement.Place(popup, icon, monitor, work, scale);

            Assert.True(placed.Size == popup, what);
            if (popup.Width + 2 * gap > work.Width || popup.Height + 2 * gap > work.Height) continue;
            Assert.True(placed.Intersect(icon).IsEmpty, what);
            Assert.True(placed.Intersect(work) == placed, what);
            // The gap to the taskbar is exact, the distance to the other edges at least the gap.
            var toTaskbar = edge switch
            {
                TaskbarEdge.Bottom => work.Bottom - placed.Bottom,
                TaskbarEdge.Top => placed.Top - work.Top,
                TaskbarEdge.Left => placed.Left - work.Left,
                _ => work.Right - placed.Right,
            };
            Assert.True(toTaskbar == gap, what);
            if (edge is TaskbarEdge.Bottom or TaskbarEdge.Top)
            {
                Assert.True(placed.Left - work.Left >= gap && work.Right - placed.Right >= gap, what);
            }
            else
            {
                Assert.True(placed.Top - work.Top >= gap && work.Bottom - placed.Bottom >= gap, what);
            }
        }
    }

    [Fact]
    public void TheGlyphColourFollowsTheTaskbar()
    {
        Assert.Equal("Tray.ico", TrayPlacement.IconFileFor(null));
        Assert.Equal("TrayDark.ico", TrayPlacement.IconFileFor(0));
        Assert.Equal("TrayLight.ico", TrayPlacement.IconFileFor(1));
    }
}

public sealed class PlatformOverlayPlacementTests
{
    private static ExternalWindow Window(PixelRect bounds, string className = "Chrome_WidgetWin_1", double scale = 1, bool visible = true,
        bool minimized = false, bool cloaked = false, bool enabled = true, bool topmost = false, bool tool = false, bool nonActivating = false) =>
        new((nint)(1000 + bounds.Left + bounds.Width), 42, 43, bounds, scale, visible, minimized, cloaked, enabled, topmost, tool, nonActivating, className, 0);

    // Swift: testReceiptStaysInsideBrowserAndVisibleDisplayOnMultipleScreens, with y growing downwards.
    [Fact]
    public void ReceiptStaysInsideBrowserAndVisibleDisplayOnMultipleScreens()
    {
        var display = new PixelRect(-1440, 0, 1440, 876);
        var browser = new PixelRect(-1200, 0, 1000, 900);
        var frame = OverlayPlacement.BottomRight(browser, display, new PixelSize(360, 300), 1);
        Assert.NotNull(frame);
        Assert.Equal(frame.Value, frame.Value.Intersect(display));
        Assert.Equal(frame.Value, frame.Value.Intersect(browser));
        Assert.Equal(browser.Right - 12, frame.Value.Right);
        Assert.Equal(display.Bottom - 12, frame.Value.Bottom);
        Assert.Equal(new PixelSize(360, 300), frame.Value.Size);
        Assert.Null(OverlayPlacement.BottomRight(new PixelRect(2000, 0, 800, 600), display, frame.Value.Size, 1));
    }

    [Fact]
    public void TheOverlayShrinksToASmallVisiblePartAndHidesWhenNothingIsLeft()
    {
        var work = new PixelRect(0, 0, 1920, 1040);
        // Swift: min(size, max(1, area - 24)).
        Assert.Equal(new PixelRect(12, 12, 276, 176), OverlayPlacement.BottomRight(new PixelRect(0, 0, 300, 200), work, new PixelSize(360, 300), 1));
        // Only a strip of the window is on the screen.
        Assert.Equal(new PixelRect(1832, 728, 76, 300), OverlayPlacement.BottomRight(new PixelRect(1820, 100, 800, 2000), work, new PixelSize(360, 300), 1));
        // Swift: guard area.width > 24, area.height > 24.
        Assert.Null(OverlayPlacement.BottomRight(new PixelRect(1896, 100, 800, 600), work, new PixelSize(360, 300), 1));
        Assert.NotNull(OverlayPlacement.BottomRight(new PixelRect(1895, 100, 800, 600), work, new PixelSize(360, 300), 1));
        Assert.Null(OverlayPlacement.BottomRight(new PixelRect(100, 1016, 800, 600), work, new PixelSize(360, 300), 1));
        // The margin is 12 units: 24 pixels at 200 %.
        Assert.Equal(new PixelRect(1000 - 720 - 24, 800 - 600 - 24, 720, 600), OverlayPlacement.BottomRight(new PixelRect(0, 0, 1000, 800), new PixelRect(0, 0, 3840, 2100), new PixelSize(720, 600), 2));
        Assert.Null(OverlayPlacement.BottomRight(new PixelRect(0, 0, 48, 800), new PixelRect(0, 0, 3840, 2100), new PixelSize(720, 600), 2));
    }

    // Swift: testReceiptHidesWhileAFileDialogIsTheFrontBrowserWindow. On Windows the file dialog is known by
    // its window class, and by the window it belongs to being disabled.
    [Fact]
    public void ReceiptHidesWhileAFileDialogIsTheFrontBrowserWindow()
    {
        var browser = Window(new PixelRect(0, 33, 1470, 851));
        var dialog = Window(new PixelRect(295, 234, 880, 448), className: "#32770");
        Assert.Null(ExternalWindows.HostWindow([dialog, browser with { IsEnabled = false }]));
        Assert.Null(ExternalWindows.HostWindow([dialog, browser]));
        // Once the dialog closes the browser window hosts the receipt again.
        Assert.Same(browser, ExternalWindows.HostWindow([browser]));
        // A popup window is a real browser window, also when it sits centred over a full-width window.
        var popup = Window(new PixelRect(485, 208, 500, 500));
        Assert.Same(popup, ExternalWindows.HostWindow([popup, browser]));
        Assert.Null(ExternalWindows.HostWindow([]));
    }

    [Fact]
    public void OnlyARealWindowInFrontCanHostTheOverlay()
    {
        var browser = Window(new PixelRect(0, 33, 1470, 851));
        // A small dialog of the browser (too small to count) has disabled the browser window.
        var small = Window(new PixelRect(500, 300, 300, 200), className: "#32770");
        Assert.Null(ExternalWindows.HostWindow([small, browser with { IsEnabled = false }]));
        // Tooltips, menus, always-on-top helpers, hidden and minimised windows in front are passed over.
        ExternalWindow[] passedOver =
        [
            Window(new PixelRect(10, 10, 800, 600), tool: true),
            Window(new PixelRect(11, 10, 800, 600), topmost: true),
            Window(new PixelRect(12, 10, 800, 600), nonActivating: true),
            Window(new PixelRect(13, 10, 800, 600), visible: false),
            Window(new PixelRect(14, 10, 800, 600), minimized: true),
            Window(new PixelRect(15, 10, 800, 600), cloaked: true),
            Window(new PixelRect(16, 10, 359, 600)),
            Window(new PixelRect(17, 10, 800, 239)),
        ];
        Assert.Same(browser, ExternalWindows.HostWindow([.. passedOver, browser]));
        Assert.Null(ExternalWindows.HostWindow(passedOver));
        // The least size is 360 by 240 units: more pixels on a scaled monitor.
        var exact = Window(new PixelRect(0, 0, 360, 240));
        Assert.Same(exact, ExternalWindows.HostWindow([exact]));
        Assert.Null(ExternalWindows.HostWindow([Window(new PixelRect(0, 0, 500, 350), scale: 1.5)]));
        var scaled = Window(new PixelRect(0, 0, 540, 360), scale: 1.5);
        Assert.Same(scaled, ExternalWindows.HostWindow([scaled]));
        Assert.True(exact.IsOnScreen && exact.IsNormalLevel && !exact.IsDialog);
    }
}
