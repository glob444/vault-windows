using Vault.Core;
using static Vault.Core.Tests.PlatformTestSupport;

namespace Vault.Core.Tests;

public sealed class PlatformProcessControlTests
{
    private const string StayAlive = "process.stdout.write('ready\\n'); setInterval(() => {}, 1000);";

    /// <summary>
    /// A program with one real window, like a browser has. It prints what its window is told:
    /// READY handle, QUERYENDSESSION reason, ENDSESSION 0|1, CLOSE. Modes: "agree" answers yes and
    /// exits when the session ends; "refuse" answers no; "hang" never answers. The window is
    /// off-screen, not in the taskbar and never takes the focus.
    /// </summary>
    private const string WindowScript = """
        param([string]$Mode)
        Add-Type -AssemblyName System.Windows.Forms
        Add-Type -ReferencedAssemblies System.Windows.Forms, System.Drawing -TypeDefinition @'
        using System;
        using System.Windows.Forms;
        public class ProbeForm : Form {
          public string Mode = "agree";
          protected override bool ShowWithoutActivation { get { return true; } }
          protected override CreateParams CreateParams {
            get { CreateParams p = base.CreateParams; p.ExStyle |= 0x08000080; return p; } // no activate, tool window
          }
          static void Say(string text) { Console.Out.WriteLine(text); Console.Out.Flush(); }
          protected override void OnShown(EventArgs e) { base.OnShown(e); Say("READY " + Handle.ToInt64()); }
          protected override void WndProc(ref Message m) {
            if (m.Msg == 0x11) { // WM_QUERYENDSESSION
              Say("QUERYENDSESSION " + (m.LParam.ToInt64() & 0xFFFFFFFFL).ToString("X"));
              if (Mode == "hang") { System.Threading.Thread.Sleep(System.Threading.Timeout.Infinite); }
              m.Result = (IntPtr)(Mode == "refuse" ? 0 : 1);
              return;
            }
            if (m.Msg == 0x16) { // WM_ENDSESSION
              Say("ENDSESSION " + m.WParam.ToInt64());
              m.Result = IntPtr.Zero;
              if (m.WParam != IntPtr.Zero) { Application.ExitThread(); }
              return;
            }
            if (m.Msg == 0x10) { Say("CLOSE"); } // WM_CLOSE
            base.WndProc(ref m);
          }
        }
        '@
        $form = New-Object ProbeForm
        $form.Mode = $Mode
        $form.Text = 'Vault platform test window'
        $form.ShowInTaskbar = $false
        $form.StartPosition = 'Manual'
        $form.Location = New-Object System.Drawing.Point(-32000, -32000)
        $form.Size = New-Object System.Drawing.Size(200, 100)
        [System.Windows.Forms.Application]::Run($form)
        'EXITED'
        """;

