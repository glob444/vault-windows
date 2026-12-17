namespace Vault.Core.Tests;

// Port of Tests/VaultCoreTests/SteamGuardTests.swift.
/// <summary>
/// Vectors were produced with steam-totp (the engine's reference library)
/// from an invented 20-byte secret. No real account data is involved.
/// </summary>
public sealed class SteamGuardTests
{
    private readonly byte[] shared = SwiftBase64.Decode("AAECAwQFBgcICQoLDA0ODxAREhM=")!;
    private readonly byte[] identity = SwiftBase64.Decode("yMfGxcTDwsHAv769vLu6ubi3trU=")!;

    [Fact]
    public void TestCodeMatchesReference()
    {
        Assert.Equal("7MQGM", SteamGuard.Code(shared, 1_700_000_000));
        Assert.Equal("MQV58", SteamGuard.Code(shared, 1_700_000_029));
        Assert.Equal("MQV58", SteamGuard.Code(shared, 1_700_000_030));
        Assert.Equal("YFG53", SteamGuard.Code(shared, 0));
    }

    [Fact]
    public void TestBase64Entry()
    {
        Assert.Equal("7MQGM", SteamGuard.Code(sharedSecretBase64: "AAECAwQFBgcICQoLDA0ODxAREhM=", time: 1_700_000_000));
        Assert.Null(SteamGuard.Code(sharedSecretBase64: "not base64!", time: 0));
    }

    [Fact]
    public void TestSecondsRemaining()
    {
        Assert.Equal(20, SteamGuard.SecondsRemaining(1_700_000_020));
        Assert.Equal(1, SteamGuard.SecondsRemaining(1_700_000_039));
        Assert.Equal(30, SteamGuard.SecondsRemaining(1_700_000_040));
    }

    [Fact]
    public void TestConfirmationKeyMatchesReference()
    {
        Assert.Equal("GgM7FKNAmMRlh2qMP4FjCKizXg0=", SteamGuard.ConfirmationKey(identity, 1_700_000_000, "allow"));
        Assert.Equal("iFAehV1PaEut2Sb3UwCDrxPAAZg=", SteamGuard.ConfirmationKey(identity, 1_700_000_000, "conf"));
    }

    [Fact]
    public void TestDeviceID()
    {
        Assert.Equal("android:ca748b58-133d-73d0-adcd-109baa02c0fa", SteamGuard.DeviceID("76561198000000001"));
    }

    [Fact]
    public void TestMaFileParsingIsLenient()
    {
        const string numeric = """{"account_name":"sample","shared_secret":"AAECAwQFBgcICQoLDA0ODxAREhM=","identity_secret":"yMfGxcTDwsHAv769vLu6ubi3trU=","Session":{"SteamID":76561198000000001}}""";
        var m = MaFile.Parse(System.Text.Encoding.UTF8.GetBytes(numeric));
        Assert.Equal("sample", m.AccountName);
        Assert.Equal("76561198000000001", m.SteamID);

        const string stringy = """{"account_name":"sample","shared_secret":"a","identity_secret":"b","steamid":"76561198000000002"}""";
        Assert.Equal("76561198000000002", MaFile.Parse(System.Text.Encoding.UTF8.GetBytes(stringy)).SteamID);
    }
}
