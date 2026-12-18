using Vault.App.Tests.Support;

namespace Vault.App.Tests.Model;

/// <summary>VaultTask (Swift's <c>Task { }</c>) and the test support that keeps its failures from being lost.</summary>
[Collection(WpfCollection.Name)]
public sealed class VaultTaskTests
{
    [Fact]
    public void TheBodyStartsInALaterTurnAndStaysOnTheUiThread() => AppTest.RunAsync(async () =>
    {
        var steps = new List<string>();
        var task = VaultTask.Run(async () =>
        {
            steps.Add("started on UI thread: " + StaTest.Dispatcher.CheckAccess());
            await Task.Delay(1);
            steps.Add("continued on UI thread: " + StaTest.Dispatcher.CheckAccess());
        });
        // Like a Swift Task, never inside the caller.
        Assert.Empty(steps);
        Assert.False(task.IsCompleted);

        await task.Completion;

        Assert.Equal(["started on UI thread: True", "continued on UI thread: True"], steps);
        Assert.True(task.IsCompleted);
        Assert.False(task.IsCancelled);
    });

    [Fact]
    public void CancelEndsTheBodyWithoutAFailure() => AppTest.RunAsync(async () =>
    {
        var reached = false;
        var task = VaultTask.Run(async cancellation =>
        {
            await Task.Delay(Timeout.Infinite, cancellation);
            reached = true;
        });
        AppTest.Drain();
        task.Cancel();
        task.Cancel();

        await task.Completion;

        Assert.True(task.IsCancelled);
        Assert.False(reached);
        Assert.Empty(AppTest.TakeFailures());
    });

    [Fact]
    public void ATaskCancelledBeforeItsFirstTurnStillStarts() => AppTest.RunAsync(async () =>
    {
        var sawCancellation = false;
        var task = VaultTask.Run(cancellation =>
        {
            sawCancellation = cancellation.IsCancellationRequested;
            return Task.CompletedTask;
        });
        task.Cancel();
        await task.Completion;
        Assert.True(sawCancellation);
    });

    [Fact]
    public void AnExceptionThatEscapesGoesToTheHandlerAndCompletionStillEnds() => AppTest.RunAsync(async () =>
    {
        var task = VaultTask.Run(async () =>
        {
            await Task.Yield();
            throw new InvalidOperationException("escaped");
        });

        await task.Completion;

        var failure = Assert.Single(AppTest.TakeFailures());
        Assert.Equal("escaped", Assert.IsType<InvalidOperationException>(failure).Message);
    });

    [Fact]
    public void ACancellationThatIsNotTheTasksOwnIsAFailure() => AppTest.RunAsync(async () =>
    {
        var task = VaultTask.Run(() => throw new OperationCanceledException("someone else's"));
        await task.Completion;
        _ = Assert.IsType<OperationCanceledException>(Assert.Single(AppTest.TakeFailures()));
    });

    [Fact]
    public void AppTestFailsTheTestWhoseTaskThrew()
    {
        var error = Assert.Throws<AggregateException>(() => AppTest.Run(() =>
        {
            _ = VaultTask.Run(() => throw new InvalidOperationException("lost"));
        }));
        Assert.Contains("VaultTask", error.Message);
        Assert.Equal("lost", Assert.Single(error.InnerExceptions).Message);
        // Reported once: the next test starts clean.
        AppTest.Run(() => { });
    }

    [Fact]
    public void AppTestKeepsTheTestsOwnFailureFirst()
    {
        var error = Assert.Throws<AggregateException>(() => AppTest.Run(() =>
        {
            _ = VaultTask.Run(() => throw new InvalidOperationException("from the task"));
            AppTest.Drain();
            throw new ArgumentException("from the test");
        }));
        Assert.Equal(["from the test", "from the task"], error.InnerExceptions.Select(inner => inner.Message));
    }
}
