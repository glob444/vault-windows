using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vault.Core.Tests;

/// <summary>
/// Port of the <c>ProxyFixture</c> class in Tests/VaultCoreTests/ProxyTests.swift: runs
/// Tests/ProxyFixtures/proxy_server.py (local proxies, TLS servers and a direct-leak sentinel), which writes
/// its own certificate and reports its ports and certificate path on its first output line. Every event it
/// sees lands in events.jsonl in its folder. Closing its stdin ends it; Dispose also kills its process tree.
/// <para>Python is found as on Windows it is usually installed: <c>python</c>, then the launcher <c>py -3</c>.</para>
/// </summary>
public sealed class ProxyFixture : IDisposable
{
    /// <summary>How long the script may take to create its certificate and open its ports.</summary>
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);

    private readonly TempDirectory directory = new();
    private readonly Process process;

    public string Root => directory.Path;
    public IReadOnlyDictionary<string, int> Ports { get; }
    public string Certificate { get; }

    public ProxyFixture()
    {
        var script = Path.Combine(RepoPaths.SharedTests, "ProxyFixtures", "proxy_server.py");
        List<string> failures = [];
        foreach (var (executable, prefix) in new[] { ("python", Array.Empty<string>()), ("py", new[] { "-3" }) })
        {
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = false, // As in Swift: the script's errors go to the test's stderr.
                CreateNoWindow = true,
            };
            foreach (var argument in prefix) start.ArgumentList.Add(argument);
            start.ArgumentList.Add(script);
            start.ArgumentList.Add(Root);
            Process candidate;
            try
            {
                candidate = Process.Start(start) ?? throw new InvalidOperationException(executable + " did not start.");
            }
            catch (Win32Exception error)
            {
                failures.Add($"{executable}: {error.Message}");
                continue;
            }
            var line = ReadyLine(candidate);
            if (line is null || VaultJson.ParseObject(line) is not { } json)
            {
                // Not a working Python (for example the Microsoft Store alias, which prints a hint and exits): try the next one.
                failures.Add(line is null
                    ? $"{executable}: exited without a ready line (code {ExitCode(candidate)})."
                    : $"{executable}: printed \"{line}\" instead of the ready line.");
                Stop(candidate);
                continue;
            }
            Ports = json["ports"]!.AsObject().ToDictionary(pair => pair.Key, pair => pair.Value!.GetValue<int>());
            Certificate = json["certificate"]!.GetValue<string>();
            process = candidate;
            return;
        }
        directory.Dispose();
        throw new InvalidOperationException("Could not start Tests/ProxyFixtures/proxy_server.py. " + string.Join(" ", failures));
    }

    /// <summary>The first line of output, or null when the process ends first. Fails the test after <see cref="StartTimeout"/>.</summary>
    private static string? ReadyLine(Process candidate)
    {
        var read = candidate.StandardOutput.ReadLineAsync();
        if (!read.Wait(StartTimeout))
        {
            Stop(candidate);
            throw new TimeoutException("The proxy fixture did not report its ports within " + StartTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture) + " s.");
        }
        return read.Result;
    }

    private static string ExitCode(Process candidate) =>
        candidate.WaitForExit(5000) ? candidate.ExitCode.ToString(CultureInfo.InvariantCulture) : "still running";

    private static void Stop(Process candidate)
    {
        try { candidate.StandardInput.Close(); }
        catch (IOException) { } // The pipe is already gone when the process has exited.
        try
        {
            if (!candidate.HasExited) candidate.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { } // It exited between the check and the kill.
        _ = candidate.WaitForExit(10_000);
        candidate.Dispose();
    }

    public void Dispose()
    {
        Stop(process);
        directory.Dispose();
    }

    public ProxyEndpoint Endpoint(string name, string password = "fixture-password")
    {
        var proxy = new ProxyEndpoint
        {
            Host = "127.0.0.1",
            Port = Ports[name].ToString(CultureInfo.InvariantCulture),
            Kind = name.StartsWith("socks", StringComparison.Ordinal) ? ProxyEndpointKind.Socks5 : name == "https" ? ProxyEndpointKind.Https : ProxyEndpointKind.Http,
        };
        if (name is "auth" or "socks_auth") proxy = proxy with { Username = "fixture-user", Password = password };
        return proxy;
    }

    public SteamNetwork Network(string name, string password = "fixture-password")
    {
        var settings = new ProxySettings { Enabled = true, Endpoint = Endpoint(name, password) };
        var network = new SteamNetwork(Certificate);
        network.Configure(settings);
        return network;
    }

    public URLRequest Request(string path = "/", bool sentinel = false) =>
        new(sentinel
            ? string.Create(CultureInfo.InvariantCulture, $"https://127.0.0.1:{Ports["direct"]}{path}")
            : "https://vault-proxy-test.invalid" + path);

    /// <summary>Every event logged so far. A line still being written is skipped, as Swift's <c>compactMap</c> does.</summary>
    public IReadOnlyList<JsonObject> Events
    {
        get
        {
            byte[] data;
            try
            {
                // The script appends while tests read: share the file with its writer.
                using var stream = new FileStream(Path.Combine(Root, "events.jsonl"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var memory = new MemoryStream();
                stream.CopyTo(memory);
                data = memory.ToArray();
            }
            catch (FileNotFoundException) { data = []; }
            catch (DirectoryNotFoundException) { data = []; }
            List<JsonObject> events = [];
            foreach (var line in ((ReadOnlySpan<byte>)data).Split((byte)'\n'))
            {
                var bytes = data.AsSpan(line);
                if (bytes.IsEmpty) continue;
                try
                {
                    if (VaultJson.Parse(bytes, allowFragments: true) is JsonObject value) events.Add(value);
                }
                catch (JsonException) { }
            }
            return events;
        }
    }

    /// <summary>
    /// The Swift tests' wait: check up to <paramref name="attempts"/> times, <paramref name="milliseconds"/> apart,
    /// whether an event has arrived. The caller asserts the result.
    /// </summary>
    public async Task<bool> WaitForEventAsync(Func<JsonObject, bool> predicate, int attempts = 100, int milliseconds = 10)
    {
        for (var i = 0; i < attempts; i++)
        {
            if (Events.Any(predicate)) return true;
            await Task.Delay(milliseconds);
        }
        return Events.Any(predicate);
    }
}

/// <summary>Swift's <c>$0["key"] as? String</c> and <c>as? Int</c> on fixture events.</summary>
public static class ProxyFixtureEvent
{
    public static string? Text(this JsonObject value, string key) =>
        value[key] is JsonValue item && item.GetValueKind() == JsonValueKind.String ? item.GetValue<string>() : null;

    public static int? Number(this JsonObject value, string key) =>
        value[key] is JsonValue item && item.GetValueKind() == JsonValueKind.Number && item.TryGetValue<int>(out var number) ? number : null;

    public static bool Is(this JsonObject value, string eventName) => value.Text("event") == eventName;
}
