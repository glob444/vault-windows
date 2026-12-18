using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using Vault.App.Platform;
using Vault.App.Tests.Support;

namespace Vault.App.Tests;

[Collection(WpfCollection.Name)]
public sealed class PlatformWebContentTests
{
    private static string Page(string body) => "<!doctype html><html><head><meta charset=\"utf-8\"><title>page</title></head><body>" + body + "</body></html>";

    /// <summary>Everything a document could use to make the engine fetch something, without a content security policy in the way.</summary>
    private static string LeakyPage(PlatformHttpCounter server, bool withFrame = true) => "<!doctype html><html><head><meta charset=\"utf-8\"><title>page</title>"
        + "<link rel=\"stylesheet\" href=\"" + server.Address("style.css") + "\">"
        + "<link rel=\"preload\" as=\"image\" href=\"" + server.Address("preload.png") + "\">"
        + "<link rel=\"icon\" href=\"" + server.Address("icon.ico") + "\">"
        + "<style>@import url('" + server.Address("import.css") + "'); body { background: url('" + server.Address("background.png") + "'); }"
        + " @font-face { font-family: f; src: url('" + server.Address("font.woff") + "'); } p { font-family: f; }</style>"
        + "<script src=\"" + server.Address("script.js") + "\"></script>"
        + "<script>document.title = 'script ran'; new Image().src = '" + server.Address("from-script.png") + "';</script>"
        + "<meta http-equiv=\"refresh\" content=\"0; url=" + server.Address("refresh") + "\">"
        + "</head><body><p>text</p>"
        + "<img src=\"" + server.Address("image.png") + "\">"
        + "<noscript><img src=\"" + server.Address("noscript.png") + "\"></noscript>"
        + (withFrame ? "<iframe src=\"" + server.Address("frame.html") + "\"></iframe>" : "")
        + "<video src=\"" + server.Address("video.mp4") + "\" autoplay></video>"
        + "<object data=\"" + server.Address("object.bin") + "\"></object>"
        + "</body></html>";

    private sealed class Host : IDisposable
    {
        private readonly Window window;

        public Host(WebContentView view)
        {
            View = view;
            view.Ready += (_, _) => ReadyCount++;
            view.Failed += (_, _) => FailedCount++;
            window = PlatformTestWindow.Show(view);
        }

        public WebContentView View { get; }
        public int ReadyCount { get; private set; }
        public int FailedCount { get; private set; }

        public void WaitReady(int count = 1) => PlatformWait.Until(() => ReadyCount >= count || FailedCount > 0,
            "the web view to load its document", PlatformWait.Long);

        public void RequireReady(int count = 1)
        {
            WaitReady(count);
            Assert.True(FailedCount == 0, "The view failed: " + View.FailureDetail);
            Assert.Equal(WebContentState.Ready, View.State);
        }

        /// <summary>Asks the page from outside; this works although the page's own scripts are off.</summary>
        public string Evaluate(string script)
        {
            var task = View.Core!.ExecuteScriptAsync(script);
            PlatformWait.Until(() => task.IsCompleted, "the engine to answer", PlatformWait.Long);
            return task.GetAwaiter().GetResult();
        }

        public void Detach() => window.Content = null;

        public void Attach() => window.Content = View;

        public void Dispose()
        {
            window.Content = null;
            window.Close();
        }
    }

    private static void WaitForNoSessions()
    {
        var idle = WebContentSession.WhenIdle;
        PlatformWait.Until(() => idle.IsCompleted, "the engine to exit and its folder to be deleted", PlatformWait.Long);
    }

