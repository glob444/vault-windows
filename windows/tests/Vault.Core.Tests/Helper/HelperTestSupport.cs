using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json.Nodes;

namespace Vault.Core.Tests;

/// <summary>
/// Every test that starts the private node.exe is in this collection, so they run one at a time and each can
/// check, when it ends, that no helper process is left.
/// <para>
/// Some of these tests were ported with short limits (5 seconds for a start of the real login.cjs or worker.cjs).
/// <see cref="HelperWarmUp"/> loads both real scripts once before the first test of the collection, so that those
/// limits never measure the first start after a build (4.7 to 6.8 seconds on the development PC, against 0.8 to
/// 0.9 afterwards). The collection still runs beside the other collections: with the rest of this project running
/// in parallel the slowest of 45 starts of the real scripts took 1.74 seconds, and 2.56 with two copies of the
/// project running (Platform README, "Start times of the helper"), so the load of the other tests is not what the
/// limits are at risk from. Should that change, add
/// <c>DisableParallelization = true</c> here: xUnit then runs this collection after all the others.
/// </para>
/// </summary>
[CollectionDefinition(Name)]
public sealed class HelperCollection : ICollectionFixture<HelperWarmUp>
{
    public const string Name = "Helper";
}

/// <summary>
/// Loads the real login.cjs and worker.cjs once, exactly as Vault starts them (NodeHelperProcess: the same token,
/// job, Node switches and relay), before the first test of <see cref="HelperCollection"/>.
/// <para>
/// The first start after a build or a copy is slow for reasons that have nothing to do with the code under test:
/// Windows opens the scripts' folder to the helper once (an access entry spread over the roughly 4,500 files of
/// node_modules), and the antivirus reads node.exe and every module the first time they are opened. Each script
/// requires some hundreds of files. The tests that load the real scripts have limits of 5 seconds, ported from
/// Swift, which a first start can exceed on a slow or busy PC. This start has a generous limit instead; and when
/// even that is not enough, every test of the collection fails with the message below instead of with a timeout
/// that says nothing.
/// </para>
/// </summary>
public sealed class HelperWarmUp : IAsyncLifetime
{
    /// <summary>The limit for one first start: far above anything measured (see the Platform README).</summary>
    public static readonly TimeSpan WarmUpLimit = TimeSpan.FromMinutes(3);

    /// <summary>How long the first start of each script took, until its answer.</summary>
    public TimeSpan Login { get; private set; }

    public TimeSpan Worker { get; private set; }

    public async Task InitializeAsync()
    {
        // Requests both scripts refuse before they do anything: nothing is signed in, nothing leaves the PC.
        Login = await LoadAsync("login.cjs", new JsonObject
        {
            ["operation"] = "login", ["login"] = "", ["password"] = "", ["code"] = "", ["steamID"] = "76561198000000000",
        });
        Worker = await LoadAsync("worker.cjs", new JsonObject { ["operation"] = "invalid" });
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static async Task<TimeSpan> LoadAsync(string name, JsonObject request)
    {
        var elapsed = TimeSpan.Zero;
        await HelperTestSupport.OnMainActor(async () =>
        {
            var script = HelperTestSupport.UtilityScript(name);
            var answered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var clock = Stopwatch.StartNew();
            using var helper = new NodeHelperProcess(HelperTestSupport.Runtime, script,
                receive: data => { _ = answered.TrySetResult(Encoding.UTF8.GetString(data)); },
                stopped: () => { _ = stopped.TrySetResult(); });
            helper.Send(request);
            // The answer, or the end of the helper followed by whatever it still had to say, or the limit.
            var limit = Task.Delay(WarmUpLimit);
            if (await Task.WhenAny(answered.Task, stopped.Task, limit) == stopped.Task)
                _ = await Task.WhenAny(answered.Task, Task.Delay(TimeSpan.FromSeconds(1)));
            elapsed = clock.Elapsed;
            var running = helper.IsRunning;
            helper.Cancel();
            if (!answered.Task.IsCompleted)
            {
                Assert.Fail($"Warm-up of the helper tests: the real {name} gave no answer under the helper's sandbox after {elapsed.TotalSeconds:0.0} s "
                    + (running
                        ? $"(node.exe was still running; the limit is {WarmUpLimit.TotalSeconds:0} s). The PC is too slow or too busy for the helper tests."
                        : "(node.exe ended without a word: it could not start under the sandbox, or could not read its script; see "
                          + "\"What Node needs to start\" in src\\Vault.Core\\Platform\\README.md).")
                    + " The tests that load the real script have limits of 5 seconds and would fail for the same reason.");
            }
            var answer = await answered.Task;
            Assert.True(answer.Contains("\"error\"", StringComparison.Ordinal) && answer.Contains("INVALID_REQUEST", StringComparison.Ordinal),
                $"Warm-up of the helper tests: the real {name} answered a request it must refuse with something else ({answer.Length} bytes).");
        });
        await HelperTestSupport.AssertNoHelperLeftAsync();
        return elapsed;
    }
}

/// <summary>Helpers shared by the tests in this folder.</summary>
internal static class HelperTestSupport
{
    /// <summary>The upper bound for anything a test waits for; a test fails only if the event never happens.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Swift's <c>.build/tf2-runtime/node</c>. Swift skips the test when it is missing; here a missing runtime fails
    /// the test, so that a run without the runtime can never look like a pass.
    /// </summary>
    public static string Runtime
    {
        get
        {
            var path = Path.Combine(RepoPaths.Root, ".build", "tf2-runtime", "node.exe");
            if (!File.Exists(path))
                Assert.Fail($"The private Node runtime is missing ({path}). Run windows\\scripts\\prepare-tf2.ps1 first.");
            return path;
        }
    }

