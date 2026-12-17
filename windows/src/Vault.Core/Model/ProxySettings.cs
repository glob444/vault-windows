using System.Net;
using System.Net.Sockets;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Vault.Core;

// Port of Sources/VaultCore/ProxySettings.swift. This file and SteamWebSession.cs are the
// reference examples for windows/PORTING.md: copy their shape when porting other model types.

/// <summary>Swift's nested <c>ProxyEndpoint.Kind</c>, hoisted because the record has a <c>Kind</c> property.</summary>
public enum ProxyEndpointKind { Http, Https, Socks5 }

public static class ProxyEndpointKindExtensions
{
    public static string Title(this ProxyEndpointKind kind) => kind == ProxyEndpointKind.Socks5 ? "SOCKS5" : kind.RawValue().ToUpperInvariant();
    internal static string Scheme(this ProxyEndpointKind kind) => kind == ProxyEndpointKind.Socks5 ? "socks5h" : kind.RawValue();
}

public sealed partial record ProxyEndpoint
{
    [JsonPropertyName("kind")] public ProxyEndpointKind Kind { get; init; } = ProxyEndpointKind.Http;
    [JsonPropertyName("host")] public string Host { get; init; } = "";
    [JsonPropertyName("port")] public string Port { get; init; } = "";
    [JsonPropertyName("username")] public string Username { get; init; } = "";
    [JsonPropertyName("password")] public string Password { get; init; } = "";

    [JsonIgnore] public string Address => $"{Kind.Title()} · {Host}:{Port}";

    [GeneratedRegex("^[A-Za-z0-9](?:[A-Za-z0-9.-]*[A-Za-z0-9])?$", RegexOptions.CultureInvariant)]
    private static partial Regex HostName();

    public string ValidatedURL()
    {
        var host = Host.TrimmingWhitespaceAndNewlines();
        if (host.Length == 0 || host.Utf8Count() > 253
            || SwiftNumber.ParseInt(Port) is not { } number || number is < 1 or > 65535
            || Username.Contains(':', StringComparison.Ordinal) || Username.Contains('\0', StringComparison.Ordinal) || Password.Contains('\0', StringComparison.Ordinal)
            || Username.Utf8Count() > 255 || Password.Utf8Count() > 255
            || (Password.Length != 0 && Username.Length == 0))
        {
            throw ProxyError.InvalidEndpoint;
        }
        var address = host;
        if (host.Contains(':', StringComparison.Ordinal))
        {
            var unwrapped = host.StartsWith('[') && host.EndsWith(']') ? host[1..^1] : host;
            if (!IsIPv6Literal(unwrapped)) throw ProxyError.InvalidEndpoint;
            address = $"[{unwrapped}]";
        }
        else if (!HostName().IsMatch(host)
                 || !host.Split('.').All(label => label.Length != 0 && label.Length <= 63 && !label.StartsWith('-') && !label.EndsWith('-')))
        {
            throw ProxyError.InvalidEndpoint;
        }
        return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{Kind.Scheme()}://{address}:{number}");
    }

    /// <summary><c>inet_pton(AF_INET6, ...) == 1</c>: a bare IPv6 literal, with no zone, brackets or port.</summary>
    private static bool IsIPv6Literal(string text)
    {
        foreach (var c in text) if (!(char.IsAsciiHexDigit(c) || c is ':' or '.')) return false;
        return IPAddress.TryParse(text, out var parsed) && parsed.AddressFamily == AddressFamily.InterNetworkV6;
    }
}

/// <summary>Swift's nested <c>AccountProxyRule.Mode</c>, hoisted because the record has a <c>Mode</c> property.</summary>
public enum AccountProxyRuleMode { Inherit, Direct, Custom }

public sealed record AccountProxyRule
{
    [JsonPropertyName("mode")] public AccountProxyRuleMode Mode { get; init; } = AccountProxyRuleMode.Inherit;
    [JsonPropertyName("endpoint")] public ProxyEndpoint Endpoint { get; init; } = new();
}

/// <summary>
/// For a provider whose every port holds its own exit IP ("sticky" ports): each
/// account that follows the global proxy connects to its own port of it. Ports
/// are saved, never computed, so two accounts can never share one, and a
/// deleted account keeps its port for a restore.
/// </summary>
public sealed record AccountPorts
{
    [JsonPropertyName("first")] public int First { get; init; } = 10000;
    [JsonPropertyName("last")] public int Last { get; init; } = 20000;
    [JsonPropertyName("assigned")] public ValueDictionary<string, int> Assigned { get; init; } = ValueDictionary<string, int>.Empty;
}

