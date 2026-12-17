using System.IO.Pipes;
using System.Text.Json;
using Vault.Core;
using static Vault.Core.Tests.PlatformTestSupport;

namespace Vault.Core.Tests;

public sealed class PlatformDetachedProcessTests
{
    [Fact]
    public async Task LaunchedProgramGetsExactlyTheArgumentsEnvironmentAndFolderGiven()
    {
        using var folder = new TempDirectory();
        var start = folder.File("start here");
        Directory.CreateDirectory(start);
        string[] arguments = ["--user-data-dir=C:\\some folder\\", "", "quote\"inside", "a\\\\b", "ünï 日本 😀", "--flag"];
        var environment = SystemEnvironment();
        environment["VAULT_TEST_VALUE"] = "é=1; \"quoted\"";
        var before = DateTimeOffset.UtcNow;
        await using var child = await DetachedNode.LaunchAsync(folder, arguments, environment, start);
        var after = DateTimeOffset.UtcNow;

        var report = child.Report.RootElement;
        Assert.Equal(arguments, report.GetProperty("argv").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal(child.Identity.ProcessId, report.GetProperty("pid").GetInt32());
        Assert.Equal(Environment.ProcessId, report.GetProperty("ppid").GetInt32());
        Assert.Equal(PlatformFiles.ResolveFinalPath(start), PlatformFiles.ResolveFinalPath(report.GetProperty("cwd").GetString()!), ignoreCase: true);
        var seen = report.GetProperty("env").EnumerateObject().ToDictionary(item => item.Name, item => item.Value.GetString(), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(environment.Keys.Order(StringComparer.OrdinalIgnoreCase), seen.Keys.Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        Assert.Equal("é=1; \"quoted\"", seen["VAULT_TEST_VALUE"]);

        // The identity is that of the program itself, not of some launcher in between.
        Assert.Equal(ProcessCatalog.Identify(child.Identity.ProcessId), child.Identity);
        Assert.InRange(child.Identity.StartTime, before.AddSeconds(-2), after.AddSeconds(2));
        Assert.True(ProcessCatalog.IsRunning(child.Identity));
        var entry = ProcessCatalog.Find(child.Identity, ProcessDetails.All);
        Assert.NotNull(entry);
        Assert.Equal(PlatformFiles.ResolveFinalPath(Node), PlatformFiles.ResolveFinalPath(entry.ExecutablePath!), ignoreCase: true);
        Assert.Equal(Environment.ProcessId, entry.ParentProcessId);
        // No window appears: a console program gets a hidden console of its own.
        Assert.DoesNotContain(ProcessControl.TopLevelWindows(child.Identity), window => window.IsVisible);
    }

    [Fact]
    public async Task WithoutAFolderTheProgramStartsInTheLaunchersCurrentFolder()
    {
        using var folder = new TempDirectory();
        await using var child = await DetachedNode.LaunchAsync(folder, [], SystemEnvironment(), null);
        Assert.Equal(PlatformFiles.ResolveFinalPath(Environment.CurrentDirectory),
            PlatformFiles.ResolveFinalPath(child.Report.RootElement.GetProperty("cwd").GetString()!), ignoreCase: true);
    }

    [Fact]
    public async Task LaunchedProgramIsNotInsideAJobOfTheLauncher()
    {
        using var folder = new TempDirectory();
        await using var child = await DetachedNode.LaunchAsync(folder, [], SystemEnvironment(), folder.Path);
        Assert.True(PlatformNative.IsProcessInJob(PlatformNative.GetCurrentProcess(), 0, out var launcherInJob));
        using var handle = PlatformNative.OpenProcess(PlatformNative.ProcessQueryLimitedInformation, false, (uint)child.Identity.ProcessId);
        Assert.False(handle.IsInvalid);
        Assert.True(PlatformNative.IsProcessInJob(handle, 0, out var childInJob));
        // When the test runner itself is inside a job, whether the child could leave it is that
        // job's decision; the launch above succeeded either way, which is the contract.
        if (launcherInJob == 0) Assert.Equal(0, childInJob);

        // Nor is it in the job of a sandboxed child started next to it: that one dies, this one stays.
        using (var sandboxed = StartNode(folder, "process.stdout.write('ready\\n'); setInterval(() => {}, 1000);"))
        {
            Assert.Equal("ready", await ReadLineAsync(sandboxed.StandardOutput));
            sandboxed.Kill();
            Assert.Equal(SandboxedProcess.KilledExitCode, await ExitCodeAsync(sandboxed));
        }
        Assert.True(ProcessCatalog.IsRunning(child.Identity));
    }

    [Fact]
    public async Task LaunchedProgramKeepsRunningUntilItIsStopped()
    {
        using var folder = new TempDirectory();
        var child = await DetachedNode.LaunchAsync(folder, [], SystemEnvironment(), folder.Path);
        try
        {
            Assert.True(ProcessCatalog.IsRunning(child.Identity));
            // Nothing the launcher holds keeps it alive or would end it: asked for by its identity, it goes.
            Assert.Equal(TerminateOutcome.Terminated, ProcessControl.Terminate(child.Identity));
            Assert.Empty(await ProcessControl.WaitForExitAsync([child.Identity], Limit));
            Assert.False(ProcessCatalog.IsRunning(child.Identity));
            Assert.Null(ProcessCatalog.Find(child.Identity));
            Assert.Equal(TerminateOutcome.NotRunning, ProcessControl.Terminate(child.Identity));
        }
        finally
        {
            await child.DisposeAsync();
        }
    }

    [Fact]
    public async Task WindowsAnswersAccessDeniedWhenAJobForbidsLeavingItAndStartsTheProgramInsideInstead()
    {
        // Launch first asks for a start outside Vault's job and, on "access denied", asks again
        // without. That second road can only be walked by a launcher that is itself inside a
        // job, which this test process is not and cannot become for one test. So the fact the
        // road rests on is checked where it can be: a program inside a job that forbids leaving
        // (every SandboxedProcess job does) makes the same two calls.
        using var folder = new TempDirectory();
        const string script = """
            Add-Type -TypeDefinition @'
            using System;
            using System.Runtime.InteropServices;
            public static class Spawn {
              [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
              struct STARTUPINFO { public int cb; public string reserved, desktop, title; public int x, y, xSize, ySize, xChars, yChars, fill, flags; public short show, reserved2; public IntPtr reserved3, input, output, error; }
              [StructLayout(LayoutKind.Sequential)]
              struct PROCESS_INFORMATION { public IntPtr process, thread; public int processId, threadId; }
              [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
              static extern bool CreateProcessW(string application, System.Text.StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes, bool inherit, uint flags, IntPtr environment, string directory, ref STARTUPINFO startup, out PROCESS_INFORMATION information);
              [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
              [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
              public static int Try(string application, uint flags) {
                STARTUPINFO startup = new STARTUPINFO();
                startup.cb = Marshal.SizeOf(typeof(STARTUPINFO));
                PROCESS_INFORMATION information;
                if (!CreateProcessW(application, new System.Text.StringBuilder("cmd.exe /d /c exit 0"), IntPtr.Zero, IntPtr.Zero, false, flags | 0x08000000, IntPtr.Zero, null, ref startup, out information))
                  return Marshal.GetLastWin32Error();
                WaitForSingleObject(information.process, 60000);
                CloseHandle(information.thread);
                CloseHandle(information.process);
                return 0;
              }
            }
            '@
            $cmd = "$env:SystemRoot\System32\cmd.exe"
            "RESULT breakaway=$([Spawn]::Try($cmd, 0x01000000)) plain=$([Spawn]::Try($cmd, 0))"
            """;
        using var process = StartPowerShell(folder, script);
        var errors = ReadTextToEndAsync(process.StandardError!);
        var output = await ReadTextToEndAsync(process.StandardOutput);
        Assert.True(await ExitCodeAsync(process) == 0, await errors);
        // CREATE_BREAKAWAY_FROM_JOB refused with ERROR_ACCESS_DENIED (5); the same start without it works.
        Assert.True(output.Contains("RESULT breakaway=5 plain=0", StringComparison.Ordinal), output + await errors);
    }

    [Fact]
    public void BadInputIsRejectedAndAMissingProgramIsReportedAsNotFound()
    {
        var environment = SystemEnvironment();
        Assert.Throws<ArgumentException>(() => DetachedProcess.Launch("node.exe", [], environment));
        Assert.Throws<ArgumentException>(() => DetachedProcess.Launch("", [], environment));
        Assert.Throws<ArgumentException>(() => DetachedProcess.Launch(Node, [], environment, "relative"));
        Assert.Throws<ArgumentException>(() => DetachedProcess.Launch(Node, ["nul\0"], environment));
        Assert.Throws<ArgumentException>(() => DetachedProcess.Launch(Node, [], new Dictionary<string, string> { ["A=B"] = "x" }));

        var missing = Assert.Throws<PlatformException>(() => DetachedProcess.Launch(Path.Combine(Path.GetTempPath(), "vault-no-such-program.exe"), [], environment));
        Assert.True(missing.IsNotFound);
        Assert.Equal("CreateProcess", missing.Operation);
        Assert.Throws<PlatformException>(() => DetachedProcess.Launch(Node, ["-e", "0"], environment,
            Path.Combine(Path.GetTempPath(), "vault-no-such-folder-" + Guid.NewGuid().ToString("N"))));
        // A folder is not a program. Windows says "access denied" for it, which is also the answer
        // that makes Launch try a second time; the error must still come out.
        var notAProgram = Assert.Throws<PlatformException>(() => DetachedProcess.Launch(Environment.SystemDirectory, [], environment));
        Assert.True(notAProgram.IsAccessDenied);
    }
}

/// <summary>
/// A detached Node process for tests. It has no pipes to its launcher, so it reports over a named
/// pipe it connects to by name. It ends when that pipe closes (which also happens if the test
/// runner dies), and after two minutes in any case: a failed test run leaves nothing behind.
/// </summary>
internal sealed class DetachedNode : IAsyncDisposable
{
    private const string Script = """
        const net = require('node:net');
        const [pipe, ...rest] = process.argv.slice(2);
        setTimeout(() => process.exit(4), 120000);
        const socket = net.connect(pipe);
        socket.on('connect', () => socket.write(JSON.stringify({ argv: rest, env: process.env, cwd: process.cwd(), pid: process.pid, ppid: process.ppid }) + '\n'));
        socket.on('error', () => process.exit(3));
        socket.on('close', () => process.exit(0));
        socket.resume();
        """;

    private readonly NamedPipeServerStream pipe;

    private DetachedNode(NamedPipeServerStream pipe, ProcessIdentity identity, JsonDocument report)
    {
        this.pipe = pipe;
        Identity = identity;
        Report = report;
    }

    public ProcessIdentity Identity { get; }

    /// <summary>What the child saw: argv (after the pipe name), env, cwd, pid, ppid.</summary>
    public JsonDocument Report { get; }

    public static async Task<DetachedNode> LaunchAsync(TempDirectory folder, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment,
        string? workingDirectory)
    {
        var script = folder.File("detached-" + Guid.NewGuid().ToString("N") + ".cjs");
        File.WriteAllText(script, Script);
        var name = "vault-test-" + Guid.NewGuid().ToString("N");
        var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        ProcessIdentity? identity = null;
        try
        {
            identity = DetachedProcess.Launch(Node, [script, @"\\.\pipe\" + name, .. arguments], environment, workingDirectory);
            await pipe.WaitForConnectionAsync().WaitAsync(Limit);
            var line = await ReadLineAsync(pipe);
            Assert.NotNull(line);
            return new DetachedNode(pipe, identity.Value, JsonDocument.Parse(line));
        }
        catch
        {
            pipe.Dispose();
            if (identity is { } started)
            {
                _ = ProcessControl.Terminate(started);
                _ = await ProcessControl.WaitForExitAsync([started], Limit);
            }
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Report.Dispose();
        pipe.Dispose(); // the child exits when it sees this
        _ = ProcessControl.Terminate(Identity); // and is not waited for politely
        var left = await ProcessControl.WaitForExitAsync([Identity], Limit);
        Assert.Empty(left);
    }
}
