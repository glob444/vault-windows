using System.ComponentModel;
using Vault.App.Design;
using Vault.App.Tests.Support;

namespace Vault.App.Tests.Design;

/// <summary>ObservableObject, the relay commands and the debouncer.</summary>
[Collection(WpfCollection.Name)]
public sealed class CommandsTests
{
    private sealed class Model : ObservableObject
    {
        private string name = "";
        public int Changes { get; private set; }
        public string Name { get => name; set => SetProperty(ref name, value, () => Changes++); }
    }

    [Fact]
    public void SetPropertyRaisesOnlyOnChange()
    {
        var model = new Model();
        var raised = new List<string?>();
        model.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        model.Name = "a";
        model.Name = "a";
        model.Name = "b";
        Assert.Equal(["Name", "Name"], raised);
        Assert.Equal(2, model.Changes);
    }

    [Fact]
    public void RelayCommandHonorsCanExecute()
    {
        var allowed = false;
        var runs = 0;
        var command = new RelayCommand(() => runs++, () => allowed);
        var notified = 0;
        command.CanExecuteChanged += (_, _) => notified++;
        Assert.False(command.CanExecute(null));
        command.Execute(null);
        Assert.Equal(0, runs);
        allowed = true;
        command.NotifyCanExecuteChanged();
        Assert.Equal(1, notified);
        command.Execute(null);
        Assert.Equal(1, runs);
    }

    [Fact]
    public void TypedRelayCommandRejectsOtherTypes()
    {
        string? seen = null;
        var command = new RelayCommand<string>(value => seen = value);
        Assert.False(command.CanExecute(42));
        Assert.True(command.CanExecute(null));
        command.Execute("x");
        Assert.Equal("x", seen);
        var numbers = new RelayCommand<int>(_ => { });
        Assert.False(numbers.CanExecute(null));
        Assert.True(numbers.CanExecute(3));
    }

    [Fact]
    public void AsyncCommandDoesNotReenterAndReportsRunning() => StaTest.RunAsync(async () =>
    {
        var gate = new TaskCompletionSource();
        var runs = 0;
        var command = new AsyncRelayCommand(async () => { runs++; await gate.Task; });
        var running = new List<bool>();
        command.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(AsyncRelayCommand.IsRunning)) running.Add(command.IsRunning); };
        var canExecuteChanges = 0;
        command.CanExecuteChanged += (_, _) => canExecuteChanges++;

        var first = command.ExecuteAsync();
        Assert.True(command.IsRunning);
        Assert.False(command.CanExecute(null));
        command.Execute(null);
        await command.ExecuteAsync();
        Assert.Equal(1, runs);

        gate.SetResult();
        await first;
        Assert.False(command.IsRunning);
        Assert.True(command.CanExecute(null));
        Assert.Equal([true, false], running);
        Assert.Equal(2, canExecuteChanges);
    });

    [Fact]
    public void AsyncCommandSurfacesExceptions() => StaTest.RunAsync(async () =>
    {
        var command = new AsyncRelayCommand(() => Task.FromException(new InvalidOperationException("boom")));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => command.ExecuteAsync());
        Assert.Equal("boom", error.Message);
        Assert.False(command.IsRunning);

        Exception? handled = null;
        var withHandler = new AsyncRelayCommand(() => Task.FromException(new InvalidOperationException("handled")), onError: e => handled = e);
        withHandler.Execute(null);
        StaTest.PumpUntil(() => handled is not null, TimeSpan.FromSeconds(5), "the error handler");
        Assert.Equal("handled", handled!.Message);
    });

    [Fact]
    public void AsyncCommandCancelIsNotAnError() => StaTest.RunAsync(async () =>
    {
        Exception? handled = null;
        var started = new TaskCompletionSource();
        var command = new AsyncRelayCommand(async token => { started.SetResult(); await Task.Delay(Timeout.Infinite, token); }, onError: e => handled = e);
        command.Execute(null);
        await started.Task;
        command.Cancel();
        StaTest.PumpUntil(() => !command.IsRunning, TimeSpan.FromSeconds(5), "the cancelled run to end");
        Assert.Null(handled);
    });

    [Fact]
    public void DebouncerRunsOnceAfterTheLastTrigger() => StaTest.Run(() =>
    {
        var runs = 0;
        var debouncer = new Debouncer(TimeSpan.FromMilliseconds(30), () => runs++);
        debouncer.Trigger();
        debouncer.Trigger();
        debouncer.Trigger();
        Assert.True(debouncer.IsPending);
        StaTest.PumpUntil(() => runs > 0, TimeSpan.FromSeconds(5), "the debounced action");
        Assert.Equal(1, runs);
        Assert.False(debouncer.IsPending);

        debouncer.Trigger();
        debouncer.Cancel();
        debouncer.Flush();
        Assert.Equal(1, runs);
        debouncer.Trigger();
        debouncer.Flush();
        Assert.Equal(2, runs);
    });

    [Fact]
    public void ObservableObjectIsNotifyPropertyChanged() => Assert.IsAssignableFrom<INotifyPropertyChanged>(new Model());
}
