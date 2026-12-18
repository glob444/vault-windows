using System.Globalization;

namespace Vault.Core;

// Port of Sources/VaultCore/AccountBrowser.swift.
//
// What is different on Windows, and why:
// - A process is known by its id AND its start time (Windows reuses ids at once), and by the path of the program
//   it really runs, which Windows reports. Swift has only the id and argv. BrowserProcessInfo carries both extra
//   values; every check and every action goes through them.
// - Chrome's helper processes on Windows are chrome.exe too and repeat --user-data-dir. Only the process without a
//   --type= switch is the browser (IsBrowser).
// - Profile folders are compared as Windows paths (SamePath), not as text.
// - There is no SIGINT. Vault asks the browser to end its session, which is the only request after which Chrome on
//   Windows keeps its session cookies (see RequestExitAsync). Because that takes seconds, closing is asynchronous:
//   Swift's close(profile:executable:grace:) is CloseAsync here.
// - launchArguments of BrowserLocale and one more switch (KeepSessionSwitch) differ; see there.

/// <summary>One process as Vault sees it. Equal when every value is equal.</summary>
public sealed record BrowserProcessInfo(int Pid, int ParentPID, ValueList<string> Arguments)
{
    /// <summary>
    /// When the process started. Together with <see cref="Pid"/> it names one process for ever; a value made by
    /// hand (tests) has none and names nothing that runs.
    /// </summary>
    public DateTimeOffset StartTime { get; init; }

    /// <summary>The full path of the program the process runs, as Windows reports it; null for a value made by hand.</summary>
    public string? ExecutablePath { get; init; }

    internal ProcessIdentity Identity => new(Pid, StartTime);
}

public static class AccountBrowser
{
    /// <summary>
    /// Chrome 158 gives a browser with its own profile folder a new cookie key and
    /// deletes every cookie saved under the old one, which signs the account out.
    /// With this feature off it keeps reading and writing the key older Chrome used.
    /// (The feature exists on macOS only; Chrome on Windows ignores the name.)
    /// </summary>
    public const string CookieKeyFeature = "KeychainKeyProviderUserDataDirProtection";

    /// <summary>Chrome reads only one <c>--disable-features</c> switch, so every feature goes here.</summary>
    public static IReadOnlyList<string> DisabledFeatures { get; } = ["MediaRouter", "Translate", "OptimizationHints", "InterestFeedContentSuggestions", CookieKeyFeature];

    public static IReadOnlyList<string> LowOverheadArguments { get; } =
    [
        "--disable-background-networking", "--disable-component-update", "--disable-sync",
        "--disable-default-apps", "--disable-breakpad", "--metrics-recording-only", "--mute-audio",
        "--process-per-site", "--renderer-process-limit=4",
        "--disable-features=" + string.Join(",", DisabledFeatures),
        "--disable-background-mode",
    ];

    public static string ProfileDirectory(string root, Guid accountID) => Path.Combine(root, accountID.UuidString().ToLowerInvariant());

    /// <summary>
    /// <c>brandExtension</c> loads only next to <c>extensionDirectory</c>. It reports the
    /// Google Chrome brand through the debugger API, which shows a banner in
    /// every window unless Chrome is told to stay quiet about it.
    /// </summary>
    public const string BrandFlag = "--silent-debugger-extension-api";

    /// <summary>
    /// Newer Chrome starts without the account's tabs and session cookies unless
    /// told to bring the last session back. Chrome ignores this for a new profile.
    /// </summary>
    public const string RestoreFlag = "--restore-last-session";

    /// <summary>
    /// Windows only. When the last window of a profile closes, Chrome on Windows deletes that profile's session
    /// cookies unless the profile's own start-up setting is "continue where you left off"; <see cref="RestoreFlag"/>
    /// does not count there, because Chrome honours it only while it starts. (Chrome on macOS never deletes them:
    /// it stays alive without windows.) This parameter of a Chrome feature makes "continue where you left off" the
    /// default setting, so the cookies also survive when the user closes the window. Chrome 159 honours it; a
    /// Chrome that does not know it ignores it, and then only a browser closed by Vault keeps its session cookies.
    /// </summary>
    public const string KeepSessionFeature = "SessionRestoreInfobar:continue_session/true";

