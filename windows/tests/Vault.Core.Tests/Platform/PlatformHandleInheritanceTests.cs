using System.IO.Pipes;
using Vault.Core;
using static Vault.Core.Tests.PlatformTestSupport;

namespace Vault.Core.Tests;

/// <summary>
/// Proves that nothing of the launcher's reaches a child except what was meant to. The test holds
/// an inheritable event and gives the child its raw handle value; a child that inherited the
/// event can signal it through that value, a child that did not cannot. The control starts a
/// child the careless way (inherit everything), which would also pick up any handle another test
/// happens to make inheritable at that moment, so these tests run alone.
/// </summary>
[Collection(PlatformSerialCollection.Name)]
public sealed class PlatformHandleInheritanceTests
{
    private const string Probe = """
        param([string]$PipeName, [long]$Handle)
        Add-Type -Namespace Probe -Name Native -MemberDefinition '[DllImport("kernel32.dll")] public static extern bool SetEvent(IntPtr handle);'
        $set = [Probe.Native]::SetEvent([IntPtr]$Handle)
        if ($PipeName -eq 'stdout') { "RESULT set=$set" }
        else {
          $pipe = New-Object System.IO.Pipes.NamedPipeClientStream('.', $PipeName, [System.IO.Pipes.PipeDirection]::InOut)
          $pipe.Connect(60000)
          $bytes = [Text.Encoding]::UTF8.GetBytes("RESULT set=$set`n")
          $pipe.Write($bytes, 0, $bytes.Length)
          $pipe.Flush()
          $pipe.WaitForPipeDrain()
          $pipe.Dispose()
        }
        """;

    private static EventWaitHandle InheritableEvent(out string handleValue)
    {
        var signal = new EventWaitHandle(false, EventResetMode.ManualReset);
        try
        {
            Assert.True(PlatformNative.SetHandleInformation(signal.SafeWaitHandle, PlatformNative.HandleFlagInherit, PlatformNative.HandleFlagInherit));
            handleValue = signal.SafeWaitHandle.DangerousGetHandle().ToInt64().ToString(System.Globalization.CultureInfo.InvariantCulture);
            return signal;
        }
        catch
        {
            signal.Dispose();
            throw;
        }
    }

    private static string WriteProbe(TempDirectory folder)
    {
        var path = folder.File("probe-" + Guid.NewGuid().ToString("N") + ".ps1");
        File.WriteAllText(path, Probe, new System.Text.UTF8Encoding(true));
        return path;
    }

    private static string[] PowerShellArguments(string script, string pipeName, string handleValue) =>
        ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, pipeName, handleValue];

    [Fact]
    public async Task SandboxedChildInheritsNothingButItsThreeStreams()
    {
        using var folder = new TempDirectory();
        using var signal = InheritableEvent(out var handleValue);
        using var process = StartPowerShell(folder, Probe, ["stdout", handleValue]);
        var errors = ReadTextToEndAsync(process.StandardError!);
        var output = await ReadTextToEndAsync(process.StandardOutput);
        Assert.True(await ExitCodeAsync(process) == 0, await errors);
        Assert.True(output.Contains("RESULT set=", StringComparison.Ordinal), output + await errors);
        Assert.False(signal.WaitOne(0), "The child could signal an event it must not have inherited.");
    }

    [Fact]
    public async Task DetachedChildInheritsNothingAtAll()
    {
        using var folder = new TempDirectory();
        using var signal = InheritableEvent(out var handleValue);
        var name = "vault-test-" + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var identity = DetachedProcess.Launch(PowerShell, PowerShellArguments(WriteProbe(folder), name, handleValue), DesktopEnvironment(), folder.Path);
        try
        {
            await pipe.WaitForConnectionAsync().WaitAsync(Limit);
            Assert.StartsWith("RESULT set=", await ReadLineAsync(pipe), StringComparison.Ordinal);
            Assert.False(signal.WaitOne(0), "The child could signal an event it must not have inherited.");
            Assert.Empty(await ProcessControl.WaitForExitAsync([identity], Limit)); // the script is finished: it ends by itself
        }
        finally
        {
            _ = ProcessControl.Terminate(identity);
            _ = await ProcessControl.WaitForExitAsync([identity], Limit);
        }
    }

    [Fact]
    public unsafe void ControlAChildStartedTheCarelessWayDoesInheritTheEvent()
    {
        // Without this the two tests above would pass even if the probe could never work.
        using var folder = new TempDirectory();
        using var signal = InheritableEvent(out var handleValue);
        var commandLine = (WindowsCommandLine.Build(PowerShell, PowerShellArguments(WriteProbe(folder), "stdout", handleValue)) + '\0').ToCharArray();
        var environment = ChildEnvironment.Block(DesktopEnvironment());
        PlatformNative.StartupInfo startup = default;
        startup.Size = (uint)sizeof(PlatformNative.StartupInfo);
        PlatformNative.ProcessInformation information = default;
        bool created;
        fixed (char* line = commandLine, block = environment)
        {
            created = PlatformNative.CreateProcessW(PowerShell, line, 0, 0, inheritHandles: true,
                PlatformNative.CreateUnicodeEnvironment | PlatformNative.CreateNoWindow, block, folder.Path, &startup, &information);
        }
        Assert.True(created);
        _ = PlatformNative.CloseHandle(information.Thread);
        using var process = new SafeKernelHandle(information.Process, ownsHandle: true);
        try
        {
            Assert.True(signal.WaitOne(Limit), "A child that inherits everything must be able to signal the event.");
            Assert.Equal(PlatformNative.WaitObject0, PlatformNative.WaitForSingleObject(process, (uint)Limit.TotalMilliseconds));
        }
        finally
        {
            _ = PlatformNative.TerminateProcess(process, 1);
            _ = PlatformNative.WaitForSingleObject(process, (uint)Limit.TotalMilliseconds);
        }
    }
}
