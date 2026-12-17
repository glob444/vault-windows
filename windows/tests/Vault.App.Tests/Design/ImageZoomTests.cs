using System.Windows;
using Vault.App.Design;

namespace Vault.App.Tests.Design;

/// <summary>Port of Tests/VaultAppTests/ImageZoomTests.swift, one test per Swift test.</summary>
public sealed class ImageZoomTests
{
    [Fact]
    public void TestFitShrinksABigPictureToTheTighterSide()
    {
        var zoom = ImageZoom.Fit(new Size(4000, 1000), new Size(800, 600));
        Assert.Equal(0.2, zoom, 0.0001);
        var tall = ImageZoom.Fit(new Size(500, 3000), new Size(800, 600));
        Assert.Equal(0.2, tall, 0.0001);
    }

    [Fact]
    public void TestFitNeverBlowsUpASmallPicture() =>
        Assert.Equal(1, ImageZoom.Fit(new Size(40, 30), new Size(800, 600)));

    [Fact]
    public void TestFitHandlesEmptySizesAndHugePictures()
    {
        Assert.Equal(1, ImageZoom.Fit(new Size(0, 0), new Size(800, 600)));
        Assert.Equal(1, ImageZoom.Fit(new Size(100, 100), new Size(0, 0)));
        Assert.Equal(ImageZoom.Minimum, ImageZoom.Fit(new Size(1_000_000, 10), new Size(800, 600)));
    }

    [Fact]
    public void TestStepsGoToTheNextLevelAndStopAtTheEnds()
    {
        Assert.Equal(0.5, ImageZoom.ZoomIn(0.37));
        // From a fit of 32 %, one press must not stop at 33 %, a change nobody would see.
        Assert.Equal(0.5, ImageZoom.ZoomIn(0.32));
        Assert.Equal(0.25, ImageZoom.ZoomOut(0.34));
        Assert.Equal(1.25, ImageZoom.ZoomIn(1));
        Assert.Equal(1.25, ImageZoom.ZoomIn(1.001));
        Assert.Equal(ImageZoom.Maximum, ImageZoom.ZoomIn(8));
        Assert.Equal(0.33, ImageZoom.ZoomOut(0.37));
        Assert.Equal(0.75, ImageZoom.ZoomOut(1));
        Assert.Equal(ImageZoom.Minimum, ImageZoom.ZoomOut(0.1));
        Assert.Equal(ImageZoom.Minimum, ImageZoom.ZoomOut(ImageZoom.Minimum));
    }

    [Fact]
    public void TestDoubleClickTogglesFitAndActualSize()
    {
        Assert.Equal(1, ImageZoom.DoubleClickTarget(0.4, 0.4));
        Assert.Equal(0.4, ImageZoom.DoubleClickTarget(1, 0.4));
        Assert.Equal(0.4, ImageZoom.DoubleClickTarget(3, 0.4));
        // Already at 100 % when fitted: double-click shows it bigger, then back.
        Assert.Equal(2, ImageZoom.DoubleClickTarget(1, 1));
        Assert.Equal(1, ImageZoom.DoubleClickTarget(2, 1));
    }

    [Fact]
    public void TestPercentLabel()
    {
        Assert.Equal("100%", ImageZoom.Percent(1));
        Assert.Equal("33%", ImageZoom.Percent(0.333));
        Assert.Equal("250%", ImageZoom.Percent(2.5));
    }

    [Fact]
    public void TestViewerSizeFitsThePictureInsideWhatIsAvailable()
    {
        var available = new Size(1200, 800);
        var big = ImageZoom.ViewerSize(new Size(3000, 2000), available);
        Assert.Equal(available, big);
        var small = ImageZoom.ViewerSize(new Size(40, 30), available);
        Assert.Equal(new Size(520, 360), small);
        var medium = ImageZoom.ViewerSize(new Size(700, 400), available);
        Assert.Equal(new Size(700, 476), medium);
        // A tiny window still leaves room for the controls.
        var cramped = ImageZoom.ViewerSize(new Size(3000, 2000), new Size(300, 200));
        Assert.Equal(new Size(520, 360), cramped);
    }

    [Fact]
    public void TestDrawableSizeNeverZero()
    {
        Assert.Equal(new Size(1, 1), ImageZoom.DrawableSize(new Size(0, 0)));
        Assert.Equal(new Size(10, 20), ImageZoom.DrawableSize(new Size(10, 20)));
    }
}
