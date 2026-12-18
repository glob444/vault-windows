using System.Windows;
using System.Windows.Controls;
using Vault.App.Design;
using Vault.App.Tests.Support;

namespace Vault.App.Tests.Design;

/// <summary>
/// A text that is given the width it asked for is drawn whole. With layout rounding the width WPF arranges
/// with is rounded to device pixels, which used to cut texts such as a five-character Guard code to "Y9C…".
/// </summary>
[Collection(WpfCollection.Name)]
public sealed class TrimmedTextLayoutTests
{
    public static TheoryData<HorizontalAlignment, TruncationMode, double> Cases()
    {
        var data = new TheoryData<HorizontalAlignment, TruncationMode, double>();
        foreach (var alignment in new[] { HorizontalAlignment.Left, HorizontalAlignment.Center, HorizontalAlignment.Right, HorizontalAlignment.Stretch })
            foreach (var mode in new[] { TruncationMode.Tail, TruncationMode.Middle, TruncationMode.Head })
                foreach (var tracking in new[] { 0.0, 1.5 })
                    data.Add(alignment, mode, tracking);
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void TextAtItsOwnWidthIsNeverCut(HorizontalAlignment alignment, TruncationMode mode, double tracking) => StaTest.Run(() =>
    {
        var cut = new List<string>();
        var words = new[] { "Y9C4K", "purchase receipt.pdf", "W", "iiiii", "Main account", "76561198000000001", "Saved in encrypted Vault · 2 minutes ago", "mmmmmm.maFile" };
        foreach (var word in words)
        {
            // Many sizes, so that the natural widths land on every fraction of a pixel.
            for (var size = 9.0; size <= 30.0; size += 0.37)
            {
                var text = new TrimmedText { Text = word, FontSize = size, Truncation = mode, Tracking = tracking, HorizontalAlignment = alignment };
                // An Auto column sized by the text, inside a wide row: the text gets exactly the width it asked for.
                var grid = new Grid { UseLayoutRounding = true, Width = 2000 };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                _ = grid.Children.Add(text);
                grid.Measure(new Size(2000, 200));
                grid.Arrange(new Rect(0, 0, 2000, 200));
                if (text.DisplayedText != word) cut.Add($"\"{word}\" at {size:0.00}: drawn as \"{text.DisplayedText}\" in {text.ActualWidth:0.###}");
            }
        }
        Assert.True(cut.Count == 0, string.Join("\n", cut.Take(20)));
    });

    [Fact]
    public void TextInANarrowerPlaceIsStillCut() => StaTest.Run(() =>
    {
        var text = new TrimmedText { Text = "purchase receipt.pdf", FontSize = 13, Truncation = TruncationMode.Middle };
        var host = new Border { UseLayoutRounding = true, Width = 60, Child = text };
        host.Measure(new Size(60, 200));
        host.Arrange(new Rect(0, 0, 60, 200));
        Assert.NotEqual(text.Text, text.DisplayedText);
        Assert.Contains("…", text.DisplayedText, StringComparison.Ordinal);
        Assert.True(text.ActualWidth <= 60);
    });
}

/// <summary>Reported from the screens: things the kit's templates got wrong.</summary>
[Collection(WpfCollection.Name)]
public sealed class KitTemplateTests
{
    private sealed record Choice(string Name, int Value);

    [Fact]
    public void AComboBoxWithDisplayMemberPathShowsTheMemberWhenClosed() => StaTest.Run(() =>
    {
        // WPF implements DisplayMemberPath as an item template selector, which the selection box must use too.
        var combo = new ComboBox { ItemsSource = new[] { new Choice("Every minute", 60), new Choice("Never", 0) }, DisplayMemberPath = nameof(Choice.Name), SelectedIndex = 0, Width = 200 };
        var window = new Window { Content = combo, Width = 300, Height = 120, ShowInTaskbar = false, ShowActivated = false, WindowStyle = WindowStyle.None, Left = -10000, Top = -10000 };
        window.Show();
        try
        {
            StaTest.Flush();
            var selection = (FrameworkElement)combo.Template.FindName("Selection", combo);
            var texts = Descendants(selection).OfType<TextBlock>().Select(block => block.Text).ToList();
            Assert.Equal(["Every minute"], texts);
            combo.SelectedIndex = 1;
            StaTest.Flush();
            Assert.Equal(["Never"], Descendants(selection).OfType<TextBlock>().Select(block => block.Text).ToList());
        }
        finally { window.Close(); }
    });

    [Fact]
    public void ASwitchSetAsItsScreenAppearsDoesNotSlide() => StaTest.Run(() =>
    {
        var visual = new SwitchVisual();
        var window = new Window { Content = visual, Width = 100, Height = 60, ShowInTaskbar = false, ShowActivated = false, WindowStyle = WindowStyle.None, Left = -10000, Top = -10000 };
        // What a screen does that loads its state when it appears.
        window.Loaded += (_, _) => visual.IsOn = true;
        window.Show();
        try
        {
            Assert.Equal(1.0, visual.Progress);
            Assert.False(visual.HasAnimatedProperties);
            StaTest.Flush();
            // A later change, one the user sees, slides.
            visual.IsOn = false;
            Assert.True(visual.HasAnimatedProperties);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void UnderscoresInTitlesAreShownNotEatenAsAccessKeys() => StaTest.Run(() =>
    {
        // macOS has no access keys, and logins, group names and labels such as "shared_secret" contain underscores.
        const string title = "main_trader shared_secret";
        var menuItem = new MenuItem { Header = title };
        var formRow = new HeaderedContentControl { Header = title, Content = new TextBox() };
        formRow.SetResourceReference(FrameworkElement.StyleProperty, "FormRow");
        var controls = new FrameworkElement[]
        {
            new Button { Content = title }, new CheckBox { Content = title }, new RadioButton { Content = title },
            Styled(new Button { Content = title }, "ProminentButton"), Styled(new Button { Content = title }, "LinkButton"),
            Styled(new Button { Content = title }, "QuietButton"), Styled(new Button { Content = title }, "RowButton"),
            Styled(new Button { Content = title }, "ChipButton"), Styled(new Button { Content = title }, "ToolbarButton"),
            Styled(new Button { Content = title }, "FooterLinkButton"), Styled(new Button { Content = title }, "ConfirmationPrimaryButton"),
            Styled(new CheckBox { Content = title }, "Switch"), new Menu { Items = { menuItem } }, formRow,
        };
        var panel = new StackPanel();
        foreach (var control in controls) _ = panel.Children.Add(control);
        var window = new Window { Content = panel, Width = 500, Height = 500, ShowInTaskbar = false, ShowActivated = false, WindowStyle = WindowStyle.None, Left = -10000, Top = -10000 };
        window.Show();
        try
        {
            StaTest.Flush();
            foreach (var control in controls)
            {
                var all = Descendants(control).ToList();
                var what = $"{control.GetType().Name} ({control.Style?.TargetType.Name ?? "default style"})";
                Assert.True(!all.OfType<AccessText>().Any(), what + " treats an underscore as an access key");
                Assert.True(all.OfType<TextBlock>().Any(block => block.Text == title), what + " does not show the title as written");
            }
        }
        finally { window.Close(); }
    });

    private static FrameworkElement Styled(FrameworkElement element, string style)
    {
        element.SetResourceReference(FrameworkElement.StyleProperty, style);
        return element;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var index = 0; index < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (var below in Descendants(child)) yield return below;
        }
    }
}
