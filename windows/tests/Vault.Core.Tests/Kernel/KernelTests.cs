using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Vault.Core.Tests;

public enum SampleKind { Text, Secret, GuardCode, [RawValue("ma_file")] MaFile }

[IntRawValue] public enum SampleLevel { Low = 1, High = 5 }

public sealed record SampleInner
{
    [JsonPropertyName("id")] public required Guid Id { get; init; }
    [JsonPropertyName("kind")] public SampleKind Kind { get; init; } = SampleKind.Text;
}

public sealed record SampleDocument
{
    [JsonPropertyName("version")] public int Version { get; init; } = 1;
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("note")] public string? Note { get; init; }
    [JsonPropertyName("at")] public DateTimeOffset At { get; init; }
    [JsonPropertyName("items")] public ValueList<SampleInner> Items { get; init; } = [];
    [JsonPropertyName("ports")] public ValueDictionary<string, int> Ports { get; init; } = ValueDictionary<string, int>.Empty;
    [JsonPropertyName("key")] public ValueBytes? Key { get; init; }
    [JsonPropertyName("level")] public SampleLevel Level { get; init; } = SampleLevel.Low;
    [JsonPropertyName("destination"), SwiftDefault] public string Destination { get; init; } = "cargo";
    [JsonIgnore] public bool HasNote => Note is not null;
}

public sealed record Unannotated { public string Name { get; init; } = ""; }

public class KernelTests
{
    private static readonly Guid Id = Guid.Parse("e621e1f8-c36c-495a-93fc-0c247a3e6e5f");
    private static readonly DateTimeOffset At = new(2026, 1, 2, 3, 4, 5, 678, TimeSpan.Zero);

    private static SampleDocument Sample() => new()
    {
        Name = "a/b \"q\" é\n", At = At, Items = [new SampleInner { Id = Id, Kind = SampleKind.GuardCode }],
        Ports = new Dictionary<string, int> { ["b"] = 2, ["a"] = 1 }.ToValueDictionary(), Key = new ValueBytes([1, 2, 3]), Level = SampleLevel.High,
    };

    [Fact]
    public void EncodesTheWaySwiftDoes()
    {
        var json = VaultJson.EncodeToString(Sample(), JsonDateStrategy.Iso8601, sortedKeys: true);
        Assert.Equal(
            "{\"at\":\"2026-01-02T03:04:05Z\",\"destination\":\"cargo\",\"items\":[{\"id\":\"E621E1F8-C36C-495A-93FC-0C247A3E6E5F\",\"kind\":\"guardCode\"}]," +
            "\"key\":\"AQID\",\"level\":5,\"name\":\"a\\/b \\\"q\\\" é\\n\",\"ports\":{\"a\":1,\"b\":2},\"version\":1}", json);
        Assert.Contains("\"a/b", VaultJson.EncodeToString(Sample(), withoutEscapingSlashes: true));
        Assert.Equal("{\n  \"kind\" : \"ma_file\",\n  \"n\" : [\n\n  ],\n  \"o\" : {\n\n  }\n}",
            VaultJson.SerializeToString(new JsonObject { ["o"] = new JsonObject(), ["kind"] = SampleKind.MaFile.RawValue(), ["n"] = new JsonArray() }, sortedKeys: true, prettyPrinted: true));
    }