    [Theory]
    [InlineData("http://example.com/", true)]
    [InlineData("https://example.com/a?b", true)]
    [InlineData("HTTPS://EXAMPLE.COM", true)]
    [InlineData("ws://example.com", true)]
    [InlineData("ftp://example.com", true)]
    [InlineData("file:///C:/Windows/win.ini", true)]
    [InlineData("data:image/png;base64,AAAA", false)]
    [InlineData("about:blank", false)]
    [InlineData("//example.com/protocol-relative", false)]
    [InlineData("1http://example.com", false)]
    [InlineData("h2://example.com", false)]
    [InlineData("://x", false)]
    [InlineData("", false)]
    public void TheBlockerIsTheSwiftRule(string address, bool blocked)
    {
        // Swift: [{"trigger":{"url-filter":"^[a-zA-Z]+://"},"action":{"type":"block"}}]
        Assert.Equal(blocked, WebContentView.IsBlockedAddress(address));
        Assert.Equal(blocked, System.Text.RegularExpressions.Regex.IsMatch(address, "^[a-zA-Z]+://"));
    }

    [Fact]
    public void OnlyCopyAndSelectAllStayInTheMenu()
    {
        Assert.True(WebContentView.IsAllowedMenuItem("copy"));
        Assert.True(WebContentView.IsAllowedMenuItem("selectAll"));
        foreach (var name in new[] { "back", "forward", "reload", "saveAs", "print", "inspectElement", "share", "openLinkInNewWindow", "copyLinkLocation", "saveImageAs", "paste", "" })
        {
            Assert.False(WebContentView.IsAllowedMenuItem(name), name);
        }
    }

    [Fact]
    public void TheEngineIsStartedCutOffFromTheNetwork()
    {
        var arguments = WebContentSession.BrowserArguments(4711);
        Assert.Contains("--proxy-server=http://127.0.0.1:4711", arguments, StringComparison.Ordinal);
        Assert.Contains("--proxy-bypass-list=<-loopback>", arguments, StringComparison.Ordinal);
        Assert.Contains("--host-resolver-rules=\"MAP * ~NOTFOUND , EXCLUDE 127.0.0.1\"", arguments, StringComparison.Ordinal);
        Assert.Contains("--disable-background-networking", arguments, StringComparison.Ordinal);
        Assert.DoesNotContain("proxy", WebContentSession.BrowserArguments(null), StringComparison.Ordinal);
    }

    [Fact]
    public void AFolderBelongsToItsProcessOnlyWhileThatProcessRuns()
    {
        using var me = Process.GetCurrentProcess();
        var mine = WebContentSession.FolderName(Environment.ProcessId, me.StartTime.ToUniversalTime().Ticks);
        Assert.True(WebContentSession.IsFolderOfRunningProcess(mine + "-0a1b2c3d"));
        // The same process number, started at another time: a process that is gone and whose number was given out again.
        Assert.False(WebContentSession.IsFolderOfRunningProcess(WebContentSession.FolderName(Environment.ProcessId, 1) + "-0a1b2c3d"));
        Assert.False(WebContentSession.IsFolderOfRunningProcess("not-a-folder-of-ours"));
        Assert.False(WebContentSession.IsFolderOfRunningProcess("12"));
    }

    [Fact]
    public void LeftoverFoldersOfEndedProcessesAreRemoved()
    {
        using var folder = new PlatformTempFolder();
        using var me = Process.GetCurrentProcess();
        var abandoned = folder.Folder(WebContentSession.FolderName(Environment.ProcessId, 1) + "-00000000");
        File.WriteAllText(Path.Combine(abandoned, "file"), "x");
        var inUse = folder.Folder(WebContentSession.FolderName(Environment.ProcessId, me.StartTime.ToUniversalTime().Ticks) + "-11111111");

        WebContentSession.PurgeAbandonedFolders(folder.Path);

        StaTest.Run(() => PlatformWait.Until(() => !Directory.Exists(abandoned), "the abandoned folder to be deleted"));
        Assert.True(Directory.Exists(inUse));
        WebContentSession.PurgeAbandonedFolders(Path.Combine(folder.Path, "missing")); // Does not throw.
    }