/// <summary>
/// Kept in VaultDocument, never in preferences or exported account text. Rules for
/// deleted accounts are retained so restoring an account retains its protection.
/// </summary>
public sealed record ProxySettings
{
    [JsonPropertyName("enabled")] public bool Enabled { get; init; }
    [JsonPropertyName("endpoint")] public ProxyEndpoint Endpoint { get; init; } = new();
    [JsonPropertyName("accounts")] public ValueDictionary<string, AccountProxyRule> Accounts { get; init; } = ValueDictionary<string, AccountProxyRule>.Empty;
    /// <summary>Optional so vaults saved before this existed still open. Null means off.</summary>
    [JsonPropertyName("accountPorts")] public AccountPorts? AccountPorts { get; init; }

    public AccountProxyRule Rule(Guid id) => Accounts.Get(id.UuidString()) ?? new AccountProxyRule();

    public bool RequiresProxy(Guid id) => Rule(id).Mode switch
    {
        AccountProxyRuleMode.Inherit => Enabled,
        AccountProxyRuleMode.Direct => false,
        _ => true,
    };

    [JsonIgnore] public bool HasProtection => Enabled || Accounts.Values.Any(rule => rule.Mode == AccountProxyRuleMode.Custom);

    public ProxyEndpoint? Route(Guid? id)
    {
        if (id is { } account)
        {
            var rule = Rule(account);
            switch (rule.Mode)
            {
                case AccountProxyRuleMode.Direct: return null;
                case AccountProxyRuleMode.Custom: _ = rule.Endpoint.ValidatedURL(); return rule.Endpoint;
                default: break;
            }
        }
        else if (!Enabled && HasProtection)
        {
            // Shared background traffic must never go direct just because only
            // one account has a proxy. Use local time until a global route exists.
            throw ProxyError.SharedTrafficBlocked;
        }
        if (!Enabled) return null;
        _ = Endpoint.ValidatedURL();
        // Shared traffic (no account) stays on the proxy's own port.
        if (id is not { } own || AccountPorts is not { } ports) return Endpoint;
        // Never the shared port and never a guess: either would put two accounts on one IP.
        if (!ports.Assigned.TryGetValue(own.UuidString(), out var port)) throw ProxyError.PortUnassigned;
        return Endpoint with { Port = port.ToString(System.Globalization.CultureInfo.InvariantCulture) };
    }

    /// <summary>The account's own port of the global proxy, when it is routed through one.</summary>
    public int? OwnPort(Guid id)
    {
        if (!Enabled || Rule(id).Mode != AccountProxyRuleMode.Inherit || AccountPorts is not { } ports) return null;
        return ports.Assigned.TryGetValue(id.UuidString(), out var port) ? port : null;
    }

    /// <summary>
    /// Gives every listed account without a port the lowest free one. A port
    /// already given never moves, so no existing route changes. Ports outside
    /// the range are given again only when <paramref name="renumber"/> is set (the range was edited).
    /// <para>Swift's <c>mutating func assignPorts</c>: returns the updated settings. When the range runs out it throws <see cref="ProxyPortsExhausted"/>, whose <c>Partial</c> holds the ports
    /// assigned up to that point: in Swift the caller's variable keeps them too.</para>
    /// </summary>
    public ProxySettings AssignPorts(IEnumerable<Guid> ids, bool renumber = false)
    {
        if (AccountPorts is not { } ports) return this;
        var assigned = new Dictionary<string, int>(ports.Assigned, StringComparer.Ordinal);
        if (renumber)
        {
            var upper = Math.Max(ports.First, ports.Last);
            foreach (var pair in ports.Assigned) if (pair.Value < ports.First || pair.Value > upper) _ = assigned.Remove(pair.Key);
        }
        var used = new HashSet<int>(assigned.Values);
        var next = ports.First;
        foreach (var id in ids)
        {
            var key = id.UuidString();
            if (assigned.ContainsKey(key)) continue;
            while (used.Contains(next)) next++;
            if (next > ports.Last) throw new ProxyPortsExhausted(this with { AccountPorts = ports with { Assigned = assigned.ToValueDictionary() } });
            assigned[key] = next;
            _ = used.Add(next);
        }
        return this with { AccountPorts = ports with { Assigned = assigned.ToValueDictionary() } };
    }

