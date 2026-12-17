using System.Diagnostics;
using System.Globalization;

namespace Vault.Core;

// Port of Sources/VaultCore/CredentialProxySettings.swift.
// deinit becomes a finalizer plus Dispose(); description and the empty Mirror become ToString() and a
// debugger view without members (see CredentialBytes.cs).

/// <summary>Public route metadata is separate from independently owned proxy credentials.</summary>
[DebuggerDisplay("<CredentialProxyEndpoint: redacted>")]
[DebuggerTypeProxy(typeof(RedactedDebugView))]
public sealed class CredentialProxyEndpoint : IDisposable
{
    public ProxyEndpointKind Kind { get; }
    public string Host { get; }
    public ushort Port { get; }
    internal string Address { get; }
    private readonly Lock mutex = new();
    private bool erased;
    internal CredentialBytes Username { get; }
    internal CredentialBytes Password { get; }

    public CredentialProxyEndpoint(ProxyEndpointKind kind, string host, ushort port,
        CredentialBytes? username = null, CredentialBytes? password = null)
    {
        var metadata = new ProxyEndpoint { Kind = kind, Host = host, Port = port.ToString(CultureInfo.InvariantCulture) };
        try
        {
            Address = metadata.ValidatedURL();
        }
        catch (ProxyError)
        {
            GC.SuppressFinalize(this);
            throw;
        }
        Kind = kind; Host = host; Port = port;
        Username = username?.IndependentCopy() ?? new CredentialBytes([]);
        Password = password?.IndependentCopy() ?? new CredentialBytes([]);
        if (Username.Count > 255 || Password.Count > 255
            || !Username.WithBytes(bytes => !bytes.Contains((byte)0) && !bytes.Contains((byte)58))
            || !Password.WithBytes(bytes => !bytes.Contains((byte)0))
            || !(Password.Count == 0 || Username.Count > 0))
        {
            // Swift releases (and so erases) the stored copies of an initializer that throws.
            Username.Zeroize(); Password.Zeroize();
            throw ProxyError.InvalidEndpoint;
        }
    }

    internal CredentialProxyEndpoint IndependentCopy()
    {
        lock (mutex)
        {
            if (erased) throw CredentialHTTPError.Erased;
            return new CredentialProxyEndpoint(Kind, Host, Port, Username, Password);
        }
    }

    public void Zeroize()
    {
        lock (mutex)
        {
            erased = true;
            // Null only in the finalizer of an instance whose constructor threw before the copies existed.
            Username?.Zeroize(); Password?.Zeroize();
        }
    }

    public void Dispose()
    {
        Zeroize();
        GC.SuppressFinalize(this);
    }

    ~CredentialProxyEndpoint() => Zeroize();

    public override string ToString() => "<CredentialProxyEndpoint: redacted>";
}

/// <summary>Swift's <c>enum CredentialAccountProxyRule { case inherit, direct, custom(CredentialProxyEndpoint) }</c>.</summary>
public abstract record CredentialAccountProxyRule
{
    private CredentialAccountProxyRule() { }

    public sealed record Inherit : CredentialAccountProxyRule;
    public sealed record Direct : CredentialAccountProxyRule;
    public sealed record Custom(CredentialProxyEndpoint Endpoint) : CredentialAccountProxyRule;
}

/// <summary>
/// Mirrors ProxySettings routing, with no Codable or String credential boundary.
/// <para>A Swift struct whose fields the caller sets one by one: here an immutable record changed with <c>with</c>.</para>
/// </summary>
public sealed record CredentialProxySettings
{
    public bool Enabled { get; init; }
    public CredentialProxyEndpoint? Endpoint { get; init; }
    public ValueDictionary<Guid, CredentialAccountProxyRule> Accounts { get; init; } = ValueDictionary<Guid, CredentialAccountProxyRule>.Empty;

    public CredentialProxyEndpoint? Route(Guid? id)
    {
        if (id is { } account)
        {
            switch (Accounts.Get(account) ?? new CredentialAccountProxyRule.Inherit())
            {
                case CredentialAccountProxyRule.Direct: return null;
                case CredentialAccountProxyRule.Custom custom: return custom.Endpoint;
                default: break;
            }
        }
        else if (!Enabled && Accounts.Values.Any(rule => rule is CredentialAccountProxyRule.Custom))
        {
            throw ProxyError.SharedTrafficBlocked;
        }
        if (!Enabled) return null;
        return Endpoint ?? throw ProxyError.InvalidEndpoint;
    }

    internal CredentialProxySettings IndependentCopy()
    {
        var result = new CredentialProxySettings();
        try
        {
            result = result with { Enabled = Enabled, Endpoint = Endpoint?.IndependentCopy() };
            foreach (var (id, rule) in Accounts)
            {
                result = rule switch
                {
                    CredentialAccountProxyRule.Custom custom =>
                        result with { Accounts = result.Accounts.SetItem(id, new CredentialAccountProxyRule.Custom(custom.Endpoint.IndependentCopy())) },
                    CredentialAccountProxyRule.Direct => result with { Accounts = result.Accounts.SetItem(id, new CredentialAccountProxyRule.Direct()) },
                    _ => result with { Accounts = result.Accounts.SetItem(id, new CredentialAccountProxyRule.Inherit()) },
                };
            }
            return result;
        }
        catch
        {
            result.Zeroize();
            throw;
        }
    }

    internal void Zeroize()
    {
        Endpoint?.Zeroize();
        foreach (var rule in Accounts.Values) if (rule is CredentialAccountProxyRule.Custom custom) custom.Endpoint.Zeroize();
    }
}