    [Fact]
    public void RoundTripsWithValueEquality()
    {
        var original = Sample();
        var decoded = VaultJson.Decode<SampleDocument>(VaultJson.Encode(original, JsonDateStrategy.Iso8601), JsonDateStrategy.Iso8601);
        // ISO 8601 keeps whole seconds, exactly as Swift's .iso8601 strategy does.
        Assert.Equal(original with { At = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero) }, decoded);
        Assert.NotEqual(original, decoded);
        var deferred = VaultJson.Decode<SampleDocument>(VaultJson.Encode(original));
        Assert.Equal(original, deferred);
        Assert.Equal(original.GetHashCode(), deferred.GetHashCode());
        Assert.Contains("\"at\":" + (At - SwiftDate.ReferenceDate).TotalSeconds.ToString("R", System.Globalization.CultureInfo.InvariantCulture), VaultJson.EncodeToString(original));
    }

    [Fact]
    public void DecodingIsAsStrictAsSwift()
    {
        const string valid = "{\"version\":1,\"name\":\"n\",\"at\":\"2026-01-02T03:04:05Z\",\"items\":[],\"ports\":{},\"level\":1,\"unknown\":true}";
        var decoded = VaultJson.Decode<SampleDocument>(valid, JsonDateStrategy.Iso8601);
        Assert.Equal("cargo", decoded.Destination); // [SwiftDefault]: decodeIfPresent ?? default
        Assert.Null(decoded.Note);
        // A missing non-optional key fails even though the C# property has an initializer.
        Assert.Throws<JsonException>(() => VaultJson.Decode<SampleDocument>(valid.Replace("\"version\":1,", ""), JsonDateStrategy.Iso8601));
        Assert.Throws<JsonException>(() => VaultJson.Decode<SampleDocument>(valid.Replace("\"items\":[],", ""), JsonDateStrategy.Iso8601));
        Assert.Throws<JsonException>(() => VaultJson.Decode<SampleDocument>(valid.Replace("\"n\"", "null"), JsonDateStrategy.Iso8601));
        Assert.Throws<JsonException>(() => VaultJson.Decode<SampleDocument>(valid.Replace("05Z", "05.123Z"), JsonDateStrategy.Iso8601));
        Assert.Throws<JsonException>(() => VaultJson.Decode<SampleDocument>(valid.Replace("\"level\":1", "\"level\":2"), JsonDateStrategy.Iso8601));
        Assert.Throws<JsonException>(() => VaultJson.Decode<SampleDocument>(valid.Replace("\"level\":1", "\"level\":\"low\""), JsonDateStrategy.Iso8601));
        Assert.Throws<JsonException>(() => VaultJson.Decode<SampleDocument>(valid.Replace("\"version\":1", "\"version\":\"1\""), JsonDateStrategy.Iso8601));
        Assert.Throws<JsonException>(() => VaultJson.Decode<SampleInner>("{\"id\":\"e621e1f8c36c495a93fc0c247a3e6e5f\",\"kind\":\"text\"}"));
        Assert.Throws<JsonException>(() => VaultJson.Decode<SampleInner>("{\"id\":\"E621E1F8-C36C-495A-93FC-0C247A3E6E5F\",\"kind\":\"Text\"}"));
        Assert.Equal(Id, VaultJson.Decode<SampleInner>("\ufeff{\"id\":\"e621e1f8-c36c-495a-93fc-0c247a3e6e5f\",\"kind\":\"ma_file\"}").Id);
        Assert.Throws<JsonException>(() => VaultJson.Decode<SampleDocument>("null"));
        // Missing annotations are a programming error, not a decoding failure.
        _ = Assert.Throws<VaultJsonContractException>(() => VaultJson.Encode(new Unannotated()));
        _ = Assert.Throws<VaultJsonContractException>(() => VaultJson.Decode<Unannotated>("{}"));
    }

    [Fact]
    public void ParsesLikeJsonSerialization()
    {
        Assert.Equal(2, VaultJson.ParseObject("{\"a\":1,\"a\":2}")!["a"]!.GetValue<int>());
        Assert.Null(VaultJson.ParseObject("[1]"));
        Assert.Null(VaultJson.ParseObject("{\"a\":1,}"));
        Assert.Throws<JsonException>(() => VaultJson.Parse("1"));
        Assert.Equal(1, VaultJson.Parse("1", allowFragments: true)!.GetValue<int>());
        Assert.Equal("x", VaultJson.ParseObject(Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("{\"a\":\"x\"}")).ToArray())!["a"]!.GetValue<string>());
        Assert.Equal("{\"a\":1.50,\"b\":null,\"c\":\"\\u0001\\u007f\"}", VaultJson.SerializeToString(VaultJson.Parse("{ \"a\": 1.50, \"b\": null, \"c\": \"\\u0001\\u007f\" }")));
    }

    [Fact]
    public void SortsKeysInBothFoundationOrders()
    {
        var node = new JsonObject { ["grantID"] = 1, ["grantedAt"] = 2, ["item10"] = 3, ["item9"] = 4, ["Zeta"] = 5, ["alpha"] = 6 };
        Assert.Equal("{\"Zeta\":5,\"alpha\":6,\"grantID\":1,\"grantedAt\":2,\"item10\":3,\"item9\":4}", VaultJson.SerializeToString(node, sortedKeys: true));
        Assert.Equal("{\"alpha\":6,\"grantedAt\":2,\"grantID\":1,\"item9\":4,\"item10\":3,\"Zeta\":5}",
            VaultJson.SerializeToString(node, sortedKeys: true, keyOrder: JsonKeyOrder.LegacyFoundation));
    }

    [Fact]
    public void ValueCollectionsBehaveLikeSwiftValues()
    {
        ValueList<int> list = [1, 2, 3];
        var changed = list.Add(4).SetItem(0, 9).RemoveAll(x => x == 2).Insert(1, 7);
        Assert.Equal([1, 2, 3], list);
        Assert.Equal([9, 7, 3, 4], changed);
        Assert.True(list == ValueList.Create<int>([1, 2, 3]));
        Assert.Equal(1, list.FirstIndex(x => x == 2));
        Assert.Equal(-1, list.FirstIndex(x => x == 5));
        Assert.Same(list, list.RemoveAll(x => x > 5));
        Assert.Equal([1, 20, 3], list.Replace(x => x == 2, x => x * 10));
        Assert.Empty(ValueList<string>.Empty);

        var first = new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 }.ToValueDictionary();
        var second = new Dictionary<string, int> { ["b"] = 2, ["a"] = 1 }.ToValueDictionary();
        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
        Assert.NotEqual(first, first.SetItem("a", 3));
        Assert.Equal(1, first["a"]);
        Assert.Equal(0, first.Get("missing"));
        Assert.Null(new Dictionary<string, string>().ToValueDictionary().Get("missing"));
        Assert.False(first.Remove("a").ContainsKey("a"));
        Assert.Equal(new ValueBytes([1, 2]), new ValueBytes([1, 2]));
        Assert.DoesNotContain("1", new ValueBytes([1, 2]).ToString()[13..15]);
    }

    [Fact]
    public void StrictParsersMatchSwift()
    {
        Assert.Equal(5, SwiftNumber.ParseInt("+5"));
        Assert.Equal(-5, SwiftNumber.ParseInt("-5"));
        foreach (var bad in new[] { " 5", "5 ", "", "+", "1,000", "1.0", "٥", "99999999999" }) Assert.Null(SwiftNumber.ParseInt(bad));
        Assert.Equal(99999999999, SwiftNumber.ParseInt64("99999999999"));
        Assert.Equal(new byte[] { 1, 2, 3 }, SwiftBase64.Decode("AQID"));
        foreach (var bad in new[] { "AQID\n", "AQI", " AQID", "AQ-D", "A===" }) Assert.Null(SwiftBase64.Decode(bad));
        Assert.Equal(new byte[] { 1 }, SwiftBase64.Decode("AQ=="u8));
        Assert.Equal(Id, SwiftUuid.Parse("E621E1F8-C36C-495A-93FC-0C247A3E6E5F"));
        Assert.Null(SwiftUuid.Parse("{E621E1F8-C36C-495A-93FC-0C247A3E6E5F}"));
        Assert.Equal("E621E1F8-C36C-495A-93FC-0C247A3E6E5F", Id.UuidString());
        Assert.Equal("2026-01-02T03:04:05Z", SwiftDate.Iso8601(At));
        Assert.Equal("2026-01-02T03:04:05.678Z", SwiftDate.Iso8601Fractional(At));
        Assert.Equal(At, SwiftDate.ParseIso8601Fractional("2026-01-02T03:04:05.678Z"));
        Assert.Null(SwiftDate.ParseIso8601Fractional("2026-01-02T03:04:05Z"));
        Assert.Equal(At.AddMilliseconds(-678), SwiftDate.ParseIso8601("2026-01-02T05:04:05+02:00"));
        Assert.Equal(At.AddMilliseconds(-678), SwiftDate.ParseIso8601("2026-01-02T05:04:05+0200"));
        Assert.Null(SwiftDate.ParseIso8601("2026-01-02 03:04:05Z"));
        Assert.Equal("a%20b%2F%C3%A9~", SwiftString.AddingPercentEncoding("a b/é~", SwiftString.IsUrlUnreserved));
        Assert.Equal(System.Globalization.CultureInfo.InvariantCulture, System.Globalization.CultureInfo.CurrentCulture);
    }

    [Fact]
    public void ChaChaPolyMatchesRfc8439AndBothImplementationsAgree()
    {
        // RFC 8439 section 2.8.2.
        using var key = new SymmetricKey(Convert.FromHexString("808182838485868788898a8b8c8d8e8f909192939495969798999a9b9c9d9e9f"));
        var nonce = Convert.FromHexString("070000004041424344454647");
        var aad = Convert.FromHexString("50515253c0c1c2c3c4c5c6c7");
        var plaintext = Encoding.ASCII.GetBytes("Ladies and Gentlemen of the class of '99: If I could offer you only one tip for the future, sunscreen would be it.");
        const string expectedTag = "1ae10b594f09e26a7e902ecbd0600691";
        foreach (var managed in new[] { false, true })
        {
            ChaChaPoly.ForceManagedImplementation = managed;
            try
            {
                var sealedBox = ChaChaPoly.Seal(plaintext, key, aad, nonce);
                Assert.Equal(nonce, sealedBox[..12]);
                Assert.Equal("d31a8d34648e60db7b86afbc53ef7ec2", Convert.ToHexStringLower(sealedBox.AsSpan(12, 16)));
                Assert.Equal(expectedTag, Convert.ToHexStringLower(sealedBox.AsSpan(sealedBox.Length - 16)));
                Assert.Equal(plaintext, ChaChaPoly.Open(sealedBox, key, aad));
                sealedBox[20] ^= 1;
                _ = Assert.ThrowsAny<CryptographicException>(() => ChaChaPoly.Open(sealedBox, key, aad));
                _ = Assert.ThrowsAny<CryptographicException>(() => ChaChaPoly.Open(new byte[27], key));
                Assert.NotEqual(ChaChaPoly.Seal(plaintext, key), ChaChaPoly.Seal(plaintext, key));
            }
            finally { ChaChaPoly.ForceManagedImplementation = false; }
        }
        using var other = SymmetricKey.Generate();
        _ = Assert.ThrowsAny<CryptographicException>(() => ChaChaPoly.Open(ChaChaPoly.Seal(plaintext, key), other));
    }

    [Fact]
    public async Task ActorContextRunsOneThingAtATimeAndResumesOnItself()
    {
        var actor = ActorContext.CreateSerial();
        int running = 0, overlaps = 0, total = 0;
        var work = Enumerable.Range(0, 50).Select(_ => actor.InvokeAsync(async () =>
        {
            if (Interlocked.Increment(ref running) != 1) overlaps++;
            total++;
            _ = Interlocked.Decrement(ref running);
            await Task.Delay(1);
            Assert.True(actor.IsCurrent);
            if (Interlocked.Increment(ref running) != 1) overlaps++;
            total++;
            _ = Interlocked.Decrement(ref running);
        }));
        await Task.WhenAll(work);
        Assert.Equal(0, overlaps);
        Assert.Equal(100, total);
        await Assert.ThrowsAsync<InvalidOperationException>(() => actor.InvokeAsync(() => throw new InvalidOperationException("x")));
        Assert.Equal(7, await actor.InvokeAsync(() => 7));
    }
}

