using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vault.Core.Tests;

// Port of Tests/VaultCoreTests/BackpackWorkerTests.swift.
// - TestPrivatePipeAndCleanEnvironment uses the real relay, as in Swift; a missing runtime fails it instead of skipping.
// - snapshot.slots(afterUsing:) is SlotsAfterUsing, BackpackWorker.timeout(using:) is Timeout (see BackpackUtility.cs).
[Collection(HelperCollection.Name)]
public sealed class BackpackWorkerTests : IAsyncLifetime
{
    private static bool? Bool(JsonObject? value, string name) =>
        value?[name] is JsonValue item && item.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? item.GetValue<bool>() : null;

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => HelperTestSupport.AssertNoHelperLeftAsync();

    [Fact]
    public Task TestPrivatePipeAndCleanEnvironment() => HelperTestSupport.OnMainActor(async () =>
    {
        var runtime = HelperTestSupport.Runtime;
        using var folder = new TempDirectory();
        var script = HelperTestSupport.Script(folder, "pipe-test.cjs", """
            require('node:readline').createInterface({input: process.stdin}).once('line', line => {
              const value = JSON.parse(line);
              process.stdout.write(JSON.stringify({matches: value.password === 'test-pipe-secret', argv: process.argv.slice(2), injected: !!process.env.NODE_OPTIONS}) + '\n', () => process.exit(0));
            });
            """);
        var failures = new HelperFailures();
        var received = new HelperExpectation("Received helper response");
        var stopped = new HelperExpectation("Observed helper exit");
        using var worker = new BackpackWorker(runtime, script, receive: data =>
        {
            var bytes = data.ToArray();
            failures.Run(() =>
            {
                var value = VaultJson.ParseObject(bytes);
                Assert.True(Bool(value, "matches") == true);
                var argv = (value?["argv"] as JsonArray)?.Select(item => item!.GetValue<string>()).ToList();
                Assert.NotNull(argv);
                Assert.Empty(argv);
                Assert.True(Bool(value, "injected") == false);
            });
            received.Fulfill();
        }, stopped: stopped.Fulfill);
        worker.Send(new JsonObject { ["password"] = "test-pipe-secret" });
        await HelperTestSupport.Fulfillment([received, stopped], 5);
        failures.ThrowIfAny();
        worker.Cancel();
    });

    [Fact]
    public void TestUsableExpandersStopAtTheSlotLimit()
    {
        static BackpackSnapshot Snapshot(int slots, int owned) => new()
        {
            SteamID = "76561198000000000", Slots = slots, Occupied = 0, Premium = true,
            Expanders = Enumerable.Range(0, owned).Select(index => (100 + index).ToString(System.Globalization.CultureInfo.InvariantCulture)).ToValueList(),
            BeforeSlots = null,
        };
        Assert.Equal(5, Snapshot(slots: 300, owned: 5).UsableExpanders);
        Assert.Equal(2, Snapshot(slots: 3800, owned: 5).UsableExpanders);
        Assert.Equal(1, Snapshot(slots: 3950, owned: 5).UsableExpanders);
        Assert.Equal(0, Snapshot(slots: 4000, owned: 5).UsableExpanders);
        Assert.False(Snapshot(slots: 4000, owned: 5).CanExpand);
        Assert.False(Snapshot(slots: 300, owned: 0).CanExpand);
        Assert.Equal(40, Snapshot(slots: 50, owned: 60).UsableExpanders);
        Assert.Equal(600, Snapshot(slots: 300, owned: 5).SlotsAfterUsing(3));
        Assert.Equal(4000, Snapshot(slots: 3950, owned: 5).SlotsAfterUsing(1));
    }

    [Fact]
    public void TestBatchTimeoutFitsTheHelperLimitAndProgressDecodes()
    {
        Assert.Equal(130, BackpackWorker.Timeout(1));
        Assert.True(BackpackWorker.Timeout(40) <= NodeHelperProcess.MaxTimeout);
        var used = VaultJson.Decode<BackpackWorkerEvent>("""{"event":"progress","phase":"used","used":2,"slots":500}"""u8);
        Assert.Equal(2, used.Used); Assert.Equal(500, used.Slots);
        var @using = VaultJson.Decode<BackpackWorkerEvent>("""{"event":"progress","phase":"using","index":1,"total":3}"""u8);
        Assert.Equal(1, @using.Index); Assert.Equal(3, @using.Total);
    }
}