    /// <summary>Chrome reads only one <c>--enable-features</c> switch, so every feature goes here.</summary>
    public const string KeepSessionSwitch = "--enable-features=" + KeepSessionFeature;

    /// <summary>
    /// Windows only. Chrome writes a change of its tabs to the profile 2.5 seconds after it happens
    /// (<c>kSaveDelay</c> of its session service). An end-of-session request ends Chrome at once, so Vault first
    /// waits this long: every tab that was open when Vault was asked to close the browser comes back.
    /// </summary>
    public const int SessionSaveMilliseconds = 3000;

    /// <summary>
    /// Windows only, in seconds. After the browser process has ended, its helpers end by themselves; the one that
    /// holds the cookies writes them out first. They get this long before <see cref="CloseAsync"/> stops what is left.
    /// </summary>
    public const double HelperExitWait = 5;

    public static IReadOnlyList<string> Arguments(string profile, string? extensionDirectory, Uri url, ushort? proxyPort = null, ushort? bridgePort = null,
        BrowserLocale? locale = null, string? brandExtension = null)
    {
        ArgumentNullException.ThrowIfNull(url);
        List<string> args = [$"--user-data-dir={profile}", "--profile-directory=Default", "--no-first-run", "--no-default-browser-check", RestoreFlag, KeepSessionSwitch,
            .. LowOverheadArguments];
        if (locale is not null) args.AddRange(locale.LaunchArguments);
        if (proxyPort is { } port)
        {
            args.AddRange([
                "--proxy-server=socks5://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture),
                "--proxy-bypass-list=<-loopback>" + (bridgePort is { } bridge ? ";http://127.0.0.1:" + bridge.ToString(CultureInfo.InvariantCulture) : ""),
                "--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE 127.0.0.1",
                "--disable-quic", "--dns-prefetch-disable",
                "--force-webrtc-ip-handling-policy=disable_non_proxied_udp", "--webrtc-ip-handling-policy=disable_non_proxied_udp",
            ]);
        }
        if (extensionDirectory is not null)
        {
            var paths = brandExtension is null ? extensionDirectory : extensionDirectory + "," + brandExtension;
            args.AddRange([$"--disable-extensions-except={paths}", $"--load-extension={paths}"]);
            if (brandExtension is not null) args.Add(BrandFlag);
        }
        // Chrome routes this URL to a new tab in the existing window for this
        // user-data directory, creating a window only when none is open.
        args.Add(url.OriginalString);
        return args;
    }

    /// <summary>
    /// Chrome ignores new network flags when a profile is already running. The
    /// brand counts too: it is what every request tells the site about the browser.
    /// </summary>
    public static bool MatchesNetwork(IReadOnlyList<string> arguments, IReadOnlyList<string> expected)
    {
        string[] prefixes = [BrandFlag, "--proxy-", "--host-resolver-rules=", "--disable-quic", "--dns-prefetch-disable", "--force-webrtc-ip-handling-policy",
            "--webrtc-ip-handling-policy=", BrowserLocale.Marker];
        HashSet<string> Network(IReadOnlyList<string> args) =>
            args.Where(arg => prefixes.Any(prefix => arg.StartsWith(prefix, StringComparison.Ordinal))).ToHashSet(StringComparer.Ordinal);
        return Network(arguments).SetEquals(Network(expected));
    }

    // MARK: Which process is whose

    private const string UserDataSwitch = "--user-data-dir=";

    /// <summary>The folder a process names with <c>--user-data-dir</c>, or null when it names none.</summary>
    public static string? UserDataDirectory(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        foreach (var argument in arguments)
        {
            if (argument.StartsWith(UserDataSwitch, StringComparison.Ordinal)) return argument[UserDataSwitch.Length..];
        }
        return null;
    }

