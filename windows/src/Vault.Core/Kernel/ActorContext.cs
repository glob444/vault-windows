namespace Vault.Core;

/// <summary>
/// The stand-in for a Swift actor or <c>@MainActor</c> isolation in Core: work posted here runs
/// one piece at a time, and an <c>await</c> inside it resumes here.
/// <para>
/// <see cref="Capture"/> adopts the caller's <see cref="SynchronizationContext"/> (the WPF dispatcher in
/// the app, a test's own context in tests) and falls back to a private serial queue, so a
/// <c>@MainActor</c> class ported to Core behaves the same on a UI thread and in a console test.
/// </para>
/// </summary>
public sealed class ActorContext
{
    private readonly SynchronizationContext context;

    private ActorContext(SynchronizationContext context) => this.context = context;

    /// <summary>The caller's synchronization context, or a new serial queue when there is none.</summary>
    public static ActorContext Capture() => new(SynchronizationContext.Current ?? new SerialSynchronizationContext());

    /// <summary>A new private serial queue: a Swift <c>actor</c>.</summary>
    public static ActorContext CreateSerial() => new(new SerialSynchronizationContext());

    public static ActorContext From(SynchronizationContext context) => new(context);

    public SynchronizationContext SynchronizationContext => context;

    /// <summary>True when the calling code is already running on this context.</summary>
    public bool IsCurrent => ReferenceEquals(SynchronizationContext.Current, context);

    /// <summary><c>Task { @MainActor in ... }</c>: queue work without waiting for it.</summary>
    public void Post(Action action) => context.Post(static state => ((Action)state!)(), action);

    /// <summary>Runs <paramref name="action"/> on this context and completes when it has finished.</summary>
    public Task InvokeAsync(Action action) => InvokeAsync(() => { action(); return 0; });

    public Task<T> InvokeAsync<T>(Func<T> function)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Post(_ =>
        {
            try { completion.SetResult(function()); }
            catch (OperationCanceledException error) { _ = completion.TrySetCanceled(error.CancellationToken); }
            catch (Exception error) { completion.SetException(error); }
        }, null);
        return completion.Task;
    }

    /// <summary>Runs an async function on this context; its awaits resume here too.</summary>
    public Task InvokeAsync(Func<Task> function) => InvokeAsync(async () => { await function().ConfigureAwait(true); return 0; });

    public Task<T> InvokeAsync<T>(Func<Task<T>> function)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Post(async _ =>
        {
            try { completion.SetResult(await function().ConfigureAwait(true)); }
            catch (OperationCanceledException error) { _ = completion.TrySetCanceled(error.CancellationToken); }
            catch (Exception error) { completion.SetException(error); }
        }, null);
        return completion.Task;
    }
}

/// <summary>
/// Runs posted callbacks one at a time, in order, on the thread pool, with itself installed as
/// the current context so that awaited continuations come back to the queue.
/// </summary>
public sealed class SerialSynchronizationContext : SynchronizationContext
{
    private readonly Queue<(SendOrPostCallback Callback, object? State)> queue = new();
    private readonly Lock gate = new();
    private bool draining;

    public override void Post(SendOrPostCallback d, object? state)
    {
        lock (gate)
        {
            queue.Enqueue((d, state));
            if (draining) return;
            draining = true;
        }
        _ = ThreadPool.UnsafeQueueUserWorkItem(static self => self.Drain(), this, preferLocal: false);
    }

    public override void Send(SendOrPostCallback d, object? state)
    {
        if (ReferenceEquals(Current, this)) { d(state); return; }
        using var done = new ManualResetEventSlim();
        Exception? failure = null;
        Post(_ =>
        {
            try { d(state); }
            catch (Exception error) { failure = error; }
            finally { done.Set(); }
        }, null);
        done.Wait();
        if (failure is not null) throw new InvalidOperationException("The callback threw on the serial queue.", failure);
    }

    public override SynchronizationContext CreateCopy() => this;

    private void Drain()
    {
        var previous = Current;
        SetSynchronizationContext(this);
        try
        {
            while (true)
            {
                (SendOrPostCallback Callback, object? State) work;
                lock (gate)
                {
                    if (queue.Count == 0) { draining = false; return; }
                    work = queue.Dequeue();
                }
                // A callback's exception must not stop the queue; async void callbacks report through their own task.
                try { work.Callback(work.State); }
                catch (Exception error) { UnhandledException?.Invoke(error); }
            }
        }
        finally { SetSynchronizationContext(previous); }
    }

    /// <summary>Tests can observe a callback that threw; production code posts only non-throwing callbacks.</summary>
    public event Action<Exception>? UnhandledException;
}