public class ProxySettingsReferenceTests
{
    private static readonly Guid A = Guid.Parse("11111111-1111-1111-1111-111111111111"), B = Guid.Parse("22222222-2222-2222-2222-222222222222");

    [Fact]
    public void DecodesAVaultWrittenBySwift()
    {
        // Byte-for-byte what Swift's JSONEncoder (sortedKeys) writes for these settings.
        const string swift = "{\"accountPorts\":{\"assigned\":{\"11111111-1111-1111-1111-111111111111\":10000},\"first\":10000,\"last\":10001}," +
            "\"accounts\":{\"22222222-2222-2222-2222-222222222222\":{\"endpoint\":{\"host\":\"h.example\",\"kind\":\"socks5\",\"password\":\"p\",\"port\":\"1080\",\"username\":\"u\"},\"mode\":\"custom\"}}," +
            "\"enabled\":true,\"endpoint\":{\"host\":\"gate.example\",\"kind\":\"https\",\"password\":\"\",\"port\":\"8443\",\"username\":\"\"}}";
        var settings = VaultJson.Decode<ProxySettings>(swift);
        Assert.Equal(swift, VaultJson.EncodeToString(settings, sortedKeys: true));
        Assert.Equal("https://gate.example:10000", settings.Route(A)!.ValidatedURL());
        Assert.Equal("socks5h://h.example:1080", settings.Route(B)!.ValidatedURL());
        Assert.Equal("https://gate.example:8443", settings.Route(null)!.ValidatedURL());
        Assert.Equal(ProxyError.PortUnassigned, Assert.Throws<ProxyError>(() => settings.Route(Guid.NewGuid())));
        Assert.Equal(10000, settings.OwnPort(A));
        Assert.Null(settings.OwnPort(B));
        // Vaults saved before accountPorts existed still open.
        Assert.Null(VaultJson.Decode<ProxySettings>("{\"accounts\":{},\"enabled\":false,\"endpoint\":{\"host\":\"\",\"kind\":\"http\",\"password\":\"\",\"port\":\"\",\"username\":\"\"}}").AccountPorts);
    }

