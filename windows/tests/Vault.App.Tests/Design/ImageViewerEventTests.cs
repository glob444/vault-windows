using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vault.App.Design;
using Vault.App.Tests.Support;

namespace Vault.App.Tests.Design;

/// <summary>
/// Port of Tests/VaultAppTests/ImageViewerEventTests.swift. The Swift tests post real mouse events to an
/// off-screen window; WPF cannot fake the pointer position of a routed mouse event, so the clicks and drags
/// go to the viewer's pointer methods (what its mouse handlers call) at viewport points, and the wheel test
/// raises a real MouseWheel event on the picture under the pointer so it travels up to the viewer.
/// </summary>
[Collection(WpfCollection.Name)]
public sealed class ImageViewerEventTests
{
    /// <summary>An 800 × 600 viewer in a borderless window far off screen, showing a 3000 × 2000 picture.</summary>
    private static void WithViewer(Action<ZoomingImageScrollView> test) => StaTest.Run(() =>
    {
        var viewer = new ZoomingImageScrollView();
        var window = new Window
        {
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            ShowActivated = false,
            Left = -20_000,
            Top = -20_000,
            Width = 800,
            Height = 600,
            Content = viewer,
        };
        var pixel = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4);
        viewer.SetImage(pixel, new Size(3000, 2000));
        window.Show();
        try
        {
            viewer.UpdateLayout();
            test(viewer);
        }
        finally
        {
            window.Close();
        }
    });

    private static void DoubleClick(ZoomingImageScrollView viewer, Point point)
    {
        _ = viewer.PointerDown(point, 1);
        _ = viewer.PointerUp();
        _ = viewer.PointerDown(point, 2);
        _ = viewer.PointerUp();
    }

    [Fact]
    public void TestOpensShowingTheWholePicture() => WithViewer(viewer =>
    {
        // The whole 800 points of width, scroll bars or not.
        Assert.Equal(800.0 / 3000.0, viewer.FitMagnification, 0.001);
        Assert.Equal(viewer.FitMagnification, viewer.Magnification, 0.001);
    });

    [Fact]
    public void TestDoubleClickGoesTo100PercentAndBack() => WithViewer(viewer =>
    {
        var middle = new Point(400, 300);
        DoubleClick(viewer, middle);
        Assert.Equal(1, viewer.Magnification, 0.001);
        DoubleClick(viewer, middle);
        Assert.Equal(viewer.FitMagnification, viewer.Magnification, 0.001);
    });

    [Fact]
    public void TestDragKeepsTheGrabbedSpotUnderThePointer() => WithViewer(viewer =>
    {
        viewer.Zoom(1);
        var start = new Point(400, 300);
        var grabbed = viewer.ToPicture(start);
        var originBefore = new Point(viewer.HorizontalOffset, viewer.VerticalOffset);

        var end = new Point(280, 380);
        _ = viewer.PointerDown(start, 1);
        _ = viewer.PointerMove(new Point(340, 340));
        _ = viewer.PointerMove(end);
        _ = viewer.PointerUp();

        Assert.NotEqual(originBefore, new Point(viewer.HorizontalOffset, viewer.VerticalOffset));
        var under = viewer.ToPicture(end);
        Assert.Equal(grabbed.X, under.X, 0.5);
        Assert.Equal(grabbed.Y, under.Y, 0.5);
        // A drag moves around, it never zooms.
        Assert.Equal(1, viewer.Magnification, 0.001);
    });

    /// <summary>⌘ is Ctrl on Windows (Alt does the same as ⌥).</summary>
    [Fact]
    public void TestCommandScrollZoomsAndPlainScrollDoesNot() => WithViewer(viewer =>
    {
        // Sent to the element under the pointer, as WPF does, so it has to travel up to the viewer.
        var underPointer = viewer.InputHitTest(new Point(400, 300)) as UIElement;
        Assert.NotNull(underPointer);
        Assert.NotSame(viewer, underPointer);
        void Scroll(int amount, bool control)
        {
            viewer.Modifiers = () => control ? ModifierKeys.Control : ModifierKeys.None;
            underPointer!.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, amount) { RoutedEvent = UIElement.MouseWheelEvent });
        }
        var before = viewer.Magnification;
        Scroll(120, control: true);
        Assert.True(viewer.Magnification > before, $"{viewer.Magnification} should be above {before}");
        var zoomed = viewer.Magnification;
        Scroll(120, control: false);
        Assert.Equal(zoomed, viewer.Magnification, 0.0001);
    });
}
