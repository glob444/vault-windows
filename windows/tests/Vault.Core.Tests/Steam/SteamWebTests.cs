using System.Security.Cryptography;
using System.Text;

namespace Vault.Core.Tests;

/// <summary>Port of Tests/VaultCoreTests/SteamWebTests.swift.</summary>
public class SteamWebTests
{
    [Fact]
    public void TestProtobufRoundTrip()
    {
        var w = new ProtobufWriter();
        w.Varint(1, 300);
        w.Fixed64(2, 76561198000000001);
        w.String(3, "héllo");
        w.Bytes(4, new byte[] { 1, 2, 3 });
        var nested = new ProtobufWriter(); nested.Varint(1, 3); nested.String(2, "x");
        w.Message(5, nested); w.Message(5, nested);
        w.Bool(6, true);
        var r = new ProtobufReader(w.Data);
        Assert.Equal(300UL, r.UInt64(1));
        Assert.Equal(76561198000000001UL, r.UInt64(2));
        Assert.Equal("héllo", r.String(3));
        Assert.Equal(new byte[] { 1, 2, 3 }, r.Data(4));
        Assert.Equal(2, r.Messages(5).Count);
        Assert.Equal("x", r.Messages(5)[1].String(2));
        Assert.True(r.Bool(6));
        Assert.Null(r.UInt64(9));
        // Known encoding: field 1 varint 150 -> 08 96 01
        var k = new ProtobufWriter(); k.Varint(1, 150);
        Assert.Equal(new byte[] { 0x08, 0x96, 0x01 }, k.Data);
        // fixed32 float
        var f = new ProtobufReader(new byte[] { 0x1D, 0x00, 0x00, 0xA0, 0x40 });
        Assert.Equal(5.0f, f.Float(3));
        _ = Assert.Throws<ProtobufError>(() => new ProtobufReader(new byte[] { 0x0A, 0x05, 0x01 }));
    }

    /// <summary>
    /// Swift makes the key pair with Security.framework and reads n and e back out of its PKCS#1 export; here .NET
    /// makes the pair and exports the same RSAPublicKey DER, read with the same code.
    /// </summary>
    [Fact]
    public void TestRSAEncryptsWithHexKey()
    {
        using var priv = RSA.Create(2048);
        var der = priv.ExportRSAPublicKey();
        // PKCS#1 RSAPublicKey: SEQUENCE { INTEGER n, INTEGER e }
        var i = 0;
        int Len()
        {
            var b = der[i]; i += 1;
            if (b < 0x80) return b;
            var n = 0; for (var j = 0; j < (b & 0x7F); j++) { n = n << 8 | der[i]; i += 1; }
            return n;
        }
        Assert.Equal(0x30, der[i]); i += 1; _ = Len();
        Assert.Equal(0x02, der[i]); i += 1; var nl = Len(); var n = der[i..(i + nl)]; i += nl;
        Assert.Equal(0x02, der[i]); i += 1; var el = Len(); var e = der[i..(i + el)];
        static string Hex(byte[] d) => string.Concat(d.Select(b => b.ToString("x2")));
        var cipher = SteamRSA.EncryptPKCS1(Encoding.UTF8.GetBytes("s3cret pass"), modulusHex: Hex(n), exponentHex: Hex(e));
        Assert.Equal(256, cipher.Length);
        var plain = priv.Decrypt(cipher, RSAEncryptionPadding.Pkcs1);
        Assert.Equal("s3cret pass", Encoding.UTF8.GetString(plain));
    }

    [Fact]
    public void TestConfirmationKeyMatchesSteamTotp()
    {
        var secret = SwiftBase64.Decode("AAECAwQFBgcICQoLDA0ODxAREhMU")!;
        Assert.Equal("+DG/1Un4IQLxCSbXJx7blqbyeaI=", SteamGuard.ConfirmationKey(secret, time: 1_700_000_000, tag: "conf"));
        Assert.Equal("vifPm7tFKRT76KU8XYP+RoYINGA=", SteamGuard.ConfirmationKey(secret, time: 1_700_000_000, tag: "accept"));
        Assert.Equal("android:ca748b58-133d-73d0-adcd-109baa02c0fa", SteamGuard.DeviceID(steamID: "76561198000000001"));
    }

    [Fact]
    public void TestQueryEncodingAndCookies()
    {
        var s = new WebSession { SteamID = "76561198000000001", AccessToken = "eyJ.abc.def", RefreshToken = "r", SessionID = "0123456789abcdef01234567" };
        var c = new SteamConfirmations(s, SwiftBase64.Decode("AAECAwQFBgcICQoLDA0ODxAREhMU")!, deviceID: "android:ca748b58-133d-73d0-adcd-109baa02c0fa");
        var q = SteamHTTP.FormEncode(c.QueryItems(tag: "conf", time: 1_700_000_000));
        Assert.Equal("p=android%3Aca748b58-133d-73d0-adcd-109baa02c0fa&a=76561198000000001&k=%2BDG%2F1Un4IQLxCSbXJx7blqbyeaI%3D&t=1700000000&m=react&tag=conf", q);
        Assert.StartsWith("steamLoginSecure=76561198000000001%7C%7CeyJ.abc.def; sessionid=0123456789abcdef01234567; mobileClient=android;", s.CookieHeader, StringComparison.Ordinal);
    }

