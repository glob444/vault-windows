namespace Vault.Core.Tests;

// Port of Tests/VaultCoreTests/TradeHoldTests.swift.
public sealed class TradeHoldTests
{
    private readonly DateTimeOffset now = SwiftDate.FromUnixSeconds(1_800_000_000);
    private const string Secret = "AAECAwQFBgcICQoLDA0ODxAREhM=";

    private static Account MakeAccount(string? serverTime = null, DateTimeOffset? stamped = null, bool guarded = true)
    {
        var json = serverTime is null ? null : $$"""{"account_name":"alpha","shared_secret":"{{Secret}}","server_time":{{serverTime}}}""";
        return new Account
        {
            DisplayName = "Alpha", Login = "alpha",
            GuardSecrets = guarded ? new GuardSecrets { SharedSecret = Secret, IdentitySecret = Secret, MaFileJSON = json } : null,
            GuardAddedAt = stamped,
        };
    }

    [Fact]
    public void TestServerTimeAcceptsNumbersAndStringsAndRejectsJunk()
    {
        var linked = SwiftDate.FromUnixSeconds(1_799_000_000);
        Assert.Equal(linked, TradeHold.ServerTime("""{"server_time":1799000000}""", now));
        Assert.Equal(linked, TradeHold.ServerTime("""{"server_time":"1799000000"}""", now));
        Assert.Null(TradeHold.ServerTime("""{"server_time":true}""", now));
        Assert.Null(TradeHold.ServerTime("""{"server_time":0}""", now));
        Assert.Null(TradeHold.ServerTime("""{"server_time":"soon"}""", now));
        Assert.Null(TradeHold.ServerTime("""{"account_name":"alpha"}""", now));
        Assert.Null(TradeHold.ServerTime("not json", now));
        // A link time days ahead of this PC's clock would never count down.
        Assert.Null(TradeHold.ServerTime("""{"server_time":1800500000}""", now));
    }

    [Fact]
    public void TestStartUsesTheLaterOfStampAndMaFileAndNeedsGuard()
    {
        var linked = SwiftDate.FromUnixSeconds(1_799_000_000);
        var stamped = SwiftDate.FromUnixSeconds(1_799_500_000);
        Assert.Equal(linked, TradeHold.Start(MakeAccount(serverTime: "1799000000"), now));
        Assert.Equal(stamped, TradeHold.Start(MakeAccount(stamped: stamped), now));
        Assert.Equal(stamped, TradeHold.Start(MakeAccount(serverTime: "1799000000", stamped: stamped), now));
        // A replaced maFile linked after an old stamp wins.
        Assert.Equal(linked, TradeHold.Start(MakeAccount(serverTime: "1799000000", stamped: SwiftDate.FromUnixSeconds(1_700_000_000)), now));
        Assert.Null(TradeHold.Start(MakeAccount(), now));
        Assert.Null(TradeHold.Start(MakeAccount(stamped: stamped, guarded: false), now));
        Assert.Single(TradeHold.Starts([MakeAccount(), MakeAccount(stamped: stamped)], now));
    }

    [Fact]
    public void TestRemainingEndsAfterFifteenDaysAndLabelsRoundUp()
    {
        var start = now;
        Assert.Equal(15 * 86_400, TradeHold.Remaining(start, now));
        Assert.Null(TradeHold.Remaining(start, now.AddSeconds(15 * 86_400)));
        Assert.Null(TradeHold.Remaining(start.AddSeconds(-16 * 86_400), now));
        Assert.Equal("14d", TradeHold.ShortLabel(14 * 86_400));
        Assert.Equal("14d", TradeHold.ShortLabel(13.2 * 86_400));
        Assert.Equal("1d", TradeHold.ShortLabel(86_400));
        Assert.Equal("5h", TradeHold.ShortLabel(4.5 * 3_600));
        Assert.Equal("12m", TradeHold.ShortLabel(12 * 60));
        Assert.Equal("1m", TradeHold.ShortLabel(20));
    }

    [Fact]
    public void TestAccountsSavedBeforeTheStampStillDecode()
    {
        var json = VaultJson.ParseObject(VaultJson.Encode(MakeAccount(stamped: now)));
        Assert.NotNull(json);
        Assert.True(json.Remove("guardAddedAt"));
        var older = VaultJson.Decode<Account>(VaultJson.Serialize(json));
        Assert.Null(older.GuardAddedAt);
        Assert.Equal("alpha", older.Login);
        Assert.Equal(now, VaultJson.Decode<Account>(VaultJson.Encode(MakeAccount(stamped: now))).GuardAddedAt);
    }
}