    /// <summary>A script of Resources\TF2Utility; fails the test when its node_modules have not been installed.</summary>
    public static string UtilityScript(string name)
    {
        var folder = Path.Combine(RepoPaths.Resources, "TF2Utility");
        if (!File.Exists(Path.Combine(folder, "node_modules", "steam-user", "package.json")))
            Assert.Fail($"Resources\\TF2Utility\\node_modules is missing under {RepoPaths.Root}. Run windows\\scripts\\prepare-tf2.ps1 first.");
        return Path.Combine(folder, name);
    }

    /// <summary>Writes a script as UTF-8 without a byte-order mark (Swift's <c>write(to:encoding: .utf8)</c>).</summary>
    public static string Script(TempDirectory folder, string name, string source)
    {
        var path = folder.File(name);
        File.WriteAllText(path, source, new UTF8Encoding(false));
        return path;
    }

    /// <summary>A <c>@MainActor</c> test body: it and every callback it sets up run on one serial context.</summary>
    public static Task OnMainActor(Func<Task> body) => ActorContext.CreateSerial().InvokeAsync(body);

    /// <summary>XCTest's <c>fulfillment(of:timeout:)</c>: fails the test unless every expectation is met in time.</summary>
    public static async Task Fulfillment(IEnumerable<HelperExpectation> expectations, double timeout)
    {
        var list = expectations.ToList();
        var all = Task.WhenAll(list.Select(item => item.Task));
        if (await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(timeout))) != all)
        {
            Assert.Fail("Not met in time: " + string.Join(", ", list.Where(item => !item.Task.IsCompleted).Select(item => item.Description)));
        }
        foreach (var item in list) item.AssertNotOverFulfilled();
    }

    /// <summary>Waits for a task, failing the test after <see cref="Limit"/>.</summary>
    public static async Task<T> Within<T>(Task<T> task, string what)
    {
        if (await Task.WhenAny(task, Task.Delay(Limit)) != task) Assert.Fail(what + " did not happen in time.");
        return await task;
    }

    public static async Task Within(Task task, string what)
    {
        if (await Task.WhenAny(task, Task.Delay(Limit)) != task) Assert.Fail(what + " did not happen in time.");
        await task;
    }

    /// <summary>The processes running the private runtime now.</summary>
    public static IReadOnlyList<ProcessIdentity> RunningHelpers()
    {
        var runtime = PlatformFiles.ResolveFinalPath(Runtime);
        return [.. ProcessCatalog.List(ProcessDetails.ExecutablePath)
            .Where(entry => string.Equals(entry.ExecutablePath, runtime, StringComparison.OrdinalIgnoreCase))
            .Select(entry => entry.Identity)];
    }

    /// <summary>
    /// No node.exe of the private runtime may outlive a test. A helper that was just cancelled gets its second of
    /// grace (Swift's SIGTERM-then-SIGKILL), so this waits for the processes to exit and fails if any remains.
    /// </summary>
    public static async Task AssertNoHelperLeftAsync()
    {
        var left = await ProcessControl.WaitForExitAsync(RunningHelpers(), Limit);
        Assert.Empty(left);
    }
}

