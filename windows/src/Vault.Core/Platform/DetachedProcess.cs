using System.Runtime.InteropServices;

namespace Vault.Core;

/// <summary>
/// Starts a program that lives on by itself: the replacement for the <c>posix_spawn</c> call in
/// AccountBrowser.swift that starts Chrome. See README.md.
/// </summary>
internal static unsafe class DetachedProcess
{
    /// <summary>
    /// Starts <paramref name="executable"/> with exactly these arguments and exactly this
    /// environment, and returns at once with its identity.
    /// <list type="bullet">
    /// <item>The child does not end when Vault ends, and Vault keeps no handle to it.</item>
    /// <item>It inherits no handle from Vault, so no pipe, file or socket of Vault leaks into it.</item>
    /// <item>It gets no console window; a console program gets a hidden console of its own.</item>
    /// <item>If Vault runs inside a job that allows it, the child is started outside that job;
    /// if the job forbids it the child is started inside (it then shares the job's fate).</item>
    /// </list>
    /// </summary>
    /// <param name="executable">Full path. It is not searched for on the PATH.</param>
    /// <param name="arguments">The arguments after the program name.</param>
    /// <param name="environment">The child's whole environment; see <see cref="ChildEnvironment"/>.</param>
    /// <param name="workingDirectory">Full path, or null to start in Vault's current folder (what <c>posix_spawn</c> does).</param>
    public static ProcessIdentity Launch(string executable, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment,
        string? workingDirectory = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(executable);
        if (!Path.IsPathFullyQualified(executable)) throw new ArgumentException("The executable must be a full path.", nameof(executable));
        if (workingDirectory is not null && !Path.IsPathFullyQualified(workingDirectory))
            throw new ArgumentException("The working folder must be a full path.", nameof(workingDirectory));
        var commandLine = WindowsCommandLine.Build(executable, arguments);
        var block = ChildEnvironment.Block(environment);

        // New process group: the counterpart of POSIX_SPAWN_SETPGROUP. A Ctrl+C in a console that
        // Vault might be attached to never reaches the child.
        const uint flags = PlatformNative.CreateUnicodeEnvironment | PlatformNative.CreateNoWindow | PlatformNative.CreateNewProcessGroup;
        if (!TryCreate(executable, commandLine, block, workingDirectory, flags | PlatformNative.CreateBreakawayFromJob, out var information, out var error))
        {
            // Access denied is what Windows answers when Vault is in a job that forbids leaving it.
            // It is also what a real "may not run this program" looks like; then the second attempt
            // fails the same way and that error is reported.
            if (error != PlatformNative.ErrorAccessDenied || !TryCreate(executable, commandLine, block, workingDirectory, flags, out information, out error))
                throw new PlatformException("CreateProcess", error);
        }
        _ = PlatformNative.CloseHandle(information.Thread);
        using var process = new SafeKernelHandle(information.Process, ownsHandle: true);
        var started = ProcessCatalog.StartTime(process) ?? throw PlatformException.FromLastError("GetProcessTimes");
        return new ProcessIdentity((int)information.ProcessId, started);
    }

    private static bool TryCreate(string executable, string commandLine, char[] environment, string? workingDirectory, uint flags,
        out PlatformNative.ProcessInformation information, out int error)
    {
        PlatformNative.StartupInfo startup = default;
        startup.Size = (uint)sizeof(PlatformNative.StartupInfo);
        var mutableCommandLine = (commandLine + '\0').ToCharArray(); // CreateProcess may write into it
        PlatformNative.ProcessInformation created = default;
        bool succeeded;
        fixed (char* line = mutableCommandLine, block = environment)
        {
            // inheritHandles: false and no STARTF_USESTDHANDLES: the child's standard streams are
            // not Vault's. A console program gets those of its own hidden console; a windowed
            // program such as Chrome gets none. Either way output goes nowhere, like /dev/null.
            succeeded = PlatformNative.CreateProcessW(executable, line, 0, 0, inheritHandles: false, flags, block, workingDirectory, &startup, &created);
            error = succeeded ? 0 : Marshal.GetLastPInvokeError();
        }
        information = created;
        return succeeded;
    }
}
