using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Vault.App.Design;
using Vault.App.Tests.Support;

namespace Vault.App.Tests.Design;

/// <summary>The palettes and AppTheme: same keys everywhere, live switching, the preference rules.</summary>
[Collection(WpfCollection.Name)]
public sealed class ThemeTests
{
    [Fact]
    public void EveryPaletteDefinesTheSameKeys() => StaTest.Run(() =>
    {
        static string[] Keys(ResourceDictionary d) => [.. d.Keys.OfType<string>().Order(StringComparer.Ordinal)];
        var light = AppTheme.PaletteFor(ThemeVariant.Light);
        var dark = AppTheme.PaletteFor(ThemeVariant.Dark);
        var contrast = AppTheme.PaletteFor(ThemeVariant.HighContrast);
        Assert.True(Keys(light).Length > 150, "the light palette looks incomplete");
        Assert.Equal(Keys(light), Keys(dark));
        Assert.Equal(Keys(light), Keys(contrast));
        foreach (var name in AppTheme.PaletteKeys())
        {
            Assert.IsType<Color>(light[name + "Color"]);
            var brush = Assert.IsType<SolidColorBrush>(light[name + "Brush"]);
            Assert.Equal((Color)light[name + "Color"], brush.Color);
            Assert.Equal((Color)dark[name + "Color"], ((SolidColorBrush)dark[name + "Brush"]).Color);
        }
    });

    [Theory]
    [InlineData(AppearanceMode.System, false, false, ThemeVariant.Light)]
    [InlineData(AppearanceMode.System, true, false, ThemeVariant.Dark)]
    [InlineData(AppearanceMode.Light, true, false, ThemeVariant.Light)]
    [InlineData(AppearanceMode.Dark, false, false, ThemeVariant.Dark)]
    [InlineData(AppearanceMode.Dark, false, true, ThemeVariant.HighContrast)]
    [InlineData(AppearanceMode.Light, true, true, ThemeVariant.HighContrast)]
    public void ResolveFollowsThePreferenceThenWindows(AppearanceMode mode, bool systemDark, bool highContrast, ThemeVariant expected) =>
        Assert.Equal(expected, AppTheme.Resolve(mode, systemDark, highContrast));

    [Theory]
    [InlineData("light", AppearanceMode.Light)]
    [InlineData("dark", AppearanceMode.Dark)]
    [InlineData("system", AppearanceMode.System)]
    [InlineData(null, AppearanceMode.System)]
    [InlineData("Dark", AppearanceMode.System)]
    public void ParsesTheSwiftRawValues(string? raw, AppearanceMode expected) =>
        Assert.Equal(expected, AppTheme.ParseAppearance(raw));

    [Fact]
    public void SwitchingRepaintsDynamicResourcesLive() => StaTest.Run(() =>
    {
        var text = new TextBlock();
        text.SetResourceReference(TextBlock.ForegroundProperty, "LabelPrimaryBrush");
        // Application resource changes reach the elements in open windows.
        var window = new Window { Left = -20_000, Top = -20_000, Width = 200, Height = 100, ShowInTaskbar = false, ShowActivated = false, Content = text };
        window.Show();
        try
        {
            AppTheme.Apply(AppearanceMode.Light);
            var light = ((SolidColorBrush)text.Foreground).Color;
            Assert.Equal(ThemeVariant.Light, AppTheme.Current);
            AppTheme.Apply(AppearanceMode.Dark);
            var dark = ((SolidColorBrush)text.Foreground).Color;
            Assert.Equal(ThemeVariant.Dark, AppTheme.Current);
            Assert.NotEqual(light, dark);
            Assert.Equal("Dark", Application.Current.Resources[AppTheme.VariantKey]);
        }
        finally
        {
            window.Close();
            AppTheme.Apply(AppearanceMode.Light);
        }
    });

    [Fact]
    public void FollowsWindowsWhenSetToSystem() => StaTest.Run(() =>
    {
        var original = AppTheme.SystemUsesDarkTheme;
        try
        {
            AppTheme.Apply(AppearanceMode.System);
            AppTheme.SystemUsesDarkTheme = () => true;
            AppTheme.Refresh();
            Assert.Equal(ThemeVariant.Dark, AppTheme.Current);
            AppTheme.SystemUsesDarkTheme = () => false;
            AppTheme.Refresh();
            Assert.Equal(ThemeVariant.Light, AppTheme.Current);
        }
        finally
        {
            AppTheme.SystemUsesDarkTheme = original;
            AppTheme.Apply(AppearanceMode.Light);
        }
    });

    [Fact]
    public void HighContrastUsesTheSystemColors() => StaTest.Run(() =>
    {
        var original = AppTheme.HighContrastEnabled;
        try
        {
            AppTheme.HighContrastEnabled = () => true;
            AppTheme.Refresh();
            Assert.Equal(ThemeVariant.HighContrast, AppTheme.Current);
            Assert.Equal(SystemColors.WindowTextColor, (Color)Application.Current.Resources["LabelPrimaryColor"]);
            Assert.Equal(SystemColors.HighlightColor, (Color)Application.Current.Resources["AccentColor"]);
        }
        finally
        {
            AppTheme.HighContrastEnabled = original;
            AppTheme.Apply(AppearanceMode.Light);
        }
    });
}
