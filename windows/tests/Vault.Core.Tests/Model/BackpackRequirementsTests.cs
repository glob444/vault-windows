namespace Vault.Core.Tests;

// Port of Tests/VaultCoreTests/BackpackRequirementsTests.swift.
public sealed class BackpackRequirementsTests
{
    private static Account Complete => new()
    {
        DisplayName = "Sample", Login = "sample", Password = "private-password", SteamID = "76561198000000000",
        GuardSecrets = new GuardSecrets { SharedSecret = Convert.ToBase64String(Enumerable.Repeat((byte)1, 20).ToArray()), IdentitySecret = "" },
    };

    [Fact]
    public void TestOnlyAbsentFieldsAreReportedMissing()
    {
        var account = Complete with { Password = "", GuardSecrets = null };
        var result = new BackpackRequirements(account);
        Assert.Equal(["Password", "Steam Guard"], result.Missing);
        Assert.Equal(["Login", "SteamID64"], result.Available);
        Assert.True(result.Invalid.IsEmpty);
        Assert.False(result.Ready);
    }

    [Fact]
    public void TestInvalidAndEmptyValuesAreDistinguished()
    {
        var account = Complete with { SteamID = "123" };
        account = account with { GuardSecrets = account.GuardSecrets! with { SharedSecret = "not base64!" } };
        var result = new BackpackRequirements(account);
        Assert.Equal(["SteamID64", "Steam Guard"], result.Invalid);
        Assert.True(result.Missing.IsEmpty);
        account = account with { GuardSecrets = account.GuardSecrets! with { SharedSecret = "" }, Login = "   " };
        result = new BackpackRequirements(account);
        Assert.Equal(["Login", "Steam Guard"], result.Missing);
        Assert.False(result.Ready);
    }

    [Fact]
    public void TestReadyDoesNotExposeSecretsAndDoesNotRequireIdentitySecret()
    {
        var result = new BackpackRequirements(Complete);
        Assert.True(result.Ready);
        Assert.Equal(["Login", "Password", "SteamID64", "Steam Guard"], result.Available);
        Assert.Equal("", result.IssueSummary);
        Assert.DoesNotContain(Complete.Password, result.AvailableSummary, StringComparison.Ordinal);
        Assert.DoesNotContain(Complete.GuardSecrets!.SharedSecret, result.AvailableSummary, StringComparison.Ordinal);
    }

    [Fact]
    public void TestMissingHelperPreventsReadyEvenWithCompleteAccount()
    {
        var result = new BackpackRequirements(Complete, helperAvailable: false);
        Assert.Equal(["TF2 connection helper"], result.Missing);
        Assert.False(result.Ready);
    }
}
