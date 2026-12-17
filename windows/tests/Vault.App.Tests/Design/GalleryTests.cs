using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vault.App.Design;
using Vault.App.Tests.Support;

namespace Vault.App.Tests.Design;

/// <summary>
/// Loads every kit dictionary, lays out the design gallery in each palette while listening for binding
/// errors, checks that every resource key the kit uses exists, and renders the gallery to PNG for review
/// (%TEMP%\vault-snap\uikit-gallery).
/// </summary>
[Collection(WpfCollection.Name)]
public sealed partial class GalleryTests
{
    private static string DesignSource => Path.Combine(RepoPaths.Root, "windows", "src", "Vault.App", "Design");

    [Fact]
    public void EveryDictionaryLoads()
    {
        StaTest.Run(() =>
        {
            var files = Directory.GetFiles(DesignSource, "*.xaml", SearchOption.AllDirectories);
            Assert.NotEmpty(files);
            foreach (var file in files)
            {
                var relative = Path.GetRelativePath(Path.Combine(RepoPaths.Root, "windows", "src", "Vault.App"), file).Replace('\\', '/');
                var dictionary = new ResourceDictionary { Source = new Uri("pack://application:,,,/Vault;component/" + relative, UriKind.Absolute) };
                Assert.True(dictionary.Count > 0 || dictionary.MergedDictionaries.Count > 0, relative + " is empty");
            }
        });
    }

    [Theory]
    [InlineData(AppearanceMode.Light)]
    [InlineData(AppearanceMode.Dark)]
    public void GalleryLaysOutWithoutBindingErrors(AppearanceMode mode)
    {
        StaTest.Run(() =>
        {
            AppTheme.Apply(mode);
            var listener = new FailureListener();
            PresentationTraceSources.Refresh();
            PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning;
            _ = PresentationTraceSources.DataBindingSource.Listeners.Add(listener);
            try
            {
                var view = LayOut(new DesignGalleryView());
                StaTest.Flush();
                Assert.True(view.ActualHeight > 500, "the gallery has content");
            }
            finally
            {
                PresentationTraceSources.DataBindingSource.Listeners.Remove(listener);
                AppTheme.Apply(AppearanceMode.Light);
            }
            Assert.True(listener.Messages.Count == 0, "Binding errors:\n" + string.Join("\n", listener.Messages));
        });
    }

    [Theory]
    [InlineData(AppearanceMode.Light)]
    [InlineData(AppearanceMode.Dark)]
    public void EveryResourceKeyTheKitUsesExists(AppearanceMode mode)
    {
        var keys = UsedResourceKeys();
        Assert.True(keys.Count > 30, "found the kit's resource references");
        StaTest.Run(() =>
        {
            AppTheme.Apply(mode);
            try
            {
                var missing = keys.Where(k => Application.Current.TryFindResource(k) is null).Order(StringComparer.Ordinal).ToList();
                Assert.True(missing.Count == 0, "Missing resources: " + string.Join(", ", missing));
            }
            finally
            {
                AppTheme.Apply(AppearanceMode.Light);
            }
        });
    }

    [Fact]
    public void RendersTheGalleryInBothThemes()
    {
        var folder = Path.Combine(Path.GetTempPath(), "vault-snap", "uikit-gallery");
        _ = Directory.CreateDirectory(folder);
        StaTest.Run(() =>
        {
            try
            {
                foreach (var mode in new[] { AppearanceMode.Light, AppearanceMode.Dark })
                {
                    AppTheme.Apply(mode);
                    var view = LayOut(new DesignGalleryView());
                    StaTest.Flush();
                    var name = mode.ToString().ToLowerInvariant();
                    Save(view, 96, Path.Combine(folder, $"gallery-{name}.png"));
                    Save(view, 192, Path.Combine(folder, $"gallery-{name}@2x.png"));
                }
            }
            finally
            {
                AppTheme.Apply(AppearanceMode.Light);
            }
        });
        Assert.True(File.Exists(Path.Combine(folder, "gallery-light.png")));
        Assert.True(File.Exists(Path.Combine(folder, "gallery-dark.png")));
    }

    internal static FrameworkElement LayOut(FrameworkElement view)
    {
        view.Measure(new Size(view.Width > 0 ? view.Width : 1100, double.PositiveInfinity));
        view.Arrange(new Rect(view.DesiredSize));
        view.UpdateLayout();
        return view;
    }

    internal static void Save(FrameworkElement view, double dpi, string path)
    {
        var scale = dpi / 96;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(view.ActualWidth * scale), (int)Math.Ceiling(view.ActualHeight * scale), dpi, dpi, PixelFormats.Pbgra32);
        bitmap.Render(view);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    /// <summary>
    /// Every key the kit looks up: {StaticResource X} and {DynamicResource X} in the XAML, and
    /// SetResourceReference(..., "X") in the C#.
    /// </summary>
    private static HashSet<string> UsedResourceKeys()
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.GetFiles(DesignSource, "*.xaml", SearchOption.AllDirectories))
        {
            foreach (Match match in XamlKey().Matches(XmlComment().Replace(File.ReadAllText(file), ""))) _ = keys.Add(match.Groups[1].Value);
        }
        foreach (var file in Directory.GetFiles(DesignSource, "*.cs", SearchOption.AllDirectories))
        {
            foreach (Match match in CodeKey().Matches(File.ReadAllText(file))) _ = keys.Add(match.Groups[1].Value);
        }
        return keys;
    }

    [GeneratedRegex(@"\{(?:Static|Dynamic)Resource\s+([A-Za-z][A-Za-z0-9_.]*)\s*\}")]
    private static partial Regex XamlKey();

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex XmlComment();

    [GeneratedRegex(@"SetResourceReference\([^,]+,\s*""([A-Za-z][A-Za-z0-9_.]*)""\)")]
    private static partial Regex CodeKey();

    private sealed class FailureListener : TraceListener
    {
        private readonly StringBuilder line = new();
        public List<string> Messages { get; } = [];

        public override void Write(string? message) => line.Append(message);

        public override void WriteLine(string? message)
        {
            line.Append(message);
            Messages.Add(line.ToString());
            line.Clear();
        }
    }
}
