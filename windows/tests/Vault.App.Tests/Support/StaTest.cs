using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Threading;
using Vault.App.Design;

namespace Vault.App.Tests.Support;

/// <summary>
/// Runs WPF test code on one long-lived STA thread that owns a WPF <see cref="Application"/> with the
/// design kit loaded, as the real app has. WPF objects belong to the thread that made them, so every
/// test that touches WPF goes through <see cref="Run(Action)"/> and sits in the <see cref="WpfCollection"/>
/// (one at a time).
/// </summary>
public static class StaTest
{
    private static readonly Lazy<Dispatcher> Ui = new(Start, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>The dispatcher of the UI thread.</summary>
    public static Dispatcher Dispatcher => Ui.Value;

    /// <summary>Runs <paramref name="action"/> on the UI thread and rethrows what it throws.</summary>
    public static void Run(Action action) => Run<object?>(() => { action(); return null; });

    /// <summary>Runs <paramref name="function"/> on the UI thread and returns its result.</summary>
    public static T Run<T>(Func<T> function)
    {
        ExceptionDispatchInfo? failure = null;
        T result = default!;
        Dispatcher.Invoke(() =>
        {
            try { result = function(); }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
        });
        failure?.Throw();
        return result;
    }

    /// <summary>
    /// Runs asynchronous UI code to completion on the UI thread, pumping the dispatcher meanwhile (so
    /// awaits that continue on the UI thread, bindings and layout all run). Fails after <paramref name="timeout"/>.
    /// </summary>
    public static void RunAsync(Func<Task> function, TimeSpan? timeout = null) => Run(() =>
    {
        var task = function();
        PumpUntil(() => task.IsCompleted, timeout ?? TimeSpan.FromSeconds(10), "the asynchronous test code to finish");
        task.GetAwaiter().GetResult();
    });

    /// <summary>
    /// Pumps the dispatcher until <paramref name="condition"/> holds. Call it on the UI thread (inside
    /// <see cref="Run(Action)"/>). Throws a TimeoutException naming <paramref name="what"/> after <paramref name="timeout"/>.
    /// </summary>
    public static void PumpUntil(Func<bool> condition, TimeSpan timeout, string what)
    {
        if (condition()) return;
        var frame = new DispatcherFrame();
        var timedOut = false;
        var deadline = new DispatcherTimer(DispatcherPriority.Send) { Interval = timeout };
        deadline.Tick += (_, _) => { timedOut = true; frame.Continue = false; };
        // Re-check after everything queued so far has run.
        var check = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromMilliseconds(1) };
        check.Tick += (_, _) => { if (condition()) frame.Continue = false; };
        deadline.Start();
        check.Start();
        try { Dispatcher.PushFrame(frame); }
        finally
        {
            deadline.Stop();
            check.Stop();
        }
        if (timedOut && !condition()) throw new TimeoutException($"Timed out after {timeout.TotalSeconds:0.#} s waiting for {what}.");
    }

    /// <summary>Runs everything already queued on the dispatcher (bindings, layout, loaded events).</summary>
    public static void Flush() =>
        Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    private static Dispatcher Start()
    {
        Dispatcher? dispatcher = null;
        Exception? failure = null;
        using var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            try
            {
                dispatcher = Dispatcher.CurrentDispatcher;
                var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                // Tests never read the user's Windows theme: they decide it.
                AppTheme.SystemUsesDarkTheme = () => false;
                AppTheme.HighContrastEnabled = () => false;
                AppTheme.Initialize(application, AppearanceMode.Light);
            }
            catch (Exception error)
            {
                failure = error;
            }
            ready.Set();
            if (failure is null) Dispatcher.Run();
        })
        {
            IsBackground = true,
            Name = "WPF test UI thread",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        if (failure is not null) throw new InvalidOperationException("The WPF test thread could not start.", failure);
        return dispatcher!;
    }
}

/// <summary>Every WPF test class joins this collection, so they run one at a time on the UI thread.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WpfCollection
{
    public const string Name = "WPF";
}

/// <summary>Finds files of the repository from a test (same root finder as Vault.Core.Tests' RepoPaths).</summary>
public static class RepoPaths
{
    /// <summary>The repository root: the folder that holds Package.swift and windows/.</summary>
    public static string Root { get; } = FindRoot();

    /// <summary>The Swift app sources (Sources/VaultApp).</summary>
    public static string SwiftApp => Path.Combine(Root, "Sources", "VaultApp");

    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Package.swift")) && Directory.Exists(Path.Combine(directory.FullName, "windows")))
                return directory.FullName;
        }
        throw new InvalidOperationException("Could not find the repository root above " + AppContext.BaseDirectory);
    }
}
