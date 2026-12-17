using System.Runtime.InteropServices;
using System.Text;

namespace Vault.Core;

/// <summary>
/// Windows passes a program one command-line string, not an argument vector. This type turns an
/// argument list into that string and back, by the rules of <c>CommandLineToArgvW</c> and the
/// Microsoft C runtime (which agree for everything produced here). Node and Chrome both follow
/// them. <b>cmd.exe and batch files do not</b>: never build a command line for them with this.
/// </summary>
internal static unsafe class WindowsCommandLine
{
    /// <summary>The longest command line <c>CreateProcess</c> accepts, in UTF-16 units, without the final NUL.</summary>
    public const int MaximumLength = 32766;

    /// <summary>
    /// The command line that makes a program see exactly <paramref name="executable"/> as its
    /// <c>argv[0]</c> and <paramref name="arguments"/> as the rest, whatever they contain (spaces,
    /// quotes, trailing backslashes, empty strings, any Unicode).
    /// Throws <see cref="ArgumentException"/> for a NUL character, for a quote in the executable
    /// path (Windows file names cannot hold one), or when the result is too long.
    /// </summary>
    public static string Build(string executable, IEnumerable<string> arguments)
    {
        ArgumentException.ThrowIfNullOrEmpty(executable);
        ArgumentNullException.ThrowIfNull(arguments);
        // argv[0] is parsed by a simpler rule than the others: a quoted program name ends at the
        // next quote and backslashes mean nothing. So it is always quoted and may hold no quote.
        if (executable.Contains('"', StringComparison.Ordinal) || executable.Contains('\0', StringComparison.Ordinal))
            throw new ArgumentException("The executable path holds a quote or a NUL character.", nameof(executable));
        var line = new StringBuilder();
        _ = line.Append('"').Append(executable).Append('"');
        foreach (var argument in arguments)
        {
            ArgumentNullException.ThrowIfNull(argument, nameof(arguments));
            if (argument.Contains('\0', StringComparison.Ordinal)) throw new ArgumentException("An argument holds a NUL character.", nameof(arguments));
            _ = line.Append(' ');
            AppendQuoted(line, argument);
        }
        if (line.Length > MaximumLength) throw new ArgumentException("The command line is longer than 32766 characters.", nameof(arguments));
        return line.ToString();
    }

    /// <summary>One argument, quoted and escaped so that it comes out of the parser unchanged.</summary>
    public static string Quote(string argument)
    {
        ArgumentNullException.ThrowIfNull(argument);
        if (argument.Contains('\0', StringComparison.Ordinal)) throw new ArgumentException("The argument holds a NUL character.", nameof(argument));
        var text = new StringBuilder();
        AppendQuoted(text, argument);
        return text.ToString();
    }

    /// <summary>
    /// Splits a command line into arguments exactly as the program that received it would
    /// (<c>CommandLineToArgvW</c>). An empty or blank command line gives an empty list.
    /// </summary>
    public static IReadOnlyList<string> Split(string commandLine)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        // For an empty string CommandLineToArgvW returns the path of the *current* program.
        if (commandLine.AsSpan().Trim(" \t").IsEmpty) return [];
        nint vector;
        int count;
        fixed (char* line = commandLine) vector = PlatformNative.CommandLineToArgvW(line, out count);
        if (vector == 0) throw PlatformException.FromLastError("CommandLineToArgvW");
        using var memory = new SafeLocalMemoryHandle(vector);
        var arguments = new string[count];
        var pointers = (char**)vector;
        for (var i = 0; i < count; i++) arguments[i] = new string(pointers[i]);
        return arguments;
    }

    private static void AppendQuoted(StringBuilder line, string argument)
    {
        if (argument.Length > 0 && argument.AsSpan().IndexOfAny(" \t\n\v\"") < 0)
        {
            _ = line.Append(argument);
            return;
        }
        _ = line.Append('"');
        for (var i = 0; ; i++)
        {
            var backslashes = 0;
            while (i < argument.Length && argument[i] == '\\')
            {
                i++;
                backslashes++;
            }
            if (i == argument.Length)
            {
                // Backslashes before the closing quote must be doubled, or they would escape it.
                _ = line.Append('\\', backslashes * 2);
                break;
            }
            if (argument[i] == '"')
                _ = line.Append('\\', backslashes * 2 + 1).Append('"');
            else
                _ = line.Append('\\', backslashes).Append(argument[i]);
        }
        _ = line.Append('"');
    }
}

