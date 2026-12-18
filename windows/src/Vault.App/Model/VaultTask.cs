using System.Runtime.ExceptionServices;
using System.Windows.Threading;

namespace Vault.App;

/// <summary>
/// Swift's unstructured <c>Task { … }</c> started from <c>@MainActor</c> code: work that nobody awaits.
/// The one way to start fire-and-forget work in the app, so that no exception is ever lost:
///
/// - the body starts on the UI thread in a later dispatcher turn (like Swift, never inside the caller),
///   and every <c>await</c> in it continues on the UI thread;
/// - <see cref="Cancel"/> is <c>task.cancel()</c>: the body sees it through its CancellationToken
///   (<c>Task.isCancelled</c>, <c>try Task.checkCancellation()</c>, a cancelled <c>Task.sleep</c>);
/// - an OperationCanceledException that ends the body is the normal end of cancelled work;
/// - any other exception that escapes the body goes to <see cref="UnhandledException"/>. A Swift
///   <c>Task</c> body cannot throw out of a <c>Task&lt;Void, Never&gt;</c>, so this only happens for a bug.
/// </summary>
public sealed class VaultTask
{
    private readonly CancellationTokenSource cancellation = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private VaultTask() { }

    /// <summary>
    /// Receives every exception that escapes a body. The app shows it and keeps running (see App.xaml.cs);
    /// tests record it and fail. The default rethrows it on the UI thread, so that it reaches
    /// <c>Application.DispatcherUnhandledException</c> with its stack intact.
    /// </summary>
    public static Action<Exception> UnhandledException { get; set; } = RethrowOnDispatcher;

    /// <summary>Completes when the body has ended, however it ended. Never faults: await it freely.</summary>
    public Task Completion => completion.Task;

    /// <summary><c>Task.isCancelled</c>.</summary>
    public bool IsCancelled => cancellation.IsCancellationRequested;

    /// <summary>Whether the body has ended.</summary>
    public bool IsCompleted => completion.Task.IsCompleted;

    /// <summary><c>Task { … }</c>. Call on the UI thread.</summary>
    public static VaultTask Run(Func<CancellationToken, Task> body)
    {
        ArgumentNullException.ThrowIfNull(body);
        var task = new VaultTask();
        var dispatcher = Dispatcher.CurrentDispatcher;
        _ = dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => { _ = task.Execute(body); }));
        return task;
    }

    /// <summary><c>Task { … }</c> for a body that never looks at cancellation.</summary>
    public static VaultTask Run(Func<Task> body)
    {
        ArgumentNullException.ThrowIfNull(body);
        return Run(_ => body());
    }

    /// <summary><c>task.cancel()</c>. Safe to call more than once and after the body has ended.</summary>
    public void Cancel()
    {
        try { cancellation.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private async Task Execute(Func<CancellationToken, Task> body)
    {
        try
        {
            // A task cancelled before its first turn still starts in Swift; the body decides what to skip.
            await body(cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            try { UnhandledException(error); }
            catch (Exception secondary) { RethrowOnDispatcher(new AggregateException(error, secondary)); }
        }
        finally
        {
            _ = completion.TrySetResult();
        }
    }

    private static void RethrowOnDispatcher(Exception error)
    {
        var captured = ExceptionDispatchInfo.Capture(error);
        var dispatcher = System.Windows.Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _ = dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(captured.Throw));
    }
}
