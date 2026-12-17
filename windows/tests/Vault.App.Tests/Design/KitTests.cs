using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Vault.App.Design;
using Vault.App.Tests.Support;

namespace Vault.App.Tests.Design;

/// <summary>The kit's small pieces of logic: colors, truncation, sticky headers, drag reordering, tiles and the kit buttons.</summary>
[Collection(WpfCollection.Name)]
public sealed class KitTests
{
    [Theory]
    [InlineData("#FF9F0A", 0xFF, 0x9F, 0x0A)]
    [InlineData("  ff9f0a\t", 0xFF, 0x9F, 0x0A)]
    [InlineData("123", 0x00, 0x01, 0x23)]
    [InlineData("+00FF00", 0x00, 0xFF, 0x00)]
    [InlineData("", 0x8E, 0x8E, 0x93)]
    [InlineData("##FF0000", 0x8E, 0x8E, 0x93)]
    [InlineData("nothex", 0x8E, 0x8E, 0x93)]
    [InlineData("11112222333344445", 0x8E, 0x8E, 0x93)]
    [InlineData("AABBCCDDEEFF0011", 0xFF, 0x00, 0x11)]
    public void ColorHexReadsLikeSwift(string hex, byte r, byte g, byte b) =>
        Assert.Equal(Color.FromRgb(r, g, b), ColorHex.Parse(hex));

    [Fact]
    public void ColorHexFormatsUpperCase() => Assert.Equal("#0A84FF", ColorHex.Format(Color.FromArgb(0x80, 0x0A, 0x84, 0xFF)));

    [Theory]
    [InlineData(TruncationMode.Tail, "abcdefghij", 6, "abcde…")]
    [InlineData(TruncationMode.Head, "abcdefghij", 6, "…fghij")]
    [InlineData(TruncationMode.Middle, "abcdefghij", 6, "abc…ij")]
    [InlineData(TruncationMode.Tail, "abc", 6, "abc")]
    public void TruncateKeepsTheRightEnd(TruncationMode mode, string text, double width, string expected) =>
        Assert.Equal(expected, TrimmedText.Truncate(text, width, s => s.Length, mode));

    [Theory]
    [InlineData(10, 26, 200, 0)]     // below the top: stays
    [InlineData(-10, 26, 200, 10)]   // scrolled past: pinned at the top
    [InlineData(-10, 26, 20, 4)]     // the next header pushes it up
    [InlineData(-100, 26, 10, 84)]   // the next header pushed it up: its bottom meets the next top
    public void StickyHeadersStopAtTheNextOne(double top, double height, double nextTop, double expected) =>
        Assert.Equal(expected, ScrollAssist.StickyShift(top, height, nextTop));

    [Fact]
    public void HorizontalWheelMovesAndClamps()
    {
        Assert.Equal(48, ScrollAssist.HorizontalTarget(96, 500, 120));
        Assert.Equal(0, ScrollAssist.HorizontalTarget(10, 500, 120));
        Assert.Equal(500, ScrollAssist.HorizontalTarget(490, 500, -120));
    }

    // ---------------- Drag reorder (SidebarDropDelegate) ----------------

    private sealed record Row(string Id, bool IsSection);

    /// <summary>The sidebar's rules in miniature: account on account is before/after; anything on a section goes into it.</summary>
    private static DragReorder Controller(List<string> performed) => new()
    {
        Resolve = query =>
        {
            var row = (Row)query.Target!;
            if ((string)query.Item == row.Id) return null;
            if (row.IsSection) return new DropResolution(new DropIndicator(DropPlacement.Into, row.Id), () => performed.Add($"into {row.Id}"));
            var placement = query.After ? DropPlacement.After : DropPlacement.Before;
            return new DropResolution(new DropIndicator(placement, row.Id), () => performed.Add($"{placement} {row.Id}"));
        },
    };

    [Fact]
    public void DropResolvesByHalfAndClearsOnlyItsOwnIndicator()
    {
        var performed = new List<string>();
        var drag = Controller(performed);
        var b = new Row("b", false);
        Assert.False(drag.Update(b, "b", 5, 30));
        drag.Begin("a");
        Assert.True(drag.Update(b, "b", 5, 30));
        Assert.Equal(new DropIndicator(DropPlacement.Before, "b"), drag.Indicator);
        Assert.True(drag.Update(b, "b", 16, 30));
        Assert.Equal(new DropIndicator(DropPlacement.After, "b"), drag.Indicator);
        // On itself: forbidden, no line.
        Assert.False(drag.Update(new Row("a", false), "a", 5, 30));
        Assert.Null(drag.Indicator);

        Assert.True(drag.Update(new Row("s", true), "s", 5, 30));
        drag.Exit("b");
        Assert.Equal(new DropIndicator(DropPlacement.Into, "s"), drag.Indicator);
        drag.Exit("s");
        Assert.Null(drag.Indicator);

        Assert.True(drag.Perform(b, "b", 20, 30));
        Assert.Equal(["After b"], performed);
        Assert.Null(drag.Item);
        Assert.False(drag.Perform(b, "b", 20, 30));
    }

    [Fact]
    public void ReorderIsOffWhenDisabled()
    {
        var drag = Controller([]);
        drag.Begin("a");
        drag.IsEnabled = false;
        Assert.Null(drag.ResolveAt(new Row("b", false), "b", 1, 30));
    }

