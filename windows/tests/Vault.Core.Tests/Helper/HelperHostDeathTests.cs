using System.Globalization;
using System.Runtime.InteropServices;
using Vault.Core;
using Vault.Core.Tests;

namespace Vault.Core.Tests
{
    /// <summary>
    /// The process that owns a helper ends abruptly (as if Vault crashed or was ended from Task Manager): the helper's
    /// job closes with it and node.exe must not survive. The owner is a second .NET process: this test assembly run with
    /// <c>dotnet exec</c> and <see cref="HelperHostDeathHook"/> as its startup hook, which starts one helper and waits.
    /// </summary>
    [Collection(HelperCollection.Name)]
    public sealed class HelperHostDeathTests
    {
        [Fact]
        public async Task HelperEndsWhenItsOwnerProcessIsTerminated()
        {
            using var folder = new TempDirectory();
            var script = HelperTestSupport.Script(folder, "helper.cjs", "setInterval(() => {}, 1000);");
            var report = folder.File("report.txt");
            var assembly = typeof(HelperHostDeathTests).Assembly.Location;
            var dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "dotnet.exe"));
            Assert.True(File.Exists(dotnet), $"dotnet.exe was not found next to the running runtime ({dotnet}).");

            var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
                environment[(string)entry.Key] = (string)entry.Value!;
            environment["DOTNET_STARTUP_HOOKS"] = assembly;
            environment[HelperHostDeathHook.Variable] = string.Join('|', HelperTestSupport.Runtime, script, report);

            var host = DetachedProcess.Launch(dotnet, ["exec", assembly], environment, folder.Path);
            ProcessIdentity? helper = null;
            try
            {
                using (var timeout = new CancellationTokenSource(HelperTestSupport.Limit))
                {
                    while (!File.Exists(report))
                    {
                        Assert.True(ProcessCatalog.IsRunning(host), "The owner process ended before it started its helper.");
                        await Task.Delay(50, timeout.Token);
                    }
                }
                var processId = int.Parse(File.ReadAllText(report), NumberStyles.None, CultureInfo.InvariantCulture);
                helper = ProcessCatalog.Identify(processId);
                Assert.NotNull(helper);
                Assert.Equal(PlatformFiles.ResolveFinalPath(HelperTestSupport.Runtime), ProcessCatalog.ExecutablePath(processId), ignoreCase: true);

                _ = ProcessControl.Terminate(host);
                Assert.Empty(await ProcessControl.WaitForExitAsync([host], HelperTestSupport.Limit));
                Assert.Empty(await ProcessControl.WaitForExitAsync([helper.Value], TimeSpan.FromSeconds(5)));
            }
            finally
            {
                _ = ProcessControl.Terminate(host);
                if (helper is { } started) _ = ProcessControl.Terminate(started);
            }
        }
    }
}

/// <summary>
/// The owner side of <see cref="HelperHostDeathTests"/>. The runtime calls <c>Initialize</c> because the test sets
/// DOTNET_STARTUP_HOOKS for the process it starts; in every other run of this assembly the variable below is absent
/// and the hook is never called. It starts one helper, writes the helper's process ID, and waits to be terminated.
/// </summary>
#pragma warning disable CA1050 // The runtime looks for a type named StartupHook outside any namespace.
internal static class StartupHook
#pragma warning restore CA1050
{
    public static void Initialize() => HelperHostDeathHook.Run();
}

internal static class HelperHostDeathHook
{
    public const string Variable = "VAULT_HELPER_HOST_DEATH";

    public static void Run()
    {
        if (Environment.GetEnvironmentVariable(Variable) is not { } value) return;
        var parts = value.Split('|');
        var relays = new HelperRelays();
        var helper = ActorContext.CreateSerial().InvokeAsync(() =>
            new NodeHelperProcess(parts[0], parts[1], _ => { }, () => { }, proxyEndpoint: null, timeout: 100, auditDestinations: false, relays.Factory))
            .GetAwaiter().GetResult();
        var temporary = parts[2] + ".tmp";
        File.WriteAllText(temporary, helper.ProcessId.ToString(CultureInfo.InvariantCulture));
        File.Move(temporary, parts[2]);
        Thread.Sleep(Timeout.Infinite);
        GC.KeepAlive(helper);
    }
}