    /// <summary>
    /// True when both name the same file or folder the way Windows sees it: letter case and the two separators
    /// do not matter, nor does a separator at the end, and a short (8.3) name or a link equals what it stands for.
    /// A path that is not complete (no drive) equals nothing: Vault cannot know what another program meant by it.
    /// </summary>
    public static bool SamePath(string first, string second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        if (Normalized(first) is not { } a || Normalized(second) is not { } b) return false;
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;
        // Only the file system knows that two different spellings are one place. It is asked only about two
        // paths on the same lettered drive: a command line of some other program never makes Vault open a
        // network path.
        if (!IsOnDrive(a) || char.ToUpperInvariant(a[0]) != char.ToUpperInvariant(b[0]) || !IsOnDrive(b)) return false;
        return Resolved(a) is { } x && Resolved(b) is { } y && string.Equals(x, y, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsOnDrive(string path) => path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\';

    private static string? Normalized(string path)
    {
        if (path.Length == 0 || path.Contains('\0', StringComparison.Ordinal) || !Path.IsPathFullyQualified(path)) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    private static string? Resolved(string path)
    {
        try { return Path.TrimEndingDirectorySeparator(PlatformFiles.ResolveFinalPath(path)); }
        catch (PlatformException) { return null; }
    }

    /// <summary>
    /// True for the browser process of this profile: it runs <paramref name="executable"/>, names the profile with
    /// <c>--user-data-dir</c>, and is not one of Chrome's helpers. (Swift: <c>arguments.first == executable.path
    /// &amp;&amp; arguments.contains(flag)</c>; on macOS the helpers are another program, on Windows they are
    /// chrome.exe with a <c>--type=</c> switch.)
    /// </summary>
    public static bool IsBrowser(BrowserProcessInfo process, string profile, string executable)
    {
        ArgumentNullException.ThrowIfNull(process);
        return new ProfileMatch(profile, executable).IsBrowser(process);
    }

    /// <summary>
    /// Answers for one profile and one program. The file system is asked once where the program really is, and
    /// once about each different folder name met in a command line; never once per process.
    /// </summary>
    private sealed class ProfileMatch(string profile, string executable)
    {
        private readonly Dictionary<string, bool> folders = new(StringComparer.Ordinal);
        private string?[]? programs;

        public bool IsBrowser(BrowserProcessInfo process)
        {
            // argv[0] is whatever the starter wrote; the path Windows reports is the program that really runs.
            var program = process.ExecutablePath ?? (process.Arguments.Count > 0 ? process.Arguments[0] : null);
            if (program is null || !RunsExecutable(program)) return false;
            var named = false;
            foreach (var argument in process.Arguments)
            {
                if (argument.StartsWith("--type=", StringComparison.Ordinal)) return false;
                if (!named && argument.StartsWith(UserDataSwitch, StringComparison.Ordinal)) named = Names(argument[UserDataSwitch.Length..]);
            }
            return named;
        }

        /// <summary>Windows reports a running program under its real location, so only <c>executable</c> needs resolving.</summary>
        private bool RunsExecutable(string program)
        {
            if (Normalized(program) is not { } path) return false;
            if (programs is null)
            {
                var written = Normalized(executable);
                programs = [written, written is not null && IsOnDrive(written) ? Resolved(written) : null];
            }
            return programs.Any(known => known is not null && string.Equals(known, path, StringComparison.OrdinalIgnoreCase));
        }

        private bool Names(string folder)
        {
            if (!folders.TryGetValue(folder, out var same)) folders[folder] = same = SamePath(folder, profile);
            return same;
        }
    }

    /// <summary>
    /// Exact matching avoids killing a similarly named profile or the user's
    /// personal Chrome. Include descendants even when they lack --user-data-dir.
    /// </summary>
    public static IReadOnlyList<BrowserProcessInfo> ProfileProcesses(IReadOnlyList<BrowserProcessInfo> processes, string profile, string executable)
    {
        ArgumentNullException.ThrowIfNull(processes);
        var match = new ProfileMatch(profile, executable);
        var selected = processes.Where(match.IsBrowser).Select(process => process.Pid).ToHashSet();
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var process in processes)
            {
                if (selected.Contains(process.ParentPID) && selected.Add(process.Pid)) changed = true;
            }
        }
        return [.. processes.Where(process => selected.Contains(process.Pid))];
    }

    /// <summary>
    /// The account whose profile folder under <paramref name="root"/> a process names with <c>--user-data-dir</c>,
    /// or null. (The app's <c>checkProxyTransition</c> does this with a text prefix; on Windows the folder is
    /// compared as a path.)
    /// </summary>
    public static Guid? ProfileAccountID(IReadOnlyList<string> arguments, string root)
    {
        if (UserDataDirectory(arguments) is not { } folder || Normalized(folder) is not { } full) return null;
        if (SwiftUuid.Parse(Path.GetFileName(full)) is not { } id || Path.GetDirectoryName(full) is not { } parent) return null;
        return SamePath(parent, root) ? id : null;
    }

    /// <summary>
    /// Creates the folder (and its missing parents) and refuses a link anywhere on the way to it below
    /// <paramref name="trustedRoot"/> (the whole path when null), as Swift refuses a symbolic link.
    /// Folders under <c>%LOCALAPPDATA%</c> already belong to the user alone, which is what mode 0700 asks for;
    /// the access list is left as Windows made it, because Chrome's own sandboxed processes need it that way.
    /// </summary>
    public static void CreateProfile(string directory, string? trustedRoot = null)
    {
        _ = Directory.CreateDirectory(directory);
        string? link;
        try { link = PlatformFiles.FindReparsePoint(directory, trustedRoot); }
        catch (ArgumentException) { throw AssistError.Unavailable; }
        if (link is not null || PlatformFiles.GetKind(directory) != PathKind.Directory) throw AssistError.Unavailable;
    }

    /// <summary>
    /// CreateProcess without inherited handles, console or job of Vault's: Chrome
    /// remains alive after Vault exits, and no credential is put in argv or env.
    /// The child gets the variables a desktop program needs (the Windows counterpart of Swift's
    /// HOME, USER, LOGNAME, TMPDIR, PATH, LANG, LC_ALL) and <paramref name="environment"/>.
    /// </summary>
    /// <returns>The process id of the browser.</returns>
    public static int Launch(string executable, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment = null) =>
        DetachedProcess.Launch(executable, arguments, ChildEnvironment.FromCurrent(ChildEnvironment.DesktopNames, environment)).ProcessId;

    /// <summary>The arguments of a running process as it sees them itself, or null when it is gone or may not be read.</summary>
    public static IReadOnlyList<string>? ProcessArguments(int pid) => ProcessCatalog.Arguments(pid);

    /// <summary>One running process of the current user, or null: for the process that owns the window in front.</summary>
    public static BrowserProcessInfo? ProcessInfo(int pid) => ProcessCatalog.Find(pid, ProcessDetails.All) is { } entry ? Info(entry) : null;

    /// <summary>The current user's processes whose arguments can be read.</summary>
    public static IReadOnlyList<BrowserProcessInfo> Processes()
    {
        IReadOnlyList<ProcessEntry> entries;
        try { entries = ProcessCatalog.List(ProcessDetails.All); }
        catch (PlatformException) { throw AssistError.Unavailable; }
        List<BrowserProcessInfo> result = new(entries.Count);
        foreach (var entry in entries)
        {
            if (Info(entry) is { } info) result.Add(info);
        }
        return result;
    }

    private static BrowserProcessInfo? Info(ProcessEntry entry) =>
        entry.Arguments() is { } arguments
            ? new BrowserProcessInfo(entry.ProcessId, entry.ParentProcessId, arguments.ToValueList()) { StartTime = entry.StartTime, ExecutablePath = entry.ExecutablePath }
            : null;

    // MARK: Closing

    /// <summary>
    /// Returns how many processes it stopped. <paramref name="grace"/> is how long the browser gets to leave by itself.
    /// </summary>
    public static async Task<int> CloseAsync(string profile, string executable, double grace = 2, CancellationToken cancellationToken = default)
    {
        var targets = ProfileProcesses(Processes(), profile, executable);
        var match = new ProfileMatch(profile, executable);
        // Ask the browser itself first and let it stop its own helpers. Stopping
        // the helpers first loses cookies Chrome has not written out yet.
        var roots = targets.Where(match.IsBrowser).ToList();
        var stopped = new HashSet<int>();
        var asked = await AskToLeaveAsync(roots, grace, cancellationToken).ConfigureAwait(false);
        stopped.UnionWith(asked.Select(root => root.Pid));
        if (asked.Count > 0)
        {
            var left = await ProcessControl.WaitForExitAsync(roots.Select(root => root.Identity), Seconds(grace), cancellationToken).ConfigureAwait(false);
            // A browser that left takes its helpers with it; the helper that holds the cookies writes them
            // out on its way. One that ignored the request gets no such patience.
            if (left.Count == 0)
                _ = await ProcessControl.WaitForExitAsync(targets.Select(process => process.Identity), Seconds(HelperExitWait), cancellationToken).ConfigureAwait(false);
        }
        // Close must still close. Whatever is left of the list read above is
        // stopped the old way, helpers first; a helper that lost its parent is
        // no longer found by a new walk.
        foreach (var process in targets.Reverse())
        {
            if (ProcessControl.Terminate(process.Identity) == TerminateOutcome.Terminated) _ = stopped.Add(process.Pid);
        }
        return stopped.Count;
    }

    /// <summary>
    /// Asks this profile's browser to leave and waits up to <paramref name="timeout"/> seconds for it and its
    /// helpers. Stops nothing by force. True when no process of the profile is left (also when none was running).
    /// This is what the app does before it starts the browser again with other switches; Swift sends SIGINT there
    /// and looks every 100 ms for 8 seconds.
    /// </summary>
    public static async Task<bool> RequestExitAsync(string profile, string executable, double timeout = 8, CancellationToken cancellationToken = default)
    {
        var targets = ProfileProcesses(Processes(), profile, executable);
        var match = new ProfileMatch(profile, executable);
        var roots = targets.Where(match.IsBrowser).ToList();
        _ = await AskToLeaveAsync(roots, timeout, cancellationToken).ConfigureAwait(false);
        var left = await ProcessControl.WaitForExitAsync(targets.Select(process => process.Identity), Seconds(timeout), cancellationToken).ConfigureAwait(false);
        return left.Count == 0;
    }

    /// <summary>
    /// How Vault asks a browser to leave: the end-of-session request Windows sends when the user signs out. Chrome
    /// answers by writing its settings out and ending at once, without closing a window, and that is why the
    /// session cookies stay whatever the profile's settings are: closing the last window (WM_CLOSE) is what makes
    /// Chrome on Windows delete them, and a terminated Chrome loses the cookies it has not written yet.
    /// Returns the browsers that were told.
    /// </summary>
    private static async Task<List<BrowserProcessInfo>> AskToLeaveAsync(List<BrowserProcessInfo> roots, double seconds, CancellationToken cancellationToken)
    {
        List<BrowserProcessInfo> told = [];
        // A browser with a window on screen has tabs. Give Chrome the time to put the latest change on disk.
        var withTabs = roots.Where(root => ProcessControl.TopLevelWindows(root.Identity).Any(window => window.IsVisible)).Select(root => root.Identity).ToList();
        if (withTabs.Count > 0)
            _ = await ProcessControl.WaitForExitAsync(withTabs, TimeSpan.FromMilliseconds(SessionSaveMilliseconds), cancellationToken).ConfigureAwait(false);
        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The request blocks until every window has answered or the time is up: never on the caller's thread.
            var result = await Task.Run(() => ProcessControl.RequestEndSession(root.Identity, Seconds(seconds)), cancellationToken).ConfigureAwait(false);
            if (result.EndSent) told.Add(root);
        }
        return told;
    }

    private static TimeSpan Seconds(double seconds) => double.IsNaN(seconds) || seconds <= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(Math.Min(seconds, 86_400));
}
