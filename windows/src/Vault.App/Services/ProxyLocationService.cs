using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/ProxyLocationService.swift. Only the members that other files use are declared.

/// <summary>
/// Finds where each saved proxy exits as soon as it is saved, so an account
/// browser opens with the right timezone and language without waiting.
/// </summary>
public sealed class ProxyLocationService : ModelObject, IDisposable
{
    public abstract record State
    {
        private State() { }

        public sealed record Checking : State;

        public sealed record Found(BrowserLocale Locale) : State;

        public sealed record Failed : State;
    }

    public ValueDictionary<string, State> States => throw new NotImplementedException();

    /// <summary>Routes with a check running, including a recheck of a known country.</summary>
    public ValueSet<string> Busy => throw new NotImplementedException();

    /// <summary>Replaceable for tests; production asks the geo-IP services through the relay.</summary>
    public Func<ushort, CancellationToken, Task<BrowserLocale?>> Lookup
    {
        get => throw new NotImplementedException();
        set => throw new NotImplementedException();
    }

    public Func<ProxyEndpoint, BrowserProxy> MakeRelay
    {
        get => throw new NotImplementedException();
        set => throw new NotImplementedException();
    }

    /// <param name="file">The cache file: &lt;store&gt;\Browser\Proxy Locations.json.</param>
    public ProxyLocationService(string file) => throw new NotImplementedException();

    public State? StateFor(ProxyEndpoint endpoint) => throw new NotImplementedException();

    public bool IsChecking(ProxyEndpoint endpoint) => throw new NotImplementedException();

    /// <summary>The proxies these settings actually route through.</summary>
    public static ValueList<ProxyEndpoint> Endpoints(ProxySettings settings) => throw new NotImplementedException();

    /// <summary>
    /// Checks every saved proxy that has no location yet. <paramref name="force"/> checks again
    /// even when one is known, for example after "Test saved proxy".
    /// </summary>
    public void Refresh(ProxySettings settings, IReadOnlyList<ProxyEndpoint>? force = null) => throw new NotImplementedException();

    /// <summary>
    /// The location for a browser launch. Uses the saved result, or waits for a
    /// check already running. Otherwise returns nothing at once and checks in
    /// the background for next time, so opening the browser never waits on it.
    /// </summary>
    public Task<BrowserLocale?> LocaleAsync(ProxyEndpoint endpoint, CancellationToken cancellationToken = default) =>
        throw new NotImplementedException();

    /// <summary>
    /// For an account's own port, whose exit IP changes every so often: checks
    /// now and waits, so the browser opens with the timezone of the IP it will
    /// use. A check from the last few minutes is reused.
    /// </summary>
    public Task<BrowserLocale?> CurrentLocaleAsync(ProxyEndpoint endpoint, CancellationToken cancellationToken = default) =>
        throw new NotImplementedException();

    /// <summary>Seconds a finished check stays fresh for <see cref="CurrentLocaleAsync"/>.</summary>
    public const double FreshFor = 300;

    /// <summary>Stops check relays when Vault locks; results already found stay saved.</summary>
    public void Lock() => throw new NotImplementedException();

    /// <summary>Windows addition, called by <see cref="VaultModel.Dispose"/> at quit: as <see cref="Lock"/>.</summary>
    public void Dispose() => throw new NotImplementedException();
}