    [Fact]
    public void TestWebsiteCookiesOmitMobileFlagsAndKeepExistingMobileDefault()
    {
        var session = new WebSession { SteamID = "76561198000000001", AccessToken = "SYNTHETIC-ACCESS", RefreshToken = "SYNTHETIC-REFRESH", SessionID = "0123456789abcdef01234567" };
        var website = "steamLoginSecure=76561198000000001%7C%7CSYNTHETIC-ACCESS; sessionid=0123456789abcdef01234567; Steam_Language=english";
        Assert.Equal(website, session.CookieHeaderFor(mobile: false));
        Assert.Equal(session.CookieHeaderFor(mobile: true), session.CookieHeader);
        Assert.Contains("; mobileClient=android; mobileClientVersion=777777 3.6.4;", session.CookieHeader, StringComparison.Ordinal);
        Assert.DoesNotContain("mobileClient", session.CookieHeaderFor(mobile: false), StringComparison.Ordinal);
        Assert.DoesNotContain("SYNTHETIC-REFRESH", session.CookieHeader, StringComparison.Ordinal);
    }

    [Fact]
    public void TestJWTExpiryAndSubject()
    {
        // {"iss":"steam","sub":"76561198000000001","exp":1900000000}
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"iss":"steam","sub":"76561198000000001","exp":1900000000}"""))
            .Replace("=", "").Replace("+", "-").Replace("/", "_");
        var token = $"eyJ0eXAiOiJKV1QifQ.{payload}.sig";
        Assert.Equal("76561198000000001", JWT.Subject(token));
        Assert.Equal(SwiftDate.FromUnixSeconds(1_900_000_000), JWT.Expiry(token));
        var s = new WebSession { SteamID = "1", AccessToken = token, RefreshToken = token };
        Assert.False(s.RefreshTokenExpired);
        Assert.False(s.AccessTokenStale);
        var old = new WebSession { SteamID = "1", AccessToken = token, RefreshToken = token, AccessTokenSetAt = DateTimeOffset.UtcNow.AddSeconds(-3600) };
        Assert.True(old.AccessTokenStale);
        Assert.True(new WebSession { SteamID = "1", AccessToken = "bad", RefreshToken = "bad" }.RefreshTokenExpired);
    }

    [Fact]
    public void TestConfirmationListParsing()
    {
        var json = """
            {"success":true,"conf":[
              {"type":2,"type_name":"Trade Offer","id":"15000000001","creator_id":"7000000001","nonce":"12345678901234567890",
               "creation_time":1700000000,"cancel":"Cancel","accept":"Accept","icon":"https://x/y.jpg","multi":false,
               "headline":"Partner Name","summary":["You will give up your Mann Co. Key","You will receive 60 Refined Metal"]},
              {"type":3,"id":15000000002,"nonce":222,"creator_id":9,"headline":"Sell - Key","summary":[]}
            ]}
            """;
        var list = Confirmation.ParseList(Encoding.UTF8.GetBytes(json));
        Assert.Equal(2, list.Count);
        Assert.Equal(ConfirmationKind.Trade, list[0].Kind);
        Assert.Equal("15000000001", list[0].Id);
        Assert.Equal("12345678901234567890", list[0].Nonce);
        Assert.Equal("7000000001", list[0].CreatorID);
        Assert.Equal(2, list[0].Summary.Count);
        Assert.Equal(SwiftDate.FromUnixSeconds(1_700_000_000), list[0].CreationTime);
        Assert.Equal(ConfirmationKind.MarketListing, list[1].Kind);
        Assert.Equal("15000000002", list[1].Id);
        Assert.Equal("222", list[1].Nonce);
        Assert.Equal(SteamWebError.SessionExpired,
            Assert.Throws<SteamWebError>(() => Confirmation.ParseList("""{"success":false,"needauth":true}"""u8)));
        Assert.Equal(SteamWebError.Steam("Oops"),
            Assert.Throws<SteamWebError>(() => Confirmation.ParseList("""{"success":false,"message":"Oops"}"""u8)));
    }

    [Fact]
    public void TestAccountWithoutSessionStillDecodes()
    {
        // Documents saved before webSession existed must still open.
        var json = """{"id":"6F9619FF-8B86-D011-B42D-00C04FC964FF","displayName":"A","login":"a","password":"","archived":false,"agentVisible":false,"fields":[],"notes":"","attachments":[],"createdAt":0,"updatedAt":0}""";
        var a = VaultJson.Decode<Account>(json);
        Assert.Null(a.WebSession);
    }
}
