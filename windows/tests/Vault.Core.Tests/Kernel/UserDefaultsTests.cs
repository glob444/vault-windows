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

public sealed class VaultJsonSwiftLeniencyTests
{
    private sealed record Sample
    {
        [System.Text.Json.Serialization.JsonPropertyName("count")] public required int Count { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("big")] public ulong? Big { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("limit"), SwiftDefault] public int Limit { get; init; } = 7;
        [System.Text.Json.Serialization.JsonPropertyName("name"), SwiftDefault] public string Name { get; init; } = "none";
        [System.Text.Json.Serialization.JsonPropertyName("flag"), SwiftDefault] public bool Flag { get; init; } = true;
        [System.Text.Json.Serialization.JsonPropertyName("items"), SwiftDefault] public ValueList<string> Items { get; init; } = ["x"];
    }

    [Fact]
    public void WholeNumbersInAnyNotationDecodeAsIntegers()
    {
        Assert.Equal(1, VaultJson.Decode<Sample>("{\"count\":1.0}").Count);
        Assert.Equal(1000, VaultJson.Decode<Sample>("{\"count\":1e3}").Count);
        Assert.Equal(-2, VaultJson.Decode<Sample>("{\"count\":-2.000}").Count);
        Assert.Equal(ulong.MaxValue, VaultJson.Decode<Sample>("{\"count\":0,\"big\":18446744073709551615}").Big);
        Assert.Equal(int.MinValue, VaultJson.Decode<Sample>("{\"count\":-2147483648}").Count);
        foreach (var bad in new[] { "1.5", "2147483648", "-2147483649", "1e10", "\"1\"", "true", "null", "1e400" })
        {
            Assert.Throws<System.Text.Json.JsonException>(() => VaultJson.Decode<Sample>("{\"count\":" + bad + "}"));
        }
        Assert.Throws<System.Text.Json.JsonException>(() => VaultJson.Decode<Sample>("{\"count\":0,\"big\":-1}"));
        Assert.Throws<System.Text.Json.JsonException>(() => VaultJson.Decode<Sample>("{\"count\":0,\"big\":18446744073709551616}"));
        Assert.Equal("{\"count\":-5,\"flag\":true,\"items\":[\"x\"],\"limit\":7,\"name\":\"none\"}", VaultJson.EncodeToString(new Sample { Count = -5 }, sortedKeys: true));
    }

    [Fact]
    public void AnExplicitNullKeepsTheSwiftDefault()
    {
        var value = VaultJson.Decode<Sample>("{\"count\":1,\"limit\":null,\"name\":null,\"flag\":null,\"items\":null}");
        Assert.Equal(new Sample { Count = 1 }, value);
        var set = VaultJson.Decode<Sample>("{\"count\":1,\"limit\":0,\"name\":\"\",\"flag\":false,\"items\":[]}");
        Assert.Equal(new Sample { Count = 1, Limit = 0, Name = "", Flag = false, Items = [] }, set);
        // A null on one property must not leak into the next one.
        var mixed = VaultJson.Decode<Sample>("{\"limit\":null,\"count\":3,\"flag\":false}");
        Assert.Equal(new Sample { Count = 3, Flag = false }, mixed);
        Assert.Throws<System.Text.Json.JsonException>(() => VaultJson.Decode<Sample>("{\"count\":null}"));
        Assert.Throws<System.Text.Json.JsonException>(() => VaultJson.Decode<Sample>("{\"count\":1,\"limit\":\"x\"}"));
    }

    [Fact]
    public void NullElementsAreRejected()
    {
        Assert.Throws<System.Text.Json.JsonException>(() => VaultJson.Decode<ValueList<string>>("[null]"));
        Assert.Throws<System.Text.Json.JsonException>(() => VaultJson.Decode<ValueList<Sample>>("[null]"));
        Assert.Throws<System.Text.Json.JsonException>(() => VaultJson.Decode<ValueDictionary<string, string>>("{\"a\":null}"));
    }
}

public sealed class SwiftTrimTests
{
    [Fact]
    public void TrimsWhatFoundationTrimsAndNothingElse()
    {
        Assert.Equal("a b", " \t\r\n\u000B\u000C\u0085\u00A0\u2028\u2029\u3000a b\u2003\n".TrimmingWhitespaceAndNewlines());
        Assert.Equal("\u001Ca\u001F", " \u001Ca\u001F ".TrimmingWhitespaceAndNewlines());
        Assert.Equal("\uFEFFa", "\uFEFFa".TrimmingWhitespaceAndNewlines());
        Assert.Equal("", " \n ".TrimmingWhitespaceAndNewlines());
        Assert.Equal("", "".TrimmingWhitespaceAndNewlines());
    }
}
