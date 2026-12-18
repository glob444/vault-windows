using System.Runtime.CompilerServices;

namespace Vault.App.Tests.Support;

/// <summary>
/// How every test of the app layer (model, services, views) runs its body: on the WPF test thread, with
/// the dispatcher drained afterwards, and failing when a <see cref="VaultTask"/> lost an exception.
/// Use it in place of <see cref="StaTest"/>, in a class marked <c>[Collection(WpfCollection.Name)]</c>.
/// </summary>
/// <remarks>
/// <para><b>Why not StaTest.Run directly.</b> Model objects notify once per dispatcher turn and fire-and-forget
/// work starts in a later turn, so a test that returns without draining can pass while the code it
/// started is still running or has thrown. <see cref="Run(Action)"/> drains before it returns and then
/// fails the test with every exception a <see cref="VaultTask"/> body let escape.</para>
/// <para><b>Inside a body</b> call <see cref="Drain"/> after changing the model and before asserting on
/// anything a view shows; await <see cref="VaultTask.Completion"/> (in <see cref="RunAsync"/>) for work
/// that awaits. Never sleep.</para>
/// </remarks>
public static class AppTest
{
    private static readonly Lock Gate = new();
    private static readonly List<Exception> Failures = [];

#pragma warning disable CA2255 // A test assembly: this is the one place that runs before every test, whichever class runs first.
    [ModuleInitializer]
    internal static void Install() => VaultTask.UnhandledException = Record;
#pragma warning restore CA2255

    /// <summary>Runs <paramref name="body"/> on the UI thread, drains the dispatcher, and fails on lost exceptions.</summary>
    public static void Run(Action body)
    {
        ArgumentNullException.ThrowIfNull(body);
        _ = Run<object?>(() =>
        {
            body();
            return null;
        });
    }

    /// <summary>As <see cref="Run(Action)"/>, returning the body's result.</summary>
    public static T Run<T>(Func<T> body)
    {
        ArgumentNullException.ThrowIfNull(body);
        ThrowLeftovers();
        T result;
        try
        {
            result = StaTest.Run(() =>
            {
                var value = body();
                StaTest.Flush();
                return value;
            });
        }
        catch (Exception error)
        {
            var also = TakeFailures();
            if (also.Count == 0) throw;
            throw new AggregateException("The test failed, and work it started with VaultTask failed as well.", [error, .. also]);
        }
        ThrowRecorded();
        return result;
    }

    /// <summary>
    /// Runs asynchronous UI code to completion on the UI thread (awaits continue there), drains the
    /// dispatcher, and fails on lost exceptions. Fails after <paramref name="timeout"/> (10 s by default).
    /// </summary>
    public static void RunAsync(Func<Task> body, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        ThrowLeftovers();
        try
        {
            StaTest.RunAsync(body, timeout);
            StaTest.Flush();
        }
        catch (Exception error)
        {
            var also = TakeFailures();
            if (also.Count == 0) throw;
            throw new AggregateException("The test failed, and work it started with VaultTask failed as well.", [error, .. also]);
        }
        ThrowRecorded();
    }

    /// <summary>
    /// Runs everything queued on the dispatcher: change notifications, view refreshes, bindings, layout,
    /// rendering, loaded events, and the first turn of every <see cref="VaultTask"/>. Call it inside a
    /// body, between changing something and asserting on what a view shows.
    /// </summary>
    public static void Drain() => StaTest.Flush();

    /// <summary>
    /// The exceptions that <see cref="VaultTask"/> bodies let escape so far, and forgets them. For the
    /// rare test that expects such a failure; every other test leaves them to <see cref="Run(Action)"/>.
    /// </summary>
    public static IReadOnlyList<Exception> TakeFailures()
    {
        lock (Gate)
        {
            Exception[] taken = [.. Failures];
            Failures.Clear();
            return taken;
        }
    }

    private static void Record(Exception error)
    {
        lock (Gate) Failures.Add(error);
    }

    private static void ThrowRecorded()
    {
        var failures = TakeFailures();
        if (failures.Count == 0) return;
        throw new AggregateException(
            "Work started with VaultTask threw an exception that nothing handled. In the app this is shown to the user as an unexpected problem.",
            failures);
    }

    private static void ThrowLeftovers()
    {
        var failures = TakeFailures();
        if (failures.Count == 0) return;
        throw new AggregateException(
            "A VaultTask failed after the test that started it had ended, so the failure belongs to an earlier test, not to this one. " +
            "That test must await the work (VaultTask.Completion) or cancel it before it returns.",
            failures);
    }
}