/// <summary>
/// XCTestExpectation. Assertions made inside helper callbacks are recorded with <see cref="HelperFailures"/>,
/// because an exception thrown there would end up on the callback's context, not in the test.
/// </summary>
internal sealed class HelperExpectation(string description)
{
    private readonly TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int count;

    public string Description => description;

    public Task Task => done.Task;

    public int Count => Volatile.Read(ref count);

    public void Fulfill()
    {
        _ = Interlocked.Increment(ref count);
        _ = done.TrySetResult();
    }

    /// <summary>XCTestCase's expectations assert on over-fulfilment; so do these, always.</summary>
    public void AssertNotOverFulfilled() => Assert.True(Count <= 1, $"{description} was fulfilled {Count} times.");
}

/// <summary>Collects assertion failures raised inside callbacks and rethrows the first one in the test.</summary>
internal sealed class HelperFailures
{
    private readonly Lock gate = new();
    private readonly List<ExceptionDispatchInfo> failures = [];

    public void Run(Action body)
    {
        try { body(); }
        catch (Exception error)
        {
            lock (gate) failures.Add(ExceptionDispatchInfo.Capture(error));
        }
    }

    public void ThrowIfAny()
    {
        lock (gate)
        {
            if (failures.Count > 0) failures[0].Throw();
        }
    }
}

/// <summary>
/// A loopback listener in place of the browser relay, for the tests that check this package's own behaviour
/// without the transport engine. It accepts connections and counts them; it relays nothing.
/// </summary>
internal sealed class HelperFakeRelay : IVaultBrowserProxy
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly Lock gate = new();
    private readonly List<TcpClient> clients = [];
    private readonly TaskCompletionSource connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool audit;
    private int cancelled;

    public HelperFakeRelay(string? allowedHosts)
    {
        AllowedHosts = allowedHosts;
        listener.Start();
        Port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
        _ = AcceptAsync();
    }

    public string? AllowedHosts { get; }

    public ushort Port { get; }

    /// <summary>Completes when the helper has opened a connection.</summary>
    public Task Connected => connected.Task;

    public bool IsCancelled => Volatile.Read(ref cancelled) != 0;

    public void EnableDestinationAudit()
    {
        lock (gate) audit = true;
    }

    public string? CopyDestinations()
    {
        lock (gate) return audit ? "" : null;
    }

    public void Cancel()
    {
        if (Interlocked.Exchange(ref cancelled, 1) != 0) return;
        listener.Stop();
        lock (gate)
        {
            foreach (var client in clients) client.Dispose();
            clients.Clear();
        }
    }

    public void Dispose() => Cancel();

    private async Task AcceptAsync()
    {
        while (true)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(); }
            catch (SocketException) { return; }
            catch (ObjectDisposedException) { return; }
            lock (gate)
            {
                if (IsCancelled) { client.Dispose(); return; }
                clients.Add(client);
            }
            _ = connected.TrySetResult();
        }
    }
}

/// <summary>Creates <see cref="HelperFakeRelay"/>s through BrowserProxy's relay factory and remembers them.</summary>
internal sealed class HelperRelays
{
    private readonly Lock gate = new();
    private readonly List<HelperFakeRelay> created = [];

    public BrowserRelayFactory Factory => Create;

    public IReadOnlyList<HelperFakeRelay> Created
    {
        get { lock (gate) return [.. created]; }
    }

    public HelperFakeRelay Last => Created[^1];

    private HelperFakeRelay Create(string proxy, ReadOnlySpan<byte> username, ReadOnlySpan<byte> password, string? certificateAuthority,
        string? allowedHosts, string? blockedHosts)
    {
        var relay = new HelperFakeRelay(allowedHosts);
        lock (gate) created.Add(relay);
        return relay;
    }
}
