using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Vault.Core;

// Port of Sources/VaultCore/BackpackUtility.swift.
// - Swift's Int is 64 bits; these counts are int, as everywhere in the port's model. Arithmetic is done in 64 bits
//   so that no int input overflows where Swift's would not.
// - `slots(afterUsing:)` becomes SlotsAfterUsing: C# cannot have a method and a property both named Slots.
// - `timeout(using:)` becomes Timeout(count): `using` is a C# keyword.
// - BackpackWorker is IDisposable: Dispose() is Swift's deinit (see NodeHelperProcess).

public sealed record BackpackSnapshot
{
    [JsonPropertyName("steamID")] public required string SteamID { get; init; }
    [JsonPropertyName("slots")] public required int Slots { get; init; }
    [JsonPropertyName("occupied")] public required int Occupied { get; init; }
    [JsonPropertyName("premium")] public required bool Premium { get; init; }
    [JsonPropertyName("expanders")] public required ValueList<string> Expanders { get; init; }
    [JsonPropertyName("beforeSlots")] public int? BeforeSlots { get; init; }

    [JsonIgnore] public int FreeSlots => checked((int)Math.Max(0, (long)Slots - Occupied));

    /// <summary>Owned expanders that still add capacity: each adds 100 slots, up to 4,000.</summary>
    [JsonIgnore] public int UsableExpanders => (int)Math.Min(Expanders.Count, Math.Max(0, (MaxSlots - (long)Slots + 99) / 100));

    [JsonIgnore] public bool CanExpand => UsableExpanders > 0;

    public const int MaxSlots = 4000;

    /// <summary>Slots after using <paramref name="count"/> expanders.</summary>
    public int SlotsAfterUsing(int count) => (int)Math.Min(MaxSlots, Slots + 100L * Math.Max(0, count));
}

public sealed record BackpackWorkerEvent
{
    [JsonPropertyName("event")] public required string Event { get; init; }
    [JsonPropertyName("phase")] public string? Phase { get; init; }
    [JsonPropertyName("code")] public string? Code { get; init; }
    [JsonPropertyName("waitForNext")] public bool? WaitForNext { get; init; }
    /// <summary>Batch use: the item being sent (0-based) out of <see cref="Total"/>.</summary>
    [JsonPropertyName("index")] public int? Index { get; init; }
    [JsonPropertyName("total")] public int? Total { get; init; }
    /// <summary>Batch use: expanders confirmed used so far, and the capacity after them.</summary>
    [JsonPropertyName("used")] public int? Used { get; init; }
    [JsonPropertyName("slots")] public int? Slots { get; init; }
}

/// <summary>
/// The helper's only transport is inherited pipes. Secrets never enter process
/// arguments, environment variables, URLs, or persistent helper configuration.
/// </summary>
public sealed class BackpackWorker : IDisposable
{
    private readonly NodeHelperProcess helper;

    public bool IsRunning => helper.IsRunning;

    /// <summary>
    /// Helper time limit for a run that uses <paramref name="count"/> expanders (0 for a check).
    /// It outlasts the helper's own 90-second setup and 30-second-per-item
    /// limits, so the helper reports how far it got before it is stopped.
    /// </summary>
    public static double Timeout(int count) => 100 + 30 * (double)Math.Max(0, count);

    public BackpackWorker(string runtime, string script, Action<ReadOnlySpan<byte>> receive, Action stopped,
        ProxyEndpoint? proxyEndpoint = null, double timeout = 100)
        : this(runtime, script, receive, stopped, proxyEndpoint, timeout, relays: null) { }

    internal BackpackWorker(string runtime, string script, Action<ReadOnlySpan<byte>> receive, Action stopped,
        ProxyEndpoint? proxyEndpoint, double timeout, BrowserRelayFactory? relays) =>
        helper = new NodeHelperProcess(runtime, script, receive, stopped, proxyEndpoint, timeout, auditDestinations: false, relays);

    public void Send(JsonObject @object) => helper.Send(@object);

    public void Cancel() => helper.Cancel();

    /// <summary>Swift's deinit: stops the helper without reporting it and frees its relay.</summary>
    public void Dispose() => helper.Dispose();

    /// <summary>For tests: the helper's exit.</summary>
    internal Task<int> Exited => helper.Exited;
}