    [Fact]
    public void AssignsPortsWithoutMovingAnyAndKeepsPartialResultsOnFailure()
    {
        var settings = new ProxySettings { Enabled = true, Endpoint = new ProxyEndpoint { Host = "gate.example", Port = "1" }, AccountPorts = new AccountPorts { First = 10, Last = 11 } };
        var two = settings.AssignPorts([A, B]);
        Assert.Null(settings.AccountPorts!.Assigned.Get(A.UuidString()) is 0 ? null : "the original must not change");
        Assert.Equal(10, two.AccountPorts!.Assigned[A.UuidString()]);
        Assert.Equal(11, two.AccountPorts.Assigned[B.UuidString()]);
        Assert.Equal(two, two.AssignPorts([B, A]));
        var third = Guid.NewGuid();
        var failure = Assert.Throws<ProxyPortsExhausted>(() => settings.AssignPorts([A, B, third]));
        Assert.Equal(ProxyError.PortsExhausted, failure);
        Assert.Equal(two, failure.Partial);
        var moved = (two with { AccountPorts = two.AccountPorts with { First = 11, Last = 12 } }).AssignPorts([A, B], renumber: true);
        Assert.Equal(11, moved.AccountPorts!.Assigned[B.UuidString()]);
        Assert.Equal(12, moved.AccountPorts.Assigned[A.UuidString()]);
        two.Validate();
        Assert.Equal(ProxyError.InvalidPortRange, Assert.Throws<ProxyError>(() => (two with { AccountPorts = two.AccountPorts with { Last = 9 } }).Validate()));
    }