    [Fact]
    public void WithoutADocumentNothingIsStarted() => StaTest.Run(() =>
    {
        using var host = new Host(new WebContentView());
        StaTest.Flush();
        Assert.Equal(WebContentState.Empty, host.View.State);
        Assert.Null(host.View.Browser);
        Assert.Null(host.View.FailureMessage);
        host.View.Html = "";
        Assert.Equal(WebContentState.Empty, host.View.State);
        Assert.Equal(0, host.ReadyCount + host.FailedCount);
    });

    [Fact]
    public void WithoutTheRuntimeTheViewSaysSo() => StaTest.Run(() =>
    {
        using var folder = new PlatformTempFolder();
        var noRuntime = folder.Folder("no runtime here");
        var root = folder.Folder("engine");
        Assert.Null(WebContentSession.RuntimeVersion(noRuntime));

        var view = new WebContentView
        {
            SessionSource = () => WebContentSession.CreateIsolatedAsync(new WebContentSessionOptions(BrowserExecutableFolder: noRuntime, RootFolder: root)),
            Html = Page("x"),
        };
        using var host = new Host(view);
        var states = new List<WebContentState>();
        view.StateChanged += (_, _) => states.Add(view.State);
        host.WaitReady();

        Assert.Equal(1, host.FailedCount);
        Assert.Equal(0, host.ReadyCount);
        Assert.Equal(WebContentState.RuntimeMissing, view.State);
        Assert.Equal(WebContentView.RuntimeMissingMessage, view.FailureMessage);
        Assert.NotNull(view.FailureDetail);
        Assert.Null(view.Browser);
        PlatformWait.Until(() => Directory.GetDirectories(root).Length == 0, "the unused engine folder to be deleted");
        Assert.True(Shell.IsWebAddress(WebContentView.RuntimeInstallerAddress));
    });

    [PlatformWebViewFact]
    public void ADocumentLoadsAndItsScriptsDoNotRun() => StaTest.Run(() =>
    {
        var view = new WebContentView { Html = Page("<p id=\"p\">Hello</p><script>document.title = 'script ran';</script><noscript><i id=\"n\">no script</i></noscript>") };
        using (var host = new Host(view))
        {
            Assert.Equal(WebContentState.Loading, view.State);
            host.RequireReady();
            Assert.Equal(1, host.ReadyCount);
            Assert.Equal(1, view.AnsweredRequests);
            Assert.Null(view.FailureMessage);

            Assert.Equal("\"Hello\"", host.Evaluate("document.getElementById('p').textContent"));
            Assert.Equal("\"page\"", host.Evaluate("document.title"));
            Assert.Equal("true", host.Evaluate("document.getElementById('n') !== null && document.getElementById('n').offsetWidth > 0"));

            var settings = view.Core!.Settings;
            Assert.False(settings.IsScriptEnabled);
            Assert.False(settings.AreDefaultScriptDialogsEnabled);
            Assert.False(settings.IsWebMessageEnabled);
            Assert.False(settings.AreHostObjectsAllowed);
            Assert.False(settings.AreDevToolsEnabled);
            Assert.False(settings.AreBrowserAcceleratorKeysEnabled);
            Assert.False(settings.IsBuiltInErrorPageEnabled);
            Assert.False(settings.IsStatusBarEnabled);
            Assert.False(settings.IsZoomControlEnabled);
            Assert.False(settings.IsPinchZoomEnabled);
            Assert.False(settings.IsSwipeNavigationEnabled);
            Assert.False(settings.IsGeneralAutofillEnabled);
            Assert.False(settings.IsPasswordAutosaveEnabled);
            Assert.False(settings.IsReputationCheckingRequired);
            Assert.True(view.Core.Profile.IsInPrivateModeEnabled);
            Assert.False(view.Browser!.AllowExternalDrop);

            // The same text again is not a new document (Swift: guard loadedHTML != html).
            view.Html = Page("<p id=\"p\">Hello</p><script>document.title = 'script ran';</script><noscript><i id=\"n\">no script</i></noscript>");
            StaTest.Flush();
            Assert.Equal(WebContentState.Ready, view.State);
            Assert.Equal(1, view.AnsweredRequests);
        }
        WaitForNoSessions();
    });