/// <summary>
/// Builds the explicit environment of a child process. Nothing is inherited implicitly: a child
/// gets exactly the variables in the dictionary it is started with.
/// </summary>
internal static class ChildEnvironment
{
    /// <summary>
    /// The variables without which Windows programs misbehave even when they need nothing else
    /// (Winsock, the crypto provider and DLL loading look up <c>SystemRoot</c>). Give at least
    /// these to every child, the sandboxed helper included.
    /// </summary>
    public static readonly IReadOnlyList<string> SystemNames = ["SystemRoot", "windir", "SystemDrive"];

    /// <summary>
    /// What a desktop program such as Chrome expects to find: where the user's profile, settings and
    /// temporary files are, where programs are installed, and the search path. The Windows
    /// counterpart of the <c>HOME, USER, LOGNAME, TMPDIR, PATH, LANG, LC_ALL</c> list in the Swift code.
    /// </summary>
    public static readonly IReadOnlyList<string> DesktopNames =
    [
        "SystemRoot", "windir", "SystemDrive", "ComSpec", "PATH", "PATHEXT", "OS",
        "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "APPDATA", "LOCALAPPDATA", "TEMP", "TMP",
        "USERNAME", "USERDOMAIN", "COMPUTERNAME", "PUBLIC", "ALLUSERSPROFILE", "ProgramData",
        "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "CommonProgramFiles", "CommonProgramFiles(x86)", "CommonProgramW6432",
        "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE", "PROCESSOR_IDENTIFIER", "PROCESSOR_LEVEL", "PROCESSOR_REVISION",
    ];

    /// <summary>
    /// Copies the named variables from Vault's own environment (those that are set), then adds
    /// <paramref name="extra"/>, whose values win. Names are compared without regard to case, as
    /// Windows does.
    /// </summary>
    public static Dictionary<string, string> FromCurrent(IEnumerable<string> names, IReadOnlyDictionary<string, string>? extra = null)
    {
        ArgumentNullException.ThrowIfNull(names);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            if (Environment.GetEnvironmentVariable(name) is { } value) result[name] = value;
        }
        if (extra is not null)
        {
            foreach (var (name, value) in extra) result[name] = value;
        }
        return result;
    }

    /// <summary>
    /// The block <c>CreateProcess</c> takes: <c>NAME=value</c> strings, each ended by a NUL, sorted
    /// by name without regard to case, and one more NUL at the end. Throws
    /// <see cref="ArgumentException"/> for an empty name, a name holding <c>=</c>, a NUL anywhere,
    /// or two names that differ only in case.
    /// </summary>
    internal static char[] Block(IReadOnlyDictionary<string, string> variables)
    {
        ArgumentNullException.ThrowIfNull(variables);
        var names = new List<string>(variables.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in variables)
        {
            if (string.IsNullOrEmpty(name) || name.Contains('=', StringComparison.Ordinal) || name.Contains('\0', StringComparison.Ordinal))
                throw new ArgumentException("An environment variable name is empty or holds '=' or NUL.", nameof(variables));
            if (value is null || value.Contains('\0', StringComparison.Ordinal))
                throw new ArgumentException("An environment variable value is null or holds NUL.", nameof(variables));
            if (!seen.Add(name))
                throw new ArgumentException("Two environment variable names differ only in case.", nameof(variables));
            names.Add(name);
        }
        names.Sort(StringComparer.OrdinalIgnoreCase);
        var block = new StringBuilder();
        foreach (var name in names) _ = block.Append(name).Append('=').Append(variables[name]).Append('\0');
        // An empty block is two NULs; a block with entries ends with the last entry's NUL plus one.
        if (names.Count == 0) _ = block.Append('\0');
        _ = block.Append('\0');
        var chars = new char[block.Length];
        block.CopyTo(0, chars, 0, block.Length);
        return chars;
    }
}
