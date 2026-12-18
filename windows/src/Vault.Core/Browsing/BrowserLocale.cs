using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Vault.Core;

// Port of Sources/VaultCore/BrowserLocale.swift.
//
// What is different on Windows, and why:
// - The language reaches Chrome through --lang (LaunchArguments); -AppleLanguages is a macOS mechanism, and on
//   Windows its value would open as a tab.
// - The time zone cannot be given to Chrome on Windows at all: it ignores TZ and has no switch for it (both
//   tried with Chrome 159). Environment is therefore empty. The zone is still validated, saved and put in the
//   marker, so a later mechanism can use it and a change of zone still restarts the browser.
// - Swift asks the system for the most likely language of a country (CLDR "likely subtags"). .NET does not offer
//   that question, so the answers are a table here, generated from CLDR 48.
// - init?(countryCode:timeZone:) is Create, which returns null where the Swift initializer fails.

/// <summary>
/// Timezone and language that match a proxy's exit country, so an account
/// browser never shows a German IP with this PC's own timezone and language.
/// </summary>
public sealed partial record BrowserLocale
{
    [JsonPropertyName("countryCode")] public required string CountryCode { get; init; }
    [JsonPropertyName("timeZone")] public required string TimeZone { get; init; }
    [JsonPropertyName("language")] public required string Language { get; init; }

    /// <summary>Swift's <c>init?(countryCode:timeZone:)</c>: null unless both values are safe and known.</summary>
    public static BrowserLocale? Create(string countryCode, string timeZone)
    {
        ArgumentNullException.ThrowIfNull(countryCode);
        ArgumentNullException.ThrowIfNull(timeZone);
        var country = Uppercased(countryCode);
        if (!CountryPattern().IsMatch(country) || !ZonePattern().IsMatch(timeZone) || !IsKnownTimeZone(timeZone)) return null;
        return new BrowserLocale { CountryCode = country, TimeZone = timeZone, Language = LanguageFor(country) };
    }

    /// <summary>
    /// Swift's <c>uppercased()</c>. It differs from <see cref="string.ToUpperInvariant"/> only for characters that
    /// become several letters; these are the ones that become two ASCII letters, which the country check accepts.
    /// </summary>
    private static string Uppercased(string text) => text switch
    {
        "ß" => "SS",
        "ﬀ" => "FF",
        "ﬁ" => "FI",
        "ﬂ" => "FL",
        "ﬅ" or "ﬆ" => "ST",
        _ => text.ToUpperInvariant(),
    };