    private static Func<Task<WebContentSession>> EngineThatCouldReachTheNetwork(PlatformTempFolder folder, Action<WebContentSession> created) => async () =>
    {
        var session = await WebContentSession.CreateIsolatedAsync(new WebContentSessionOptions(RefuseNetwork: false, RootFolder: folder.Path));
        created(session);
        return session;
    };

    [PlatformWebViewFact]
    public void TheViewAloneStopsEverythingADocumentFetches() => StaTest.Run(() =>
    {
        // The first barrier alone: an engine that could reach the server, so only what the view does stands in the way.
        using var folder = new PlatformTempFolder();
        using var server = new PlatformHttpCounter();
        WebContentSession? session = null;
        var view = new WebContentView
        {
            SessionSource = EngineThatCouldReachTheNetwork(folder, created => session = created),
            Html = LeakyPage(server, withFrame: false),
        };
        using (var host = new Host(view))
        {
            host.RequireReady();
            // The page counts as loaded when everything it embeds has been asked for.
            Assert.True(view.BlockedRequests >= 8, "Only " + view.BlockedRequests + " requests were stopped.");
            Assert.Equal("\"page\"", host.Evaluate("document.title"));
            Assert.Equal("\"text\"", host.Evaluate("document.querySelector('p').textContent"));
            // The refresh is not even attempted: the document is sandboxed.
            Assert.Equal("\"complete\"", host.Evaluate("document.readyState")); // One round trip through the engine.
            Assert.Equal(0, view.BlockedNavigations);
            Assert.Equal(WebContentState.Ready, view.State);
            Assert.Equal(1, host.ReadyCount);
            Assert.Equal(0, server.Connections);
            Assert.Empty(server.Paths);
        }
        PlatformWait.Until(() => session!.Finished.IsCompleted, "the engine to exit", PlatformWait.Long);
        Assert.False(Directory.Exists(session!.UserDataFolder));
    });

    [PlatformWebViewFact]
    public void TheViewAloneStopsFramesAndNavigationButNotTheEnginesEarlyConnection() => StaTest.Run(() =>
    {
        // What the first barrier cannot do, measured: for a frame or a navigation the engine opens a
        // connection before it asks anybody, and sends nothing over it. No request arrives. In the app
        // that connection goes nowhere either, because the engine is cut off: the next but one test.
        using var folder = new PlatformTempFolder();
        using var server = new PlatformHttpCounter();
        WebContentSession? session = null;
        var view = new WebContentView
        {
            SessionSource = EngineThatCouldReachTheNetwork(folder, created => session = created),
            Html = Page("<p>text</p><iframe src=\"" + server.Address("frame.html") + "\"></iframe>"),
        };
        using (var host = new Host(view))
        {
            host.RequireReady();
            PlatformWait.Until(() => view.BlockedNavigations >= 1, "the frame to be stopped", PlatformWait.Long);

            var stopped = view.BlockedNavigations;
            view.Core!.Navigate(server.Address("navigate"));
            PlatformWait.Until(() => view.BlockedNavigations > stopped, "the navigation to be stopped", PlatformWait.Long);
            view.Core.Reload();
            PlatformWait.Until(() => view.BlockedNavigations > stopped + 1, "the reload to be stopped", PlatformWait.Long);
            Assert.Equal("\"complete\"", host.Evaluate("document.readyState")); // One round trip through the engine.

            Assert.Equal("\"text\"", host.Evaluate("document.querySelector('p').textContent"));
            Assert.Equal("false", host.Evaluate("(() => { try { return document.querySelector('iframe').contentDocument.body.childNodes.length > 0; } catch (e) { return false; } })()"));
            Assert.Equal(WebContentState.Ready, view.State);
            Assert.Equal(1, host.ReadyCount);
            Assert.Equal(0, host.FailedCount);
            Assert.Empty(server.Paths);
        }
        PlatformWait.Until(() => session!.Finished.IsCompleted, "the engine to exit", PlatformWait.Long);
    });