    [Fact]
    public void MarkerDataIsEmptyAndPrivate()
    {
        var data = DragReorder.MarkerData();
        Assert.True(DragReorder.HasMarker(data));
        Assert.Equal("local.vault.sidebar-item", DragReorder.DataFormat);
        Assert.Empty((byte[])data.GetData(DragReorder.DataFormat)!);
        Assert.False(DragReorder.HasMarker(new DataObject(DataFormats.Text, "x")));
    }

    [Fact]
    public void LiveMoveLeavesTheItemWhereTheOtherWas()
    {
        var list = new ObservableCollection<string>(["a", "b", "c", "d"]);
        Assert.True(DragReorder.LiveMove(list, "a", "c"));
        Assert.Equal(["b", "c", "a", "d"], list);
        Assert.True(DragReorder.LiveMove(list, "d", "b"));
        Assert.Equal(["d", "b", "c", "a"], list);
        Assert.False(DragReorder.LiveMove(list, "b", "b"));
        var plain = new List<string> { "a", "b", "c" };
        Assert.True(DragReorder.LiveMove(plain, "c", "a"));
        Assert.Equal(["c", "a", "b"], plain);
    }

    // ---------------- Tiles and kit buttons ----------------

    [Fact]
    public void TilesFollowDesignKitSwift()
    {
        Assert.Equal("–", GroupTile.LetterFor(null));
        Assert.Equal("F", GroupTile.LetterFor("farm"));
        Assert.Equal("", GroupTile.LetterFor(""));
        Assert.Equal(Color.FromArgb(0x80, 0x9D, 0x9D, 0x9D), TileBase.Desaturate(Color.FromArgb(0x80, 0x9D, 0x9D, 0x9D)));
        var gray = TileBase.Desaturate(Color.FromRgb(0xFF, 0, 0));
        Assert.Equal(gray.R, gray.G);
        Assert.Equal((byte)54, gray.R);
        Assert.Equal(new Rect(0, 25, 100, 50), TileBase.Fit(200, 100, new Rect(0, 0, 100, 100)));
        Assert.True(TileBase.Fit(0, 100, new Rect(0, 0, 10, 10)).IsEmpty);
    }

    [Fact]
    public void GrayscaleKeepsAlpha() => StaTest.Run(() =>
    {
        var red = System.Windows.Media.Imaging.BitmapSource.Create(1, 1, 96, 96, PixelFormats.Pbgra32, null, new byte[] { 0, 0, 0x80, 0x80 }, 4);
        var gray = TileBase.Grayscale(red, 1, 1);
        var pixel = new byte[4];
        gray.CopyPixels(pixel, 4, 0);
        Assert.Equal(0x80, pixel[3]);
        Assert.Equal(pixel[0], pixel[1]);
        Assert.Equal(pixel[1], pixel[2]);
        Assert.Same(gray, TileBase.Grayscale(red, 1, 1));
    });

    [Fact]
    public void ConfirmationsPillShowsLikeSwift() => StaTest.Run(() =>
    {
        Assert.False(ConfirmationsPill.IsShown(0, false, false));
        Assert.True(ConfirmationsPill.IsShown(0, true, false));
        Assert.True(ConfirmationsPill.IsShown(2, false, false));
        Assert.False(ConfirmationsPill.IsShown(2, true, true));
        Assert.Equal("Confirmations, 2 pending", ConfirmationsPill.AccessibleName(2));
        Assert.Equal("Confirmations", ConfirmationsPill.AccessibleName(0));

        var pill = new ConfirmationsPill { Count = 3, AccountName = "Main" };
        Assert.Equal(Visibility.Visible, pill.Visibility);
        Assert.True(pill.HasCount);
        Assert.Equal("Open confirmations for Main", pill.ToolTip);
        Assert.Equal("Confirmations, 3 pending", AutomationProperties.GetName(pill));
        pill.Count = 0;
        Assert.Equal(Visibility.Collapsed, pill.Visibility);
    });

    [Fact]
    public void FavoriteAndConfirmationsButtonsLabelThemselves() => StaTest.Run(() =>
    {
        var star = new FavoriteButton();
        Assert.Equal("Add to Favorites", AutomationProperties.GetName(star));
        Assert.Equal(24, star.Width);
        star.IsFavorite = true;
        Assert.Equal("Remove from Favorites", star.ToolTip);
        var confirmations = new ConfirmationsButton { AccountName = "Main" };
        Assert.Equal("Open confirmations for Main in its own window", confirmations.ToolTip);
    });

    [Fact]
    public void ToastShowsAndReplaces() => StaTest.Run(() =>
    {
        var window = new Window { Left = -20_000, Top = -20_000, Width = 400, Height = 300, ShowInTaskbar = false, ShowActivated = false, Content = new Grid() };
        window.Show();
        try
        {
            Assert.True(Toast.Show(window, "Copied"));
            Assert.Equal("Copied", Toast.Current(window));
            Assert.True(Toast.Show(window, "Saved"));
            Assert.Equal("Saved", Toast.Current(window));
            Toast.Hide(window);
            Assert.Null(Toast.Current(window));
            Assert.True(Toast.Show(window, "Gone soon", TimeSpan.FromMilliseconds(20)));
            StaTest.PumpUntil(() => Toast.Current(window) is null, TimeSpan.FromSeconds(5), "the toast to hide");
        }
        finally
        {
            window.Close();
        }
    });
}
