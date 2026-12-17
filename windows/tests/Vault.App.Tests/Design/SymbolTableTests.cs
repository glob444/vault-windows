using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using Vault.App.Design;
using Vault.App.Tests.Support;

namespace Vault.App.Tests.Design;

/// <summary>The SF Symbol table: everything the Swift app shows must have a Windows drawing.</summary>
[Collection(WpfCollection.Name)]
public sealed partial class SymbolTableTests
{
    /// <summary>Literals on symbol lines that are not symbols: image file extensions and a plural "s".</summary>
    private static readonly HashSet<string> NotSymbols = ["png", "jpg", "jpeg", "gif", "heic", "webp", "tiff", "bmp", "s"];

    // A line that names a symbol: Image(systemName:), Label(_, systemImage:), symbol: parameters, icon properties.
    [GeneratedRegex(@"systemName|systemImage|symbol|[iI]con|Image\(|Label\(")]
    private static partial Regex SymbolLine();

    [GeneratedRegex(@"""([a-z][a-z0-9]*(?:\.[a-z0-9]+)*)""")]
    private static partial Regex SymbolLiteral();

    [GeneratedRegex(@"systemName:\s*""([^""]+)""")]
    private static partial Regex DirectSystemName();

    /// <summary>Every symbol name in Sources/VaultApp, with where it was first seen.</summary>
    private static Dictionary<string, string> SwiftSymbols()
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.GetFiles(RepoPaths.SwiftApp, "*.swift", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                if (!SymbolLine().IsMatch(lines[i])) continue;
                foreach (Match match in SymbolLiteral().Matches(lines[i]))
                {
                    var name = match.Groups[1].Value;
                    if (!NotSymbols.Contains(name)) found.TryAdd(name, $"{Path.GetFileName(file)}:{i + 1}");
                }
            }
        }
        return found;
    }

    [Fact]
    public void EverySymbolTheSwiftAppUsesIsInTheTable()
    {
        var symbols = SwiftSymbols();
        Assert.True(symbols.Count > 60, $"only {symbols.Count} symbols found: the scan of {RepoPaths.SwiftApp} is broken");
        var missing = symbols.Where(s => !SymbolTable.Contains(s.Key)).Select(s => $"{s.Key} ({s.Value})").ToList();
        Assert.True(missing.Count == 0, "SymbolTable lacks: " + string.Join(", ", missing));
    }

    [Fact]
    public void TheScanSeesEveryDirectSystemName()
    {
        var symbols = SwiftSymbols();
        foreach (var file in Directory.GetFiles(RepoPaths.SwiftApp, "*.swift", SearchOption.AllDirectories))
            foreach (Match match in DirectSystemName().Matches(File.ReadAllText(file)))
                Assert.Contains(match.Groups[1].Value, symbols.Keys);
    }

    [Fact]
    public void EveryTableEntryDraws() => StaTest.Run(() =>
    {
        Assert.NotEmpty(SymbolTable.Names);
        foreach (var name in SymbolTable.Names)
        {
            var geometry = SymbolTable.GetGeometry(name, 16, FontWeights.Regular);
            Assert.False(geometry.Bounds.IsEmpty, name + " draws nothing");
            // Inside a generous box around the 16-unit em: nothing drawn a line too high or low.
            Assert.True(geometry.Bounds.Top > -4 && geometry.Bounds.Bottom < 20, $"{name} is drawn at {geometry.Bounds}");
        }
    });

    [Fact]
    public void EveryGlyphExistsInTheWindows10FontToo() => StaTest.Run(() =>
    {
        var fallback = SymbolTable.FallbackFont;
        Assert.NotNull(fallback);
        foreach (var code in SymbolTable.GlyphCodes())
            Assert.True(fallback!.CharacterToGlyphMap.ContainsKey(code), $"U+{code:X4} is not in Segoe MDL2 Assets");
    });

    [Fact]
    public void SymbolIconRejectsAnUnknownName() => StaTest.Run(() =>
    {
        var icon = new SymbolIcon();
        _ = Assert.Throws<ArgumentException>(() => icon.Symbol = "no.such.symbol");
        icon.Symbol = "star.fill";
        Assert.Equal("star.fill", icon.Symbol);
    });
}