    [PlatformWebViewFact]
    public void TheSameDocumentDoesReachTheServerWhenTheBlockerIsOff() => StaTest.Run(() =>
    {
        // The proof that the tests above can fail: same engine settings, same document, the blocker switched off.
        using var folder = new PlatformTempFolder();
        using var server = new PlatformHttpCounter();
        WebContentSession? session = null;
        var view = new WebContentView
        {
            SessionSource = EngineThatCouldReachTheNetwork(folder, created => session = created),
            UnsafeAllowRequestsForTests = true,
            Html = LeakyPage(server),
        };
        using (var host = new Host(view))
        {
            host.RequireReady();
            PlatformWait.Until(() => server.Paths.Contains("/image.png") && server.Paths.Contains("/noscript.png") && server.Paths.Contains("/style.css"),
                "the unprotected page to fetch its picture and style sheet", PlatformWait.Long);
            // Scripts stay off whatever else is allowed, and so do frames and the refresh.
            Assert.DoesNotContain("/script.js", server.Paths);
            Assert.DoesNotContain("/from-script.png", server.Paths);
            Assert.DoesNotContain("/frame.html", server.Paths);
            Assert.DoesNotContain("/refresh", server.Paths);
            Assert.Equal("\"page\"", host.Evaluate("document.title"));
        }
        PlatformWait.Until(() => session!.Finished.IsCompleted, "the engine to exit", PlatformWait.Long);
    });

    [PlatformWebViewFact]
    public void TheEngineItselfCannotConnectAnywhere() => StaTest.Run(() =>
    {
        // The second barrier alone: the view's blocker is off, the engine is the one the app uses.
        using var server = new PlatformHttpCounter();
        var view = new WebContentView { UnsafeAllowRequestsForTests = true, Html = LeakyPage(server) };
        WebContentSession session;
        string engineFolder;
        using (var host = new Host(view))
        {
            host.RequireReady();
            session = WebContentSessionOf(view);
            engineFolder = session.UserDataFolder;
            Assert.StartsWith(WebContentSession.DefaultRootFolder, engineFolder, StringComparison.OrdinalIgnoreCase);
            Assert.True(Directory.Exists(engineFolder));
            PlatformWait.Until(() => session.RefusedConnections >= 1, "the engine's connection attempts to be refused", PlatformWait.Long);

            var refused = session.RefusedConnections;
            var stopped = view.BlockedNavigations;
            view.Core!.Navigate(server.Address("navigate"));
            PlatformWait.Until(() => view.BlockedNavigations > stopped, "the navigation to be stopped", PlatformWait.Long);
            PlatformWait.Until(() => session.RefusedConnections > refused, "the navigation's connection to be refused", PlatformWait.Long);
            Assert.Equal(0, server.Connections);
        }
        WaitForNoSessions();
        Assert.True(session.IsClosed);
        Assert.False(Directory.Exists(engineFolder));
        Assert.Equal(0, server.Connections);
    });