    /// <summary>The first part of every regular IANA zone name.</summary>
    private static readonly FrozenSet<string> ZoneAreas = new[]
    {
        "Africa", "America", "Antarctica", "Arctic", "Asia", "Atlantic", "Australia", "Europe", "Indian", "Pacific", "Etc",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// Swift's <c>TimeZone(identifier:) != nil</c>. Windows knows IANA names through the ICU data it ships, which
    /// on an older Windows lacks newer zones (Europe/Kyiv, for one). A name Windows does not know is therefore
    /// still accepted when it has the shape of a regular zone name, <c>Area/Place</c> with a real area: the
    /// proxy's country would otherwise lose its language too.
    /// </summary>
    private static bool IsKnownTimeZone(string identifier)
    {
        if (TimeZoneInfo.TryFindSystemTimeZoneById(identifier, out _)) return true;
        var slash = identifier.IndexOf('/', StringComparison.Ordinal);
        return slash > 0 && ZoneAreas.Contains(identifier[..slash]);
    }

    /// <summary>
    /// Countries where browsers are overwhelmingly set to English even though
    /// CLDR's most likely language is a local one.
    /// </summary>
    internal static readonly FrozenSet<string> EnglishBrowserCountries =
        new[] { "IN", "PH", "PK", "NG", "KE", "GH", "UG", "ZA", "MT" }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// CLDR 48 "likely subtags": the language of <c>und-XX</c> for every region where it is not English. What Swift
    /// reads from <c>Locale.Language(identifier: "und-XX").maximalIdentifier</c>. Every other region, known or not,
    /// gives English there as well.
    /// </summary>
    private const string LikelyLanguageTable =
        "AD=ca,AE=ar,AF=fa,AL=sq,AM=hy,AN=pap,AO=pt,AR=es,AS=sm,AT=de,AW=nl,AX=sv,AZ=az,BA=bs,BD=bn,BE=nl," +
        "BF=fr,BG=bg,BH=ar,BI=rn,BJ=fr,BL=fr,BN=ms,BO=es,BQ=pap,BR=pt,BT=dz,BU=my,BV=no,BY=ru,CC=ms,CD=fr," +
        "CF=sg,CG=fr,CH=de,CI=fr,CL=es,CM=fr,CN=zh,CO=es,CR=es,CS=sr,CU=es,CV=pt,CW=pap,CY=el,CZ=cs,DD=de," +
        "DE=de,DJ=fr,DK=da,DO=es,DY=fr,DZ=ar,EA=es,EC=es,EE=et,EG=ar,EH=ar,ER=ti,ES=es,ET=am,FI=fi,FO=fo," +
        "FR=fr,FX=fr,GA=fr,GE=ka,GF=fr,GH=ak,GL=kl,GN=fr,GP=fr,GQ=es,GR=el,GT=es,GW=pt,HK=zh,HN=es,HR=hr," +
        "HT=ht,HU=hu,HV=fr,IC=es,ID=id,IL=he,IN=hi,IQ=ar,IR=fa,IS=is,IT=it,JO=ar,JP=ja,KE=sw,KG=ky,KH=km," +
        "KM=ar,KP=ko,KR=ko,KW=ar,KZ=ru,LA=lo,LB=ar,LI=de,LK=si,LS=st,LT=lt,LU=fr,LV=lv,LY=ar,MA=ar,MC=fr," +
        "MD=ro,ME=sr,MF=fr,MG=mg,MK=mk,ML=bm,MM=my,MN=mn,MO=zh,MQ=fr,MR=ar,MT=mt,MU=fr,MV=dv,MX=es,MY=ms," +
        "MZ=pt,NA=af,NC=fr,NE=ha,NH=bi,NI=es,NL=nl,NO=nb,NP=ne,NT=ar,OM=ar,PA=es,PE=es,PF=fr,PG=tpi,PH=fil," +
        "PK=ur,PL=pl,PM=fr,PR=es,PS=ar,PT=pt,PW=pau,PY=gn,PZ=es,QA=ar,RE=fr,RH=sn,RO=ro,RS=sr,RU=ru,RW=rw," +
        "SA=ar,SC=fr,SD=ar,SE=sv,SI=sl,SJ=nb,SK=sk,SM=it,SN=wo,SO=so,SR=nl,SS=ar,ST=pt,SU=ru,SV=es,SY=ar," +
        "TD=ar,TF=fr,TG=fr,TH=th,TJ=tg,TK=tkl,TL=pt,TM=tk,TN=ar,TO=to,TP=pt,TR=tr,TV=tvl,TW=zh,TZ=sw,UA=uk," +
        "UG=sw,UY=es,UZ=uz,VA=it,VD=vi,VE=es,VN=vi,VU=bi,WF=fr,WS=sm,XK=sq,YD=ar,YE=ar,YT=fr,YU=sr,ZR=fr," +
        "ZW=sn";

    private static readonly FrozenDictionary<string, string> LikelyLanguages =
        LikelyLanguageTable.Split(',').Select(entry => entry.Split('=')).ToFrozenDictionary(pair => pair[0], pair => pair[1], StringComparer.Ordinal);

    internal static string LanguageFor(string country)
    {
        if (EnglishBrowserCountries.Contains(country)) return $"en-{country}";
        // Swift also falls back to English when the system's answer is not two or three small letters; every
        // entry of the table is.
        var @base = LikelyLanguages.GetValueOrDefault(country, "en");
        return $"{@base}-{country}";
    }

    /// <summary>
    /// Chrome's <c>intl.accept_languages</c> value. Non-English locales keep English
    /// as a fallback, the way most real browsers outside English countries do.
    /// </summary>
    [JsonIgnore]
    public string AcceptLanguages
    {
        get
        {
            var dash = Language.IndexOf('-', StringComparison.Ordinal);
            var @base = dash < 0 ? Language : Language[..dash];
            List<string> list = [Language, @base];
            if (@base != "en") list.AddRange(["en-US", "en"]);
            return string.Join(",", list);
        }
    }

    /// <summary>The country's name in the language Windows shows the user, or the code when Windows has no name for it.</summary>
    [JsonIgnore]
    public string CountryName
    {
        get
        {
            try
            {
                var name = new RegionInfo(CountryCode).DisplayName;
                return name.Length == 0 ? CountryCode : name;
            }
            catch (ArgumentException) { return CountryCode; }
        }
    }

    /// <summary>
    /// <c>--lang</c> drives Chrome's own language, Intl and date formatting on Windows
    /// (<c>-AppleLanguages</c> does on macOS). The marker lets Vault
    /// see which locale a running profile was started with.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<string> LaunchArguments => ["--lang=" + Language, Marker + $"{Language}@{TimeZone}"];

    public const string Marker = "--vault-locale=";

    /// <summary>
    /// Empty on Windows. Swift sets <c>TZ</c>, which Chrome on macOS follows; Chrome on Windows reads the time zone
    /// from Windows alone, and a <c>TZ</c> value in IANA form would only mislead the C runtime of every child.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyDictionary<string, string> Environment => new Dictionary<string, string>();

    // MARK: Exit IP lookup

    internal static readonly IReadOnlyList<string> LookupURLs = ["https://ipinfo.io/json", "https://ipwho.is/"];

    /// <summary>The only destinations a location check's relay may reach.</summary>
    public static IReadOnlyList<string> LookupHosts { get; } = ["ipinfo.io", "ipwho.is"];

    /// <summary>
    /// Accepts ipinfo.io (<c>country</c>, <c>timezone</c>) or ipwho.is
    /// (<c>country_code</c>, <c>timezone.id</c>) responses.
    /// </summary>
    public static BrowserLocale? Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 64_000 || VaultJson.ParseObject(data) is not { } json) return null;
        if (SteamJSONBridge.AsString(json["country"]) is { } country && SteamJSONBridge.AsString(json["timezone"]) is { } zone)
        {
            return Create(country, zone);
        }
        if (SteamJSONBridge.AsBool(json["success"]) != false && SteamJSONBridge.AsString(json["country_code"]) is { } code
            && json["timezone"] is JsonObject timezone && SteamJSONBridge.AsString(timezone["id"]) is { } id)
        {
            return Create(code, id);
        }
        return null;
    }

    /// <summary>
    /// Asks a geo-IP service where the proxy exits, through the same local relay
    /// the browser uses. The service only ever sees the proxy's IP.
    /// </summary>
    public static Task<BrowserLocale?> LookupAsync(ushort relayPort, CancellationToken cancellationToken = default) =>
        LookupAsync(relayPort, LookupURLs, "", cancellationToken);

    internal static async Task<BrowserLocale?> LookupAsync(ushort relayPort, IReadOnlyList<string> urls, string certificateAuthority,
        CancellationToken cancellationToken = default)
    {
        foreach (var address in urls)
        {
            var proxy = "socks5h://127.0.0.1:" + relayPort.ToString(CultureInfo.InvariantCulture);
            if (await FetchAsync(address, proxy, certificateAuthority, cancellationToken).ConfigureAwait(false) is { } locale) return locale;
        }
        return null;
    }

    private static async Task<BrowserLocale?> FetchAsync(string address, string proxy, string certificateAuthority, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var transfer = VaultTransport.CreateTransfer();
        int code;
        using (cancellationToken.Register(transfer.Cancel))
        {
            code = await transfer.SendAsync(Encoding.UTF8.GetBytes(address), "GET", "Accept: application/json"u8.ToArray(), null, proxy,
                ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, 5000, certificateAuthority.Length == 0 ? null : certificateAuthority).ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (code != 0 || transfer.Status != 200) return null;
        return Parse(transfer.Body.Span);
    }

    // MARK: Saved results

    /// <summary>Identifies a proxy route without writing its address or credentials to disk.</summary>
    public static string RouteKey(ProxyEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var material = $"{endpoint.Kind.RawValue()}|{endpoint.Host.ToLowerInvariant()}|{endpoint.Port}|{endpoint.Username}";
        return SwiftString.Hex(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }

    /// <summary>Marks a profile whose toolbar already got Vault's extension pinned once.</summary>
    internal const string PinMarkerName = "Vault Extension Pinned";

    /// <summary>
    /// Writes the language list and blocks geolocation in the Chrome profile.
    /// Pins <paramref name="pinExtension"/> to the toolbar once per profile, so its icon is not
    /// hidden in the extensions menu; a later unpin in Chrome is kept.
    /// Call only while that profile's Chrome is closed, or Chrome overwrites it.
    /// </summary>
    public static void ApplyPreferences(string profile, BrowserLocale? locale, string? pinExtension = null)
    {
        var directory = Path.Combine(profile, "Default");
        var url = Path.Combine(directory, "Preferences");
        var root = new JsonObject();
        // Swift reads with `try?` and starts from nothing when that fails, which on a Mac means "no such file".
        // On Windows a file that is there can still refuse to be read (another program holds it); starting from
        // nothing would then replace the user's Chrome settings, so that failure is reported instead.
        byte[]? data;
        try { data = BrowserFiles.Read(url); }
        catch (FileNotFoundException) { data = null; }
        catch (DirectoryNotFoundException) { data = null; }
        if (data is not null)
        {
            // Never replace a profile Vault cannot read; Chrome owns its format.
            if (VaultJson.ParseObject(data) is not { } parsed) return;
            root = parsed;
        }
        var profileSection = Section(root, "profile");
        var defaults = Section(profileSection, "default_content_setting_values");
        defaults["geolocation"] = 2; // Block: Chrome never reveals the PC's real location.
        // Without a locale Chrome follows this PC, so drop any language left
        // from an earlier proxy rather than mixing two countries.
        var intl = Section(root, "intl");
        if (locale is null)
        {
            _ = intl.Remove("accept_languages");
            _ = intl.Remove("selected_languages");
        }
        else
        {
            intl["accept_languages"] = locale.AcceptLanguages;
            intl["selected_languages"] = locale.AcceptLanguages;
        }
        if (intl.Count == 0) _ = root.Remove("intl");
        var marker = Path.Combine(profile, PinMarkerName);
        var pin = pinExtension is not null && ExtensionPattern().IsMatch(pinExtension) && !File.Exists(marker) ? pinExtension : null;
        if (pin is not null)
        {
            var extensions = Section(root, "extensions");
            var pinned = new JsonArray();
            // `as? [String] ?? []`: a list that holds anything but text counts as no list.
            if (extensions["pinned_extensions"] is JsonArray existing && existing.All(item => SteamJSONBridge.AsString(item) is not null))
            {
                foreach (var item in existing) pinned.Add(SteamJSONBridge.AsString(item));
            }
            if (!pinned.Any(item => SteamJSONBridge.AsString(item) == pin)) pinned.Add(pin);
            extensions["pinned_extensions"] = pinned;
        }
        _ = Directory.CreateDirectory(directory);
        BrowserFiles.WriteAtomically(url, VaultJson.Serialize(root));
        if (pin is not null)
        {
            // FileManager.createFile: an existing file is replaced, a failure is not reported.
            try { File.WriteAllBytes(marker, []); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary><c>parent[key] as? [String: Any] ?? [:]</c>, put back into the parent: the object to change.</summary>
    private static JsonObject Section(JsonObject parent, string key)
    {
        if (parent[key] is JsonObject existing) return existing;
        var created = new JsonObject();
        parent[key] = created;
        return created;
    }

    [GeneratedRegex(@"^[A-Z]{2}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CountryPattern();

    [GeneratedRegex(@"^[A-Za-z_]+(?:/[A-Za-z0-9_+-]+){0,2}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ZonePattern();

    [GeneratedRegex(@"^[a-p]{32}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ExtensionPattern();
}

/// <summary>
/// Exit locations found for saved proxies, keyed by <see cref="BrowserLocale.RouteKey"/>,
/// so the proxy's host, port and credentials never reach this file.
/// </summary>
public sealed partial class ProxyLocationCache(string file)
{
    public string File { get; } = file;

    public ValueDictionary<string, BrowserLocale> Load()
    {
        ValueDictionary<string, BrowserLocale> stored;
        try { stored = VaultJson.Decode<ValueDictionary<string, BrowserLocale>>(BrowserFiles.Read(File)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return ValueDictionary<string, BrowserLocale>.Empty; }
        // Re-validate: the file is outside the encrypted vault.
        Dictionary<string, BrowserLocale> valid = new(StringComparer.Ordinal);
        foreach (var (key, value) in stored)
        {
            // JSONDecoder refuses the whole file when one entry, or one of its three values, is null.
            if (value?.CountryCode is null || value.TimeZone is null || value.Language is null) return ValueDictionary<string, BrowserLocale>.Empty;
            if (BrowserLocale.Create(value.CountryCode, value.TimeZone) is { } locale && RouteKeyPattern().IsMatch(key)) valid[key] = locale;
        }
        return valid.ToValueDictionary();
    }

    public void Save(IReadOnlyDictionary<string, BrowserLocale> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        try
        {
            var data = VaultJson.Encode(entries.ToValueDictionary());
            if (Path.GetDirectoryName(File) is { Length: > 0 } directory) _ = Directory.CreateDirectory(directory);
            BrowserFiles.WriteAtomically(File, data);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformException or JsonException or NotSupportedException) { }
    }

    [GeneratedRegex(@"^[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex RouteKeyPattern();
}

/// <summary>Reading and replacing the small files of this folder.</summary>
internal static class BrowserFiles
{
    /// <summary>The whole file. Another program that has it open, for reading or writing, is not in the way.</summary>
    public static byte[] Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var data = new byte[stream.Length];
        stream.ReadExactly(data);
        return data;
    }

    /// <summary>
    /// <c>data.write(to:options: .atomic)</c>: the file appears with its whole content or not at all. Written next
    /// to the target under a random name, flushed, then renamed over it.
    /// </summary>
    /// <param name="path">The file to create or replace.</param>
    /// <param name="data">Its content.</param>
    /// <param name="currentUserOnly">True where Swift then sets mode 0600 and somebody checks it: the access list names the user alone.</param>
    public static void WriteAtomically(string path, ReadOnlySpan<byte> data, bool currentUserOnly = false)
    {
        var staged = path + "." + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)) + ".tmp";
        try
        {
            using (var handle = PlatformFiles.CreateExclusive(staged, currentUserOnly))
            {
                PlatformFiles.Write(handle, data);
                PlatformFiles.Flush(handle);
            }
            PlatformFiles.Rename(staged, path);
        }
        catch
        {
            try { PlatformFiles.DeleteFile(staged); }
            catch (PlatformException) { }
            throw;
        }
    }
}
