using Vault.Core;
using Xunit;

namespace Vault.Core.Tests;

public sealed class UserDefaultsTests
{
    [Fact]
    public void MissingKeysReadAsFoundationDefaults()
    {
        var defaults = new UserDefaults();
        Assert.Null(defaults.Data("a"));
        Assert.Null(defaults.String("a"));
        Assert.Equal(0, defaults.Double("a"));
        Assert.Equal(0, defaults.Integer("a"));
        Assert.False(defaults.Bool("a"));
        Assert.False(defaults.HasValue("a"));
    }

    [Fact]
    public void ValuesSurviveAReloadFromTheFile()
    {
        using var folder = new TempDirectory();
        var path = Path.Combine(folder.Path, "nested", "preferences.json");
        var defaults = new UserDefaults(path);
        defaults.Set(new byte[] { 1, 2, 255 }, "bytes");
        defaults.Set("C:\\Program Files\\x.exe", "text");
        defaults.Set(312.5, "width");
        defaults.Set(true, "flag");
        defaults.Set(7, "count");
        defaults.Set("gone", "removed");
        defaults.RemoveObject("removed");

        var reloaded = new UserDefaults(path);
        Assert.Equal(new byte[] { 1, 2, 255 }, reloaded.Data("bytes"));
        Assert.Equal("C:\\Program Files\\x.exe", reloaded.String("text"));
        Assert.Equal(312.5, reloaded.Double("width"));
        Assert.True(reloaded.Bool("flag"));
        Assert.Equal(7, reloaded.Integer("count"));
        Assert.False(reloaded.HasValue("removed"));
        Assert.Null(reloaded.String("bytes"));
        Assert.Null(reloaded.Data("text"));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.new"));
    }

    [Fact]
    public void ACorruptFileReadsAsEmptyAndIsReplacedOnTheNextWrite()
    {
        using var folder = new TempDirectory();
        var path = Path.Combine(folder.Path, "preferences.json");
        File.WriteAllText(path, "{ not json");
        var defaults = new UserDefaults(path);
        Assert.False(defaults.HasValue("a"));
        defaults.Set("b", "a");
        Assert.Equal("b", new UserDefaults(path).String("a"));
    }

    [Fact]
    public void AttachKeepsValuesSetBeforeIt()
    {
        using var folder = new TempDirectory();
        var path = Path.Combine(folder.Path, "preferences.json");
        new UserDefaults(path).Set("file", "both");
        new UserDefaults(path).Set("file", "onlyFile");
        var defaults = new UserDefaults();
        defaults.Set("memory", "both");
        defaults.Attach(path);
        Assert.Equal("memory", defaults.String("both"));
        Assert.Equal("file", defaults.String("onlyFile"));
    }
}

public sealed class ValueSetTests
{
    private enum Color { Red, Green }

    [Fact]
    public void EqualityIgnoresOrderAndRepeats()
    {
        ValueSet<string> a = ["x", "y", "x"];
        ValueSet<string> b = ["y", "x"];
        Assert.Equal(2, a.Count);
        Assert.Equal(a, b);
        Assert.True(a == b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.NotEqual(a, b.Insert("z"));
        Assert.Same(a, a.Insert("x"));
        Assert.Same(a, a.Remove("q"));
        Assert.Equal(["y"], a.Remove("x"));
        Assert.Equal(ValueSet<string>.Empty, a.Subtracting(b));
        Assert.Equal(["x"], a.Intersection(["x", "q"]));
        Assert.Equal(["x", "y", "q"], a.Union(["q"]));
    }

    [Fact]
    public void EncodesAsAnArrayAndDecodingDropsRepeats()
    {
        Assert.Equal("[\"x\",\"y\"]", VaultJson.EncodeToString<ValueSet<string>>(["x", "y"]));
        Assert.Equal(["a", "b"], VaultJson.Decode<ValueSet<string>>("[\"b\",\"a\",\"b\"]"));
        Assert.Equal([Color.Green], VaultJson.Decode<ValueSet<Color>>("[\"green\"]"));
        Assert.Throws<System.Text.Json.JsonException>(() => VaultJson.Decode<ValueSet<string>>("[null]"));
        Assert.Throws<System.Text.Json.JsonException>(() => VaultJson.Decode<ValueSet<string>>("{}"));
    }
}