    private static async Task<(SandboxedProcess Process, nint Window)> StartWindowAsync(TempDirectory folder, string mode)
    {
        var process = StartPowerShell(folder, WindowScript, [mode]);
        try
        {
            var ready = await ReadUntilAsync(process.StandardOutput, "READY ");
            return (process, (nint)long.Parse(ready.AsSpan(6), System.Globalization.CultureInfo.InvariantCulture));
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }

    [Fact]
    public async Task TerminateEndsExactlyTheProcessNamed()
    {
        using var folder = new TempDirectory();
        using var process = StartNode(folder, StayAlive);
        Assert.Equal("ready", await ReadLineAsync(process.StandardOutput));

        // Same id, other start time: this is what a reused id looks like. Nothing happens.
        var impostor = process.Identity with { StartTime = process.Identity.StartTime.AddSeconds(1) };
        Assert.Equal(TerminateOutcome.NotRunning, ProcessControl.Terminate(impostor));
        Assert.True(process.IsRunning);

        Assert.Equal(TerminateOutcome.Terminated, ProcessControl.Terminate(process.Identity, exitCode: 7));
        Assert.Equal(7, await ExitCodeAsync(process));
        // Its id is still reserved (the test holds a handle), and it is reported as gone.
        Assert.Equal(TerminateOutcome.NotRunning, ProcessControl.Terminate(process.Identity));
        Assert.Equal(TerminateOutcome.NotRunning, ProcessControl.Terminate(new ProcessIdentity(0, DateTimeOffset.UtcNow)));
        Assert.Equal(TerminateOutcome.NotRunning, ProcessControl.Terminate(new ProcessIdentity(-5, DateTimeOffset.UtcNow)));
        Assert.Equal(TerminateOutcome.NotRunning, ProcessControl.Terminate(new ProcessIdentity(4, DateTimeOffset.UtcNow))); // System: not ours to name
    }

    [Fact]
    public async Task WaitForExitReturnsTheProcessesStillRunningWhenTheTimeIsUp()
    {
        using var folder = new TempDirectory();
        using var first = StartNode(folder, StayAlive);
        using var second = StartNode(folder, StayAlive);
        Assert.Equal("ready", await ReadLineAsync(first.StandardOutput));
        Assert.Equal("ready", await ReadLineAsync(second.StandardOutput));
        var gone = new ProcessIdentity(0, DateTimeOffset.UtcNow);
        var reused = first.Identity with { StartTime = first.Identity.StartTime.AddSeconds(1) };

        // Both run and nothing will stop them: whatever the timeout, both come back.
        Assert.Equal([first.Identity, second.Identity],
            await ProcessControl.WaitForExitAsync([first.Identity, second.Identity, first.Identity, gone, reused], TimeSpan.FromMilliseconds(50)));
        Assert.Equal([second.Identity, first.Identity], await ProcessControl.WaitForExitAsync([second.Identity, first.Identity], TimeSpan.Zero));
        Assert.Equal([first.Identity], await ProcessControl.WaitForExitAsync([first.Identity], TimeSpan.FromSeconds(-1)));

        first.Kill();
        _ = await ExitCodeAsync(first);
        Assert.Equal([second.Identity], await ProcessControl.WaitForExitAsync([first.Identity, second.Identity], TimeSpan.FromMilliseconds(50)));

        // The wait ends when the last process does, long before its time is up.
        var waiting = ProcessControl.WaitForExitAsync([first.Identity, second.Identity], TimeSpan.FromHours(1));
        second.Kill();
        Assert.Empty(await waiting.WaitAsync(Limit));
        Assert.Empty(await ProcessControl.WaitForExitAsync([], TimeSpan.FromHours(1)));
        Assert.Empty(await ProcessControl.WaitForExitAsync([gone, reused, first.Identity], TimeSpan.FromHours(1)).WaitAsync(Limit));
    }

    [Fact]
    public async Task WaitForExitCanBeCancelled()
    {
        using var folder = new TempDirectory();
        using var process = StartNode(folder, StayAlive);
        Assert.Equal("ready", await ReadLineAsync(process.StandardOutput));
        using var cancellation = new CancellationTokenSource();
        var waiting = ProcessControl.WaitForExitAsync([process.Identity], TimeSpan.FromHours(1), cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Limit));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ProcessControl.WaitForExitAsync([process.Identity], TimeSpan.FromHours(1), cancellation.Token));
        Assert.True(process.IsRunning);
        Assert.Throws<ArgumentNullException>(() => { _ = ProcessControl.WaitForExitAsync(null!, TimeSpan.Zero); });
    }

    [Fact]
    public async Task TopLevelWindowsFindsTheWindowOfAProcessAndOnlyOfThatProcess()
    {
        using var folder = new TempDirectory();
        var (process, window) = await StartWindowAsync(folder, "agree");
        using (process)
        {
            var windows = ProcessControl.TopLevelWindows(process.Identity);
            var form = Assert.Single(windows, item => item.Handle == window);
            Assert.True(form.IsVisible);
            Assert.StartsWith("WindowsForms10.Window", form.ClassName, StringComparison.Ordinal);
            Assert.Equal(windows.Count, windows.Select(item => item.Handle).Distinct().Count());
            // The same id with another start time is another process: no windows.
            Assert.Empty(ProcessControl.TopLevelWindows(process.Identity with { StartTime = process.Identity.StartTime.AddSeconds(1) }));
            // The test process itself has none of the child's windows.
            Assert.DoesNotContain(ProcessControl.TopLevelWindows(ProcessCatalog.Current().Identity), item => item.Handle == window);
            // The window never took the focus (it may be null when nothing has it, as on a locked PC).
            Assert.NotEqual(process.ProcessId, ProcessControl.ForegroundProcessId());

            process.Kill();
            _ = await ExitCodeAsync(process);
            Assert.Empty(ProcessControl.TopLevelWindows(process.Identity));
            Assert.Equal(0, ProcessControl.PostClose(process.Identity, includeHidden: true));
            Assert.Equal(default, ProcessControl.RequestEndSession(process.Identity, TimeSpan.FromSeconds(5)));
        }
    }

    [Fact]
    public async Task AProcessWithoutWindowsCannotBeAskedAnything()
    {
        using var folder = new TempDirectory();
        using var process = StartNode(folder, StayAlive);
        Assert.Equal("ready", await ReadLineAsync(process.StandardOutput));
        Assert.Empty(ProcessControl.TopLevelWindows(process.Identity));
        Assert.Equal(0, ProcessControl.PostClose(process.Identity, includeHidden: true));
        Assert.Equal(new EndSessionResult(0, 0, 0, 0, false), ProcessControl.RequestEndSession(process.Identity, TimeSpan.FromSeconds(5)));
        Assert.True(process.IsRunning);
    }

    [Fact]
    public async Task EndSessionRequestIsAskedThenToldAndAWellBehavedProgramExits()
    {
        using var folder = new TempDirectory();
        var (process, _) = await StartWindowAsync(folder, "agree");
        using (process)
        {
            var identity = process.Identity;
            var result = await Task.Run(() => ProcessControl.RequestEndSession(identity, Limit)).WaitAsync(Limit + Limit);
            Assert.True(result.Windows >= 1);
            Assert.True(result.Agreed >= 1, result.ToString());
            Assert.Equal(0, result.Refused);
            Assert.Equal(result.Windows, result.Agreed + result.Unanswered);
            Assert.True(result.EndSent);

            Assert.Equal("QUERYENDSESSION 80000000", await ReadUntilAsync(process.StandardOutput, "QUERYENDSESSION")); // ENDSESSION_LOGOFF
            Assert.Equal("ENDSESSION 1", await ReadUntilAsync(process.StandardOutput, "ENDSESSION"));
            Assert.Equal("EXITED", await ReadUntilAsync(process.StandardOutput, "EXITED"));
            Assert.Empty(await ProcessControl.WaitForExitAsync([identity], Limit));
            Assert.Equal(0, await ExitCodeAsync(process));
        }
    }

    [Fact]
    public async Task EndSessionReasonIsPassedOnToTheProgram()
    {
        using var folder = new TempDirectory();
        var (process, _) = await StartWindowAsync(folder, "agree");
        using (process)
        {
            var identity = process.Identity;
            var result = await Task.Run(() => ProcessControl.RequestEndSession(identity, Limit, EndSessionReason.CloseApplication)).WaitAsync(Limit + Limit);
            Assert.True(result.EndSent);
            Assert.Equal("QUERYENDSESSION 1", await ReadUntilAsync(process.StandardOutput, "QUERYENDSESSION"));
            Assert.Equal("ENDSESSION 1", await ReadUntilAsync(process.StandardOutput, "ENDSESSION"));
            Assert.Equal(0, await ExitCodeAsync(process));
        }
    }

    [Fact]
    public async Task ARefusedEndSessionIsCalledOffAndPostCloseThenClosesTheWindow()
    {
        using var folder = new TempDirectory();
        var (process, _) = await StartWindowAsync(folder, "refuse");
        using (process)
        {
            var identity = process.Identity;
            var result = await Task.Run(() => ProcessControl.RequestEndSession(identity, Limit)).WaitAsync(Limit + Limit);
            Assert.True(result.Refused >= 1, result.ToString());
            Assert.False(result.EndSent);
            Assert.Equal(result.Windows, result.Agreed + result.Refused + result.Unanswered);
            Assert.Equal("QUERYENDSESSION 80000000", await ReadUntilAsync(process.StandardOutput, "QUERYENDSESSION"));
            Assert.Equal("ENDSESSION 0", await ReadUntilAsync(process.StandardOutput, "ENDSESSION")); // "the session is not ending after all"
            Assert.True(process.IsRunning);

            // What clicking the close button does. Only the one visible window is addressed.
            Assert.Equal(1, ProcessControl.PostClose(identity));
            Assert.Equal("CLOSE", await ReadUntilAsync(process.StandardOutput, "CLOSE"));
            Assert.Equal("EXITED", await ReadUntilAsync(process.StandardOutput, "EXITED"));
            Assert.Equal(0, await ExitCodeAsync(process));
            Assert.Equal(0, ProcessControl.PostClose(identity));
        }
    }

    [Fact]
    public async Task AWindowThatNeverAnswersDoesNotBlockTheRequest()
    {
        using var folder = new TempDirectory();
        var (process, _) = await StartWindowAsync(folder, "hang");
        using (process)
        {
            var identity = process.Identity;
            // The budget is two seconds. The call must come back although the window never answers;
            // if it blocked, the wait below would fail after its (much longer) limit.
            var result = await Task.Run(() => ProcessControl.RequestEndSession(identity, TimeSpan.FromSeconds(2))).WaitAsync(Limit);
            Assert.True(result.Unanswered >= 1, result.ToString());
            Assert.Equal(0, result.Refused);
            Assert.True(result.EndSent);
            Assert.Equal("QUERYENDSESSION 80000000", await ReadUntilAsync(process.StandardOutput, "QUERYENDSESSION"));
            Assert.True(process.IsRunning);

            // Posting never waits either, and a process that ignores everything can still be ended.
            Assert.Equal(1, ProcessControl.PostClose(identity));
            Assert.Equal([identity], await ProcessControl.WaitForExitAsync([identity], TimeSpan.FromMilliseconds(50)));
            Assert.Equal(TerminateOutcome.Terminated, ProcessControl.Terminate(identity, exitCode: 9));
            Assert.Equal(9, await ExitCodeAsync(process));
            Assert.Empty(await ProcessControl.WaitForExitAsync([identity], Limit));
        }
    }
}