    [PlatformWebViewFact]
    public void AsTheAppUsesItNothingLeavesTheViewAtAll() => StaTest.Run(() =>
    {
        // Both barriers, as shipped: frames, refresh, navigation from outside, reload.
        using var server = new PlatformHttpCounter();
        var view = new WebContentView { Html = LeakyPage(server) };
        using (var host = new Host(view))
        {
            host.RequireReady();
            PlatformWait.Until(() => view.BlockedNavigations >= 1, "the frame to be stopped", PlatformWait.Long);
            var stopped = view.BlockedNavigations;
            view.Core!.Navigate(server.Address("navigate"));
            PlatformWait.Until(() => view.BlockedNavigations > stopped, "the navigation to be stopped", PlatformWait.Long);
            view.Core.Reload();
            PlatformWait.Until(() => view.BlockedNavigations > stopped + 1, "the reload to be stopped", PlatformWait.Long);
            view.Core.Navigate("https://vault.example/elsewhere");
            PlatformWait.Until(() => view.BlockedNavigations > stopped + 2, "the second navigation to be stopped", PlatformWait.Long);
            Assert.Equal("\"complete\"", host.Evaluate("document.readyState")); // One round trip through the engine.

            Assert.Equal("\"page\"", host.Evaluate("document.title"));
            Assert.Equal("\"text\"", host.Evaluate("document.querySelector('p').textContent"));
            Assert.Equal(WebContentState.Ready, view.State);
            Assert.Equal(1, host.ReadyCount);
            Assert.Equal(0, host.FailedCount);
            Assert.Equal(0, server.Connections);
            Assert.Empty(server.Paths);
        }
        WaitForNoSessions();
        Assert.Equal(0, server.Connections);
    });

    private static WebContentSession WebContentSessionOf(WebContentView view) => view.Session!;

    [PlatformWebViewFact]
    public void ANewDocumentReplacesTheOldOneAndOnlyTheLastOfSeveralLoads() => StaTest.Run(() =>
    {
        var view = new WebContentView { Html = Page("<p>first</p>") };
        using (var host = new Host(view))
        {
            // Changed before the engine has even started.
            view.Html = Page("<p>second</p>");
            host.RequireReady();
            Assert.Equal(1, host.ReadyCount);
            Assert.Equal("\"second\"", host.Evaluate("document.querySelector('p').textContent"));

            // Changed twice in a row with the engine running.
            view.Html = Page("<p>third</p>");
            Assert.Equal(WebContentState.Loading, view.State);
            view.Html = Page("<p>fourth</p>");
            host.RequireReady(2);
            StaTest.Flush();
            Assert.Equal(2, host.ReadyCount);
            Assert.Equal("\"fourth\"", host.Evaluate("document.querySelector('p').textContent"));

            // Larger than the engine takes as a string (2 MB), as large as Steam's answer may be (4 MB).
            var large = Page("<p>large</p><!--" + new string('x', 4_500_000) + "-->");
            view.Html = large;
            host.RequireReady(3);
            Assert.Equal("\"large\"", host.Evaluate("document.querySelector('p').textContent"));
            Assert.Equal("true", host.Evaluate("document.documentElement.outerHTML.length > 4500000"));

            // Text outside ASCII arrives whole.
            view.Html = Page("<p>Grüße, 你好, 🙂</p>");
            host.RequireReady(4);
            Assert.Equal("\"Grüße, 你好, 🙂\"", host.Evaluate("document.querySelector('p').textContent"));

            view.Html = null;
            Assert.Equal(WebContentState.Empty, view.State);
            Assert.Null(view.Browser);
        }
        WaitForNoSessions();
    });

    [PlatformWebViewFact]
    public void TakenOffTheScreenTheEngineViewIsClosedAndComesBack() => StaTest.Run(() =>
    {
        var view = new WebContentView { Html = Page("<p>again</p>"), CornerRadius = 12 };
        using (var host = new Host(view))
        {
            host.RequireReady();
            var first = view.Browser;
            Assert.NotNull(first);

            host.Detach();
            PlatformWait.Until(() => view.Browser is null, "the engine view to be closed");
            Assert.Equal(WebContentState.Loading, view.State);

            host.Attach();
            host.RequireReady(2);
            Assert.NotSame(first, view.Browser);
            Assert.Equal("\"again\"", host.Evaluate("document.querySelector('p').textContent"));

            view.Reload();
            Assert.Equal(WebContentState.Loading, view.State);
            host.RequireReady(3);
        }
        WaitForNoSessions();
    });

