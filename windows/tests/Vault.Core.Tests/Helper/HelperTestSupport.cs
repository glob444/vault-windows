using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Text;

namespace Vault.Core.Tests;

/// <summary>
/// Every test that starts the private node.exe is in this collection, so they run one at a time and each can
/// check, when it ends, that no helper process is left.
/// </summary>
[CollectionDefinition(Name)]
public sealed class HelperCollection
{
    public const string Name = "Helper";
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
