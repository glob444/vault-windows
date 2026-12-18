#if DEBUG
using System.IO;
using System.Text;
using System.Text.Json;
using Vault.App.Platform;
using Vault.App.Tests.Support;
using Vault.Core;

namespace Vault.App.Tests.Model;

/// <summary>
/// The file of <c>--test-seed</c> (DisposableTestVault.swift has no Swift test). The test app reads it once,
/// from the temporary folder only, and removes it. No test here starts the test app or opens its vault.
/// </summary>
public sealed class DisposableTestVaultTests
{
    private const string Secret = "AQEBAQEBAQEBAQEBAQEBAQEBAQE=";

    private static string Seed(string login = "browser_test", string steamID = "76561198000000001", string secret = Secret,
        string? fields = null) =>
        $$"""{"login":"{{login}}","password":"seed-password","steamID":"{{steamID}}","sharedSecret":"{{secret}}"{{(fields is null ? "" : ",\"fields\":" + fields)}}}""";

    private static string Write(TempDirectory folder, string json, string name = "seed.json")
    {
        var path = folder.File(name);
        File.WriteAllText(path, json, new UTF8Encoding(false));
        return path;
    }

    [Fact]
    public void ASeedInTheTemporaryFolderBecomesTheBrowserTestAccountAndIsRemoved()
    {
        using var temp = new TempDirectory();
        // A field is decoded as Swift's Field: id and kind are required too.
        var path = Write(temp, Seed(fields: """[{"id":"11111111-2222-3333-4444-555555555555","label":"Phone number","value":"123","kind":"text"}]"""));

        var account = VaultModel.ReadTestSeed(path, temp.Path);

        Assert.Equal(("Browser test", "browser_test", "seed-password", "76561198000000001"),
            (account.DisplayName, account.Login, account.Password, account.SteamID));
        Assert.Equal((Secret, ""), (account.GuardSecrets?.SharedSecret, account.GuardSecrets?.IdentitySecret));
        Assert.Equal([("Phone number", "123")], account.Fields.Select(field => (field.Label, field.Value)));
        Assert.True(account.SteamDetailsOptions?.Enabled);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void ASeedWithoutFieldsAndARelativeOrDifferentlySpelledPathAreAccepted()
    {
        using var temp = new TempDirectory();
        var path = Write(temp, Seed());
        // The same file, spelled with another case and a detour; the temporary folder with a separator at its end.
        var detour = Path.Combine(temp.Path.ToUpperInvariant(), "sub", "..", "SEED.JSON");

        var account = VaultModel.ReadTestSeed(detour, temp.Path + Path.DirectorySeparatorChar);

        Assert.Empty(account.Fields);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void ASeedOutsideTheTemporaryFolderIsRefusedAndLeftAlone()
    {
        using var temp = new TempDirectory();
        using var elsewhere = new TempDirectory();
        var outside = Write(elsewhere, Seed());
        _ = Assert.Throws<UnauthorizedAccessException>(() => VaultModel.ReadTestSeed(outside, temp.Path));
        Assert.True(File.Exists(outside));

        // A folder whose name only begins like the temporary folder's is not inside it.
        var sibling = temp.Path + "-other";
        _ = Directory.CreateDirectory(sibling);
        try
        {
            var beside = Path.Combine(sibling, "seed.json");
            File.WriteAllText(beside, Seed());
            _ = Assert.Throws<UnauthorizedAccessException>(() => VaultModel.ReadTestSeed(beside, temp.Path));
            Assert.True(File.Exists(beside));
        }
        finally
        {
            Directory.Delete(sibling, recursive: true);
        }

        // A path that leaves the temporary folder through a link is judged by where it really is.
        var link = Path.Combine(temp.Path, "link");
        ModelTestFiles.CreateJunction(link, elsewhere.Path);
        try
        {
            _ = Assert.Throws<UnauthorizedAccessException>(() => VaultModel.ReadTestSeed(Path.Combine(link, "seed.json"), temp.Path));
            Assert.True(File.Exists(outside));
        }
        finally
        {
            Directory.Delete(link, recursive: false);
        }
    }

    [Fact]
    public void WhatIsNotASmallPlainFileIsRefusedAndLeftAlone()
    {
        using var temp = new TempDirectory();

        _ = Assert.Throws<UnauthorizedAccessException>(() => VaultModel.ReadTestSeed(temp.File("absent.json"), temp.Path));

        var folder = temp.File("folder.json");
        _ = Directory.CreateDirectory(folder);
        _ = Assert.Throws<UnauthorizedAccessException>(() => VaultModel.ReadTestSeed(folder, temp.Path));
        Assert.True(Directory.Exists(folder));

        // 65,536 bytes is too large; one byte less is read.
        var large = Write(temp, Seed() + new string(' ', 65536 - Seed().Length), "large.json");
        Assert.Equal(65536, new FileInfo(large).Length);
        _ = Assert.Throws<UnauthorizedAccessException>(() => VaultModel.ReadTestSeed(large, temp.Path));
        Assert.True(File.Exists(large));

        var largest = Write(temp, Seed() + new string(' ', 65535 - Seed().Length), "largest.json");
        Assert.Equal("browser_test", VaultModel.ReadTestSeed(largest, temp.Path).Login);
        Assert.False(File.Exists(largest));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"login":"browser_test","steamID":"76561198000000001","sharedSecret":"AQEBAQEBAQEBAQEBAQEBAQEBAQE="}""")]
    [InlineData("""{"login":"browser_test","password":"p","steamID":"76561198000000001","sharedSecret":"AQEBAQEBAQEBAQEBAQEBAQEBAQE=","fields":[{"label":"only a label"}]}""")]
    [InlineData("""{"login":"browser_test","password":"p","steamID":"76561198000000001","sharedSecret":"AQEBAQEBAQEBAQEBAQEBAQEBAQE=","fields":[{"label":"no id","value":"and no kind"}]}""")]
    public void ASeedThatDoesNotDecodeIsRefusedAndStillRemoved(string json)
    {
        using var temp = new TempDirectory();
        var path = Write(temp, json);
        _ = Assert.Throws<JsonException>(() => VaultModel.ReadTestSeed(path, temp.Path));
        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData("has space", "76561198000000001", Secret)]
    [InlineData("", "76561198000000001", Secret)]
    [InlineData("browser_test", "12345", Secret)]
    [InlineData("browser_test", "76561198000000001x", Secret)]
    [InlineData("browser_test", "76561198000000001", "")]
    [InlineData("browser_test", "76561198000000001", "not base64!")]
    public void ASeedWithAnInvalidAccountIsRefusedAndStillRemoved(string login, string steamID, string secret)
    {
        using var temp = new TempDirectory();
        var path = Write(temp, Seed(login, steamID, secret));
        _ = Assert.Throws<InvalidDataException>(() => VaultModel.ReadTestSeed(path, temp.Path));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void TheFieldsOfASeedAreLimitedInNumberAndLength()
    {
        using var temp = new TempDirectory();
        static string Fields(int count, int label, int value) =>
            "[" + string.Join(",", Enumerable.Range(0, count).Select(_ =>
                $$"""{"id":"{{Guid.NewGuid().UuidString()}}","label":"{{new string('l', label)}}","value":"{{new string('v', value)}}","kind":"text"}""")) + "]";

        // 50 fields at the limits are about 63 KiB: under the size limit of the file.
        var most = Write(temp, Seed(fields: Fields(50, 200, 1000)));
        Assert.Equal(50, VaultModel.ReadTestSeed(most, temp.Path).Fields.Count);
        var hundred = Write(temp, Seed(fields: Fields(100, 1, 1)));
        Assert.Equal(100, VaultModel.ReadTestSeed(hundred, temp.Path).Fields.Count);

        foreach (var fields in (string[])[Fields(101, 1, 1), Fields(1, 201, 1), Fields(1, 1, 1001)])
        {
            var path = Write(temp, Seed(fields: fields));
            _ = Assert.Throws<InvalidDataException>(() => VaultModel.ReadTestSeed(path, temp.Path));
            Assert.False(File.Exists(path));
        }

        // Lengths are counted in characters as a person sees them (Swift's String.count), not in UTF-16 units.
        var family = string.Concat(Enumerable.Repeat("\U0001F468\u200D\U0001F469\u200D\U0001F467", 200));
        var emoji = Write(temp, Seed(fields: $$"""[{"id":"11111111-2222-3333-4444-555555555555","label":"{{family}}","value":"v","kind":"text"}]"""));
        Assert.Equal(family, VaultModel.ReadTestSeed(emoji, temp.Path).Fields[0].Label);
    }

    /// <summary>The production app (and these tests, which are not the test app) gets the ordinary model: no test paths, no arguments read.</summary>
    [Fact]
    public void TheTestVaultIsOnlyForTheTestApp()
    {
        Assert.False(AppInfo.Current.IsTestApp);
        Assert.NotEqual(VaultStore.DefaultLocation().Directory, new TestVaultStorage(TestVaultStorage.DefaultRoot).Store.Directory);
        Assert.Equal("Vault Test", Path.GetFileName(TestVaultStorage.DefaultRoot));
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Path.GetDirectoryName(TestVaultStorage.DefaultRoot));
    }
}
#endif