    [PlatformWebViewFact]
    public void TheCornersOfTheEngineWindowAreRounded() => StaTest.Run(() =>
    {
        var view = new WebContentView { Html = Page("<p>corners</p>"), CornerRadius = 12 };
        using (var host = new Host(view))
        {
            host.RequireReady();
            var window = view.Browser!.Handle;
            Assert.NotEqual(0, window);
            PlatformWait.Until(() => PlatformTestNative.RegionOf(window, 0, 0).Kind == 3, "the engine window to get its rounded shape");
            Assert.False(PlatformTestNative.RegionOf(window, 0, 0).ContainsPoint);
            Assert.True(PlatformTestNative.RegionOf(window, 40, 40).ContainsPoint);
            var scale = ScreenUnits.ScaleOf(window);
            var radius = ScreenUnits.ToPixels(12, scale);
            Assert.True(PlatformTestNative.RegionOf(window, radius, 1).ContainsPoint);

            view.CornerRadius = 0;
            Assert.Equal(0, PlatformTestNative.RegionOf(window, 0, 0).Kind);
        }
        WaitForNoSessions();
    });

    [PlatformWebViewFact]
    public void WhenTheEngineDiesTheViewFailsAndCanBeLoadedAgain() => StaTest.Run(() =>
    {
        var view = new WebContentView { Html = Page("<p>survivor</p>") };
        using (var host = new Host(view))
        {
            host.RequireReady();
            using (var engine = Process.GetProcessById((int)view.Core!.BrowserProcessId))
            {
                engine.Kill();
            }
            PlatformWait.Until(() => host.FailedCount > 0, "the view to notice that its engine is gone", PlatformWait.Long);

            Assert.Equal(1, host.FailedCount);
            Assert.Equal(WebContentState.Failed, view.State);
            Assert.Equal(WebContentView.FailedMessage, view.FailureMessage);
            Assert.Null(view.Browser);

            var failures = host.FailedCount;
            view.Reload();
            PlatformWait.Until(() => host.ReadyCount >= 2 || host.FailedCount > failures, "the view to load again", PlatformWait.Long);
            Assert.True(host.FailedCount == failures, "The second load failed: " + view.FailureDetail);
            Assert.Equal(WebContentState.Ready, view.State);
            Assert.Equal("\"survivor\"", host.Evaluate("document.querySelector('p').textContent"));
        }
        WaitForNoSessions();
    });

    [PlatformWebViewFact]
    public void TwoViewsShareOneEngineWhichEndsWithTheLastOfThem() => StaTest.Run(() =>
    {
        var one = new WebContentView { Html = Page("<p>one</p>") };
        var two = new WebContentView { Html = Page("<p>two</p>") };
        string folder;
        var hostOne = new Host(one);
        try
        {
            using (var hostTwo = new Host(two))
            {
                hostOne.RequireReady();
                hostTwo.RequireReady();
                Assert.Same(WebContentSessionOf(one), WebContentSessionOf(two));
                folder = WebContentSessionOf(one).UserDataFolder;
                Assert.Equal(one.Core!.BrowserProcessId, two.Core!.BrowserProcessId);
            }
            StaTest.Flush();
            Assert.True(Directory.Exists(folder));
            Assert.Equal("\"one\"", hostOne.Evaluate("document.querySelector('p').textContent"));
        }
        finally
        {
            hostOne.Dispose();
        }
        WaitForNoSessions();
        Assert.False(Directory.Exists(folder));
    });

    [Fact]
    public void TheMessagesAreTheSwiftOnesInWindowsWords()
    {
        Assert.Equal("The details viewer could not load. Try again.", WebContentView.FailedMessage);
        Assert.Contains("WebView2 Runtime", WebContentView.RuntimeMissingMessage, StringComparison.Ordinal);
        Assert.Equal(Encoding.UTF8.GetByteCount(WebContentView.RuntimeMissingMessage), WebContentView.RuntimeMissingMessage.Length);
    }
}
