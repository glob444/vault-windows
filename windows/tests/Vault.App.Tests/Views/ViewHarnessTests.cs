using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Vault.App.Design;
using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;

namespace Vault.App.Tests.Views;

/// <summary>The view harness itself: each automatic check must catch the mistake it is there for.</summary>
[Collection(WpfCollection.Name)]
public sealed class ViewHarnessTests
{
    private sealed class Numbers : ModelObject
    {
        private int count;
        private string name = "";

        public int Count
        {
            get => count;
            set => SetProperty(ref count, value);
        }

        public string Name
        {
            get => name;
            set => SetProperty(ref name, value);
        }
    }

    /// <summary>A view that hands a new list to its ItemsControl on every read: the mistake SyncedList prevents.</summary>
    private sealed class NoisyView : AppView
    {
        private readonly ProbeStore store;

        public NoisyView(ProbeStore store)
        {
            this.store = store;
            Observe(() => this.store);
            var list = new ItemsControl { Name = "List" };
            _ = list.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(nameof(Items)));
            Content = list;
        }

        public List<ProbeItem> Items => [.. store.Items];
    }

    private static ProbeStore Store(int items = 2) => new()
    {
        Items = Enumerable.Range(1, items).Select(id => new ProbeItem(id, "item " + id)).ToValueList(),
    };

    [Fact]
    public void ABindingErrorFailsTheTest() => AppTest.Run(() =>
    {
        var text = new TextBlock();
        _ = text.SetBinding(TextBlock.TextProperty, new Binding("NoSuchProperty"));
        var error = Assert.Throws<InvalidOperationException>(() =>
            ViewHarness.Run(() => new Border { DataContext = new Numbers(), Child = text }, null));
        Assert.Contains("Binding:", error.Message);
        Assert.Contains("NoSuchProperty", error.Message);
    });

    [Fact]
    public void ATextBoxThatWritesOnLostFocusFailsTheTest() => AppTest.Run(() =>
    {
        var box = new TextBox { Name = "NameBox" };
        _ = box.SetBinding(TextBox.TextProperty, new Binding(nameof(Numbers.Name)));
        var error = Assert.Throws<InvalidOperationException>(() =>
            ViewHarness.Run(() => new Border { DataContext = new Numbers(), Child = box }, null));
        Assert.Contains("TextBox 'NameBox'", error.Message);
        Assert.Contains("UpdateSourceTrigger=PropertyChanged", error.Message);
    });

    [Fact]
    public void ATextBoxThatWritesToANumberFailsTheTest() => AppTest.Run(() =>
    {
        var box = new TextBox();
        _ = box.SetBinding(TextBox.TextProperty, new Binding(nameof(Numbers.Count)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
        var error = Assert.Throws<InvalidOperationException>(() =>
            ViewHarness.Run(() => new Border { DataContext = new Numbers(), Child = box }, null));
        Assert.Contains("Numbers.Count", error.Message);
        Assert.Contains("Bind to a string property", error.Message);
    });

    [Fact]
    public void AOneWayTextBoxAndACorrectTwoWayTextBoxPass() => AppTest.Run(() =>
    {
        var shown = new TextBox { IsReadOnly = true };
        _ = shown.SetBinding(TextBox.TextProperty, new Binding(nameof(Numbers.Count)) { Mode = BindingMode.OneWay });
        var edited = new TextBox();
        _ = edited.SetBinding(TextBox.TextProperty, new Binding(nameof(Numbers.Name)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
        ViewHarness.Run(() => new StackPanel { DataContext = new Numbers(), Children = { shown, edited } }, null);
    });

    [Fact]
    public void AListBoundStraightToAModelListFailsTheQuietRefreshCheck() => AppTest.Run(() =>
    {
        var error = Assert.Throws<InvalidOperationException>(() => ViewHarness.Run(() => new NoisyView(Store(3)), null));
        Assert.Contains("A refresh with nothing changed altered the view", error.Message);
        Assert.Contains("elements were rebuilt", error.Message);

        // The same view passes when the test says that it is meant to change by itself.
        ViewHarness.Run(() => new NoisyView(Store(3)), null, checkQuietRefresh: false);
    });

    [Fact]
    public void ClickAndTypeActAsTheUserDoes() => AppTest.Run(() =>
    {
        var store = Store();
        ViewHarness.Run(() => new ProbeView { Store = store }, null, host =>
        {
            host.Click("AddButton");
            Assert.Equal(3, store.Items.Count);

            host.Type("TitleBox", "typed");
            Assert.Equal("typed", store.Title);
            Assert.Equal(5, host.Find<TextBox>("TitleBox").CaretIndex);

            var button = host.Find<Button>("AddButton");
            button.IsEnabled = false;
            var disabled = Assert.Throws<InvalidOperationException>(() => host.Click("AddButton"));
            Assert.Contains("disabled", disabled.Message);
            button.IsEnabled = true;
            button.Visibility = Visibility.Collapsed;
            host.Drain();
            var hidden = Assert.Throws<InvalidOperationException>(() => host.Click("AddButton"));
            Assert.Contains("not visible", hidden.Message);
            button.Visibility = Visibility.Visible;
            Assert.Equal(3, store.Items.Count);

            var missing = Assert.Throws<InvalidOperationException>(() => host.Find<Button>("NoSuchButton"));
            Assert.Contains("AddButton", missing.Message);
            Assert.Null(host.TryFind<Button>("NoSuchButton"));
        });
    });

    [Fact]
    public void AViewIsShownAndDrawnWithBothPalettes() => AppTest.Run(() =>
    {
        var dark = new List<bool>();
        var views = new List<FrameworkElement>();
        ViewHarness.RunInLightAndDark(() =>
        {
            var view = new ProbeView { Store = Store() };
            views.Add(view);
            return view;
        }, null, host =>
        {
            dark.Add(AppTheme.IsDark);
            var bitmap = host.Render();
            Assert.True(bitmap.PixelWidth >= 200 && bitmap.PixelHeight >= 120, "the view has a size and can be drawn");
        });
        Assert.Equal([false, true], dark);
        Assert.Equal(2, views.Count);
        Assert.NotSame(views[0], views[1]);
        // The harness leaves the light palette behind, as StaTest starts with it.
        Assert.False(AppTheme.IsDark);
    });

    [Fact]
    public void AViewIsSavedAsAPictureOnTheWindowBackgroundInBothPalettes() => AppTest.Run(() =>
    {
        const string folder = "app-shell-harness-test";
        var paths = new List<string>();
        try
        {
            ViewHarness.RunInLightAndDark(() => new Border { Padding = new Thickness(12), Child = new ProbeView { Store = Store() } }, null, host =>
            {
                var path = host.SavePng(folder, "probe");
                paths.Add(path);
                Assert.Equal(System.IO.Path.Combine(ViewHarness.PictureFolder(folder), AppTheme.IsDark ? "probe-dark.png" : "probe-light.png"), path);
                var picture = new System.Windows.Media.Imaging.BitmapImage();
                picture.BeginInit();
                picture.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                picture.UriSource = new Uri(path);
                picture.EndInit();
                var content = (FrameworkElement)host.Window.Content;
                Assert.Equal((int)Math.Ceiling(content.ActualWidth), picture.PixelWidth);
                Assert.Equal((int)Math.Ceiling(content.ActualHeight), picture.PixelHeight);
                // The corner is in the padding, where the view draws nothing: the window background shows.
                var corner = new byte[4];
                picture.CopyPixels(new Int32Rect(1, 1, 1, 1), corner, 4, 0);
                var background = ((System.Windows.Media.SolidColorBrush)host.Window.Background).Color;
                Assert.Equal((background.B, background.G, background.R, (byte)255), (corner[0], corner[1], corner[2], corner[3]));

                // One element alone, at twice the pixels, although it does not sit at the window's origin.
                var button = host.Find<Button>("AddButton");
                var detail = host.SavePng(folder, "probe-button", button, scale: 2);
                paths.Add(detail);
                var decoder = System.Windows.Media.Imaging.BitmapDecoder.Create(new Uri(detail),
                    System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
                Assert.Equal((int)Math.Ceiling(button.ActualWidth * 2), decoder.Frames[0].PixelWidth);
                Assert.Empty(host.OpenWindows());
            });
            Assert.Equal(4, paths.Distinct().Count());
            _ = Assert.Throws<ArgumentException>(() => ViewHarness.PictureFolder(@"a\b"));
        }
        finally
        {
            var directory = ViewHarness.PictureFolder(folder);
            if (System.IO.Directory.Exists(directory)) System.IO.Directory.Delete(directory, recursive: true);
        }
    });

    [Fact]
    public void AnElementWithAMarginOrInsideAnotherIsDrawnWholeFromItsOwnCorner() => AppTest.Run(() =>
    {
        // Red with a blue stripe of 6 at its right edge and a green one of 6 at its bottom edge, pushed away from
        // its parent's corner by a margin, inside a panel that is itself pushed away.
        var red = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(200, 0, 0));
        var blue = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0, 0, 200));
        var green = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0, 200, 0));
        var probe = new Grid { Width = 120, Height = 60, Margin = new Thickness(24, 16, 8, 4), Background = red, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        _ = probe.Children.Add(new Border { Width = 6, HorizontalAlignment = HorizontalAlignment.Right, Background = blue });
        _ = probe.Children.Add(new Border { Height = 6, VerticalAlignment = VerticalAlignment.Bottom, Background = green, Margin = new Thickness(0, 0, 6, 0) });
        var outer = new Grid { Margin = new Thickness(30, 20, 0, 0), Width = 200, Height = 120 };
        _ = outer.Children.Add(probe);
        ViewHarness.Run(() => new Border { Child = outer }, null, host =>
        {
            foreach (var scale in (double[])[1, 2])
            {
                var picture = ViewHarness.Picture(probe, scale);
                Assert.Equal(((int)(120 * scale), (int)(60 * scale)), (picture.PixelWidth, picture.PixelHeight));
                Assert.Equal((200, 0, 0), Pixel(picture, 1, 1));
                Assert.Equal((200, 0, 0), Pixel(picture, (int)(110 * scale), (int)(50 * scale)));
                Assert.Equal((0, 0, 200), Pixel(picture, picture.PixelWidth - 2, 2));
                Assert.Equal((0, 0, 200), Pixel(picture, picture.PixelWidth - 2, picture.PixelHeight - 2));
                Assert.Equal((0, 200, 0), Pixel(picture, 2, picture.PixelHeight - 2));
            }
            // The panel around it, margins and all: the probe is where its margin puts it.
            var whole = ViewHarness.Picture(outer, 1);
            Assert.Equal((200, 120), (whole.PixelWidth, whole.PixelHeight));
            Assert.Equal((200, 0, 0), Pixel(whole, 25, 17));
            Assert.Equal((0, 0, 200), Pixel(whole, 24 + 118, 17));
            Assert.NotEqual((200, 0, 0), Pixel(whole, 22, 14));
        });

        static (int R, int G, int B) Pixel(System.Windows.Media.Imaging.BitmapSource picture, int x, int y)
        {
            var pixel = new byte[4];
            picture.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
            return (pixel[2], pixel[1], pixel[0]);
        }
    });

    [Fact]
    public void TheHarnessPutsTheModelInScopeThroughARealAppWindow() => AppTest.Run(() =>
    {
        using var vault = new TestVault(new VaultDocument { Accounts = [TestVault.Account("Main")] });
        ViewHarness.Run(() => new ModelProbeView(), vault.Model, host =>
        {
            _ = Assert.IsType<VaultWindow>(host.Window);
            Assert.Same(vault.Model, host.Model);
            Assert.False(host.Window.IsActive);
            Assert.Empty(host.TakeBindingErrors());
            host.AssertQuietRefresh(vault.Model.GuardClock);
        });
    });
}