    public void Validate()
    {
        if (Enabled) _ = Endpoint.ValidatedURL();
        foreach (var rule in Accounts.Values) if (rule.Mode == AccountProxyRuleMode.Custom) _ = rule.Endpoint.ValidatedURL();
        if (AccountPorts is { } ports)
        {
            if (ports.First is < 1 or > 65535 || ports.Last < ports.First || ports.Last > 65535
                || !ports.Assigned.Values.All(port => port is >= 1 and <= 65535)
                || ports.Assigned.Values.Distinct().Count() != ports.Assigned.Count)
            {
                throw ProxyError.InvalidPortRange;
            }
        }
    }
}

/// <summary>
/// Port of Swift's <c>enum ProxyError: Error, LocalizedError, Equatable</c>. The reference example for
/// error enums: one exception class, a <see cref="Case"/> for each Swift case, a static property for a
/// case without a payload and a static method for a case with one, and value equality.
/// </summary>
public class ProxyError : Exception, IEquatable<ProxyError>
{
    public enum Case
    {
        InvalidEndpoint, Locked, Changed, Busy, SharedTrafficBlocked, Unsupported, BrowserRelay, Connection, DirectConnection,
        PortUnassigned, PortsExhausted, InvalidPortRange,
    }

    public Case Kind { get; }
    /// <summary>The payload of <c>.connection(code)</c> and <c>.directConnection(code)</c>; 0 otherwise.</summary>
    public int Code { get; }

    protected ProxyError(Case kind, int code = 0) { Kind = kind; Code = code; }

    public static ProxyError InvalidEndpoint => new(Case.InvalidEndpoint);
    public static ProxyError Locked => new(Case.Locked);
    public static ProxyError Changed => new(Case.Changed);
    public static ProxyError Busy => new(Case.Busy);
    public static ProxyError SharedTrafficBlocked => new(Case.SharedTrafficBlocked);
    public static ProxyError Unsupported => new(Case.Unsupported);
    public static ProxyError BrowserRelay => new(Case.BrowserRelay);
    public static ProxyError Connection(int code) => new(Case.Connection, code);
    public static ProxyError DirectConnection(int code) => new(Case.DirectConnection, code);
    public static ProxyError PortUnassigned => new(Case.PortUnassigned);
    public static ProxyError PortsExhausted => new(Case.PortsExhausted);
    public static ProxyError InvalidPortRange => new(Case.InvalidPortRange);

    /// <summary>Swift's <c>errorDescription</c>.</summary>
    public override string Message => Kind switch
    {
        Case.InvalidEndpoint => "Enter a host and a port from 1–65535. Use the separate username and password fields; usernames cannot contain a colon.",
        Case.Locked => "Unlock Vault before connecting to Steam.",
        Case.Changed => "Network settings changed. Start this action again to use the current route.",
        Case.Busy => "A Steam request is still running. Wait for it to finish, then apply your network settings.",
        Case.SharedTrafficBlocked => "Shared clock sync is paused because an account has a proxy. Codes use this PC’s clock.",
        Case.Unsupported => "Blocked by proxy protection. TF2 utilities cannot enforce this proxy route.",
        Case.BrowserRelay => "Could not start the account browser’s proxy connection. No direct connection was attempted.",
        Case.Connection => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Proxy connection failed ({Code}). Steam traffic was blocked; no direct connection was attempted."),
        Case.DirectConnection => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Could not connect to Steam ({Code})."),
        Case.PortUnassigned => "This account has no proxy port of its own yet. Nothing was sent. Open Settings → Network and apply the settings again.",
        Case.PortsExhausted => "Every port in the range already belongs to an account. Widen the port range in Settings → Network.",
        _ => "Enter a port range from 1–65535 with the first port no higher than the last.",
    };

    public bool Equals(ProxyError? other) => other is not null && other.Kind == Kind && other.Code == Code;
    public override bool Equals(object? obj) => Equals(obj as ProxyError);
    public override int GetHashCode() => HashCode.Combine(Kind, Code);
    public static bool operator ==(ProxyError? left, ProxyError? right) => left is null ? right is null : left.Equals(right);
    public static bool operator !=(ProxyError? left, ProxyError? right) => !(left == right);
}

/// <summary>
/// <c>ProxyError.portsExhausted</c> thrown by <see cref="ProxySettings.AssignPorts"/>. Swift's mutating
/// method keeps the ports it assigned before running out (its <c>defer</c> writes them back); a C# method
/// that throws cannot return them, so they ride on the error. Equal to <see cref="ProxyError.PortsExhausted"/>.
/// </summary>
public sealed class ProxyPortsExhausted(ProxySettings partial) : ProxyError(Case.PortsExhausted)
{
    /// <summary>The settings as Swift's <c>inout</c> value is left when the error is thrown.</summary>
    public ProxySettings Partial => partial;
}