    [Theory]
    [InlineData("proxy.example", "8080", "u", "p", "http://proxy.example:8080")]
    [InlineData(" proxy.example ", "+8080", "", "", "http://proxy.example:8080")]
    [InlineData("[2001:db8::1]", "1", "", "", "http://[2001:db8::1]:1")]
    [InlineData("::1", "65535", "", "", "http://[::1]:65535")]
    public void ValidatesEndpoints(string host, string port, string user, string password, string expected) =>
        Assert.Equal(expected, new ProxyEndpoint { Host = host, Port = port, Username = user, Password = password }.ValidatedURL());

    [Theory]
    [InlineData("", "80", "", "")]
    [InlineData("host", "0", "", "")]
    [InlineData("host", "65536", "", "")]
    [InlineData("host", " 80", "", "")]
    [InlineData("host", "80", "a:b", "")]
    [InlineData("host", "80", "", "password-without-user")]
    [InlineData("-host", "80", "", "")]
    [InlineData("ho..st", "80", "", "")]
    [InlineData("host_name", "80", "", "")]
    [InlineData("fe80::1%eth0", "80", "", "")]
    [InlineData("1.2.3.4:80", "80", "", "")]
    public void RejectsBadEndpoints(string host, string port, string user, string password) =>
        Assert.Equal(ProxyError.InvalidEndpoint, Assert.Throws<ProxyError>(() => new ProxyEndpoint { Host = host, Port = port, Username = user, Password = password }.ValidatedURL()));

    [Fact]
    public void ReadsJwtClaimsAndSessionCookies()
    {
        static string Token(string payload) => "h." + Convert.ToBase64String(Encoding.UTF8.GetBytes(payload)).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".s";
        var token = Token("{\"exp\":1767323045,\"sub\":\"76561198000000001\"}");
        Assert.Equal(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero), JWT.Expiry(token));
        Assert.Equal("76561198000000001", JWT.Subject(token));
        Assert.Equal("76561198000000001", JWT.Payload(Encoding.UTF8.GetBytes(token))!["sub"]!.GetValue<string>());
        Assert.Null(JWT.Payload("a.b"u8));
        Assert.Null(JWT.Payload("a..c"u8));
        Assert.Null(JWT.Expiry("nonsense"));
        token = Token("{\"exp\":4102444800}");
        var session = new WebSession { SteamID = "765", AccessToken = token, RefreshToken = Token("{\"exp\":1}") };
        Assert.Equal(24, session.SessionID.Length);
        Assert.True(session.RefreshTokenExpired);
        Assert.False(session.AccessTokenStale);
        Assert.Equal($"steamLoginSecure=765%7C%7C{token}; sessionid={session.SessionID}; Steam_Language=english", session.CookieHeaderFor(mobile: false));
        Assert.Contains("mobileClient=android", session.CookieHeader);
        Assert.Equal(session, VaultJson.Decode<WebSession>(VaultJson.Encode(session)));
        Assert.Equal(SteamWebError.Eresult(5, "x"), SteamWebError.Eresult(5, "x"));
        Assert.NotEqual(SteamWebError.Eresult(5, "x"), SteamWebError.Eresult(5, null));
        Assert.Equal("Steam error 5: x", SteamWebError.Eresult(5, "x").Message);
    }
}
