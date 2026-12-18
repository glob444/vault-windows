using Vault.Core;

namespace Vault.App;

// Port of Sources/VaultApp/ProxyLocationService.swift.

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

    private ValueDictionary<string, State> states = ValueDictionary<string, State>.Empty;
    private ValueSet<string> busy = ValueSet<string>.Empty;
    private readonly ProxyLocationCache cache;
    private ValueDictionary<string, BrowserLocale> saved;
    private readonly Dictionary<string, Task<BrowserLocale?>> checks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BrowserProxy> relays = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> checkedAt = new(StringComparer.Ordinal);
    private Guid generation = Guid.NewGuid();
    // Windows addition: ends the lookups of the generation that Lock leaves behind at once. Their relay is
    // stopped as in Swift, which alone only makes them fail after the transfer's own timeout.
    private CancellationTokenSource stopping = new();

    public ValueDictionary<string, State> States
    {
        get => states;
        private set => SetProperty(ref states, value);
    }

    /// <summary>Routes with a check running, including a recheck of a known country.</summary>
    public ValueSet<string> Busy
    {
        get => busy;
        private set => SetProperty(ref busy, value);
    }

    /// <summary>Replaceable for tests; production asks the geo-IP services through the relay.</summary>
    public Func<ushort, CancellationToken, Task<BrowserLocale?>> Lookup { get; set; } =
        (relayPort, cancellationToken) => BrowserLocale.LookupAsync(relayPort, cancellationToken);

    public Func<ProxyEndpoint, BrowserProxy> MakeRelay { get; set; } =
        endpoint => new BrowserProxy(endpoint, allowedHosts: BrowserLocale.LookupHosts);

    /// <param name="file">The cache file: &lt;store&gt;\Browser\Proxy Locations.json.</param>
    public ProxyLocationService(string file)
    {
        cache = new ProxyLocationCache(file);
        saved = cache.Load();
        states = SavedStates();
    }

    public State? StateFor(ProxyEndpoint endpoint) => states.Get(BrowserLocale.RouteKey(endpoint));

    public bool IsChecking(ProxyEndpoint endpoint) => busy.Contains(BrowserLocale.RouteKey(endpoint));

    /// <summary>The proxies these settings actually route through.</summary>
    public static ValueList<ProxyEndpoint> Endpoints(ProxySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        List<ProxyEndpoint> list = [];
        if (settings.Enabled) list.Add(settings.Endpoint);
        foreach (var key in settings.Accounts.Keys.Order(StringComparer.Ordinal))
        {
            var rule = settings.Accounts[key];
            if (rule.Mode == AccountProxyRuleMode.Custom) list.Add(rule.Endpoint);
        }
        HashSet<string> seen = new(StringComparer.Ordinal);
        return list.Where(endpoint => IsValid(endpoint) && seen.Add(BrowserLocale.RouteKey(endpoint))).ToValueList();
    }

    /// <summary>
    /// Checks every saved proxy that has no location yet. <paramref name="force"/> checks again
    /// even when one is known, for example after "Test saved proxy".
    /// </summary>
    public void Refresh(ProxySettings settings, IReadOnlyList<ProxyEndpoint>? force = null)
    {
        force ??= [];
        var forced = force.Select(BrowserLocale.RouteKey).ToHashSet(StringComparer.Ordinal);
        // A forced proxy may be an account's own port, which is not in the saved list.
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (var endpoint in Endpoints(settings).Concat(force))
        {
            var key = BrowserLocale.RouteKey(endpoint);
            if (!seen.Add(key) || checks.ContainsKey(key)) continue;
            if (states.Get(key) is State.Found && !forced.Contains(key)) continue;
            _ = Start(endpoint, key);
        }
    }

    private Task<BrowserLocale?>? Start(ProxyEndpoint endpoint, string key)
    {
        BrowserProxy relay;
        try { relay = MakeRelay(endpoint); }
        // Swift's catch-all: the factory is injected, and whatever keeps the relay from starting, the route
        // shows what was found earlier or that the check failed. Nothing may escape into a save or a launch.
        catch (Exception)
        {
            States = states.SetItem(key, SavedStateOr(key, new State.Failed()));
            return null;
        }
        relays[key] = relay;
        Busy = busy.Insert(key);
        if (!saved.ContainsKey(key)) States = states.SetItem(key, new State.Checking());
        var current = generation;
        var lookup = Lookup;
        var port = relay.Port;
        var stop = stopping.Token;
        // Swift's Task<BrowserLocale?, Never>: it starts in a later turn, runs on the UI thread and always
        // ends with a value, so everyone who awaits it is released.
        TaskCompletionSource<BrowserLocale?> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = VaultTask.Run(async () =>
        {
            BrowserLocale? value = null;
            try { value = await Check(lookup, port, stop, relay, current, key); }
            finally { _ = result.TrySetResult(value); }
        });
        checks[key] = result.Task;
        return result.Task;
    }

    private async Task<BrowserLocale?> Check(Func<ushort, CancellationToken, Task<BrowserLocale?>> lookup, ushort port, CancellationToken stop,
        BrowserProxy relay, Guid current, string key)
    {
        BrowserLocale? found;
        try
        {
            try { found = await lookup(port, stop); }
            // Only Lock and Dispose cancel; the generation check below then drops the result, as in Swift.
            catch (OperationCanceledException) { found = null; }
        }
        finally { relay.Stop(); }
        if (generation != current) return null;
        _ = relays.Remove(key);
        _ = checks.Remove(key);
        Busy = busy.Remove(key);
        if (found is not null)
        {
            checkedAt[key] = DateTimeOffset.UtcNow;
            saved = saved.SetItem(key, found);
            cache.Save(saved);
            States = states.SetItem(key, new State.Found(found));
        }
        else
        {
            // Keep a location found earlier; the proxy may just be busy.
            States = states.SetItem(key, SavedStateOr(key, new State.Failed()));
        }
        return found ?? saved.Get(key);
    }

    /// <summary>
    /// The location for a browser launch. Uses the saved result, or waits for a
    /// check already running. Otherwise returns nothing at once and checks in
    /// the background for next time, so opening the browser never waits on it.
    /// </summary>
    public async Task<BrowserLocale?> LocaleAsync(ProxyEndpoint endpoint, CancellationToken cancellationToken = default)
    {
        var key = BrowserLocale.RouteKey(endpoint);
        if (saved.Get(key) is { } known) return known;
        if (checks.TryGetValue(key, out var running)) return await running.WaitAsync(cancellationToken);
        _ = Start(endpoint, key);
        return null;
    }

    /// <summary>
    /// For an account's own port, whose exit IP changes every so often: checks
    /// now and waits, so the browser opens with the timezone of the IP it will
    /// use. A check from the last few minutes is reused.
    /// </summary>
    public async Task<BrowserLocale?> CurrentLocaleAsync(ProxyEndpoint endpoint, CancellationToken cancellationToken = default)
    {
        var key = BrowserLocale.RouteKey(endpoint);
        var current = generation;
        BrowserLocale? Fresh()
        {
            if (saved.Get(key) is not { } known || !checkedAt.TryGetValue(key, out var date)
                || !((DateTimeOffset.UtcNow - date).TotalSeconds < FreshFor))
            {
                return null;
            }
            return known;
        }
        // A slow exit can miss one check, so try a second time before settling for an older answer.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (Fresh() is not null || generation != current) continue;
            var check = checks.TryGetValue(key, out var running) ? running : Start(endpoint, key);
            if (check is not null) _ = await check.WaitAsync(cancellationToken);
        }
        return Fresh() ?? saved.Get(key);
    }

    /// <summary>Seconds a finished check stays fresh for <see cref="CurrentLocaleAsync"/>.</summary>
    public const double FreshFor = 300;

    /// <summary>Stops check relays when Vault locks; results already found stay saved.</summary>
    public void Lock()
    {
        generation = Guid.NewGuid();
        stopping.Cancel();
        stopping.Dispose();
        stopping = new CancellationTokenSource();
        foreach (var relay in relays.Values) relay.Stop();
        relays.Clear();
        checks.Clear();
        Busy = ValueSet<string>.Empty;
        States = SavedStates();
    }

    /// <summary>Windows addition, called by <see cref="VaultModel.Dispose"/> at quit: as <see cref="Lock"/>.</summary>
    public void Dispose() => Lock();

    private ValueDictionary<string, State> SavedStates() => saved.MapValues(State (locale) => new State.Found(locale));

    private State SavedStateOr(string key, State otherwise) => saved.Get(key) is { } locale ? new State.Found(locale) : otherwise;

    private static bool IsValid(ProxyEndpoint endpoint)
    {
        try
        {
            _ = endpoint.ValidatedURL();
            return true;
        }
        catch (ProxyError) { return false; }
    }
}
