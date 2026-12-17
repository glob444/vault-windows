using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Windows.Input;
using System.Windows.Threading;

namespace Vault.App.Design;

/// <summary>The base of every view model: <c>@Published</c> becomes a field set through <see cref="SetProperty{T}(ref T, T, string?)"/>.</summary>
public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Sets <paramref name="field"/> and raises PropertyChanged when the value changed. Returns whether it did.</summary>
    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    /// <summary>As <see cref="SetProperty{T}(ref T, T, string?)"/>, then runs <paramref name="changed"/> (Swift's didSet).</summary>
    protected bool SetProperty<T>(ref T field, T value, Action changed, [CallerMemberName] string? propertyName = null)
    {
        ArgumentNullException.ThrowIfNull(changed);
        if (!SetProperty(ref field, value, propertyName)) return false;
        changed();
        return true;
    }

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

/// <summary>A command from delegates. CanExecute is re-queried on every WPF requery and on <see cref="NotifyCanExecuteChanged"/>.</summary>
public sealed class RelayCommand : ICommand
{
    private readonly Action execute;
    private readonly Func<bool>? canExecute;
    private EventHandler? changed;

    public RelayCommand(Action execute, Func<bool>? canExecute = null)
    {
        this.execute = execute ?? throw new ArgumentNullException(nameof(execute));
        this.canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged
    {
        add { changed += value; if (canExecute is not null) CommandManager.RequerySuggested += value; }
        remove { changed -= value; if (canExecute is not null) CommandManager.RequerySuggested -= value; }
    }

    public bool CanExecute(object? parameter) => canExecute?.Invoke() ?? true;

    public void Execute(object? parameter)
    {
        if (CanExecute(parameter)) execute();
    }

    public void NotifyCanExecuteChanged() => changed?.Invoke(this, EventArgs.Empty);
}

/// <summary>A command with a typed parameter. A parameter of another type cannot execute.</summary>
public sealed class RelayCommand<T> : ICommand
{
    private readonly Action<T?> execute;
    private readonly Func<T?, bool>? canExecute;
    private EventHandler? changed;

    public RelayCommand(Action<T?> execute, Func<T?, bool>? canExecute = null)
    {
        this.execute = execute ?? throw new ArgumentNullException(nameof(execute));
        this.canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged
    {
        add { changed += value; if (canExecute is not null) CommandManager.RequerySuggested += value; }
        remove { changed -= value; if (canExecute is not null) CommandManager.RequerySuggested -= value; }
    }

    public bool CanExecute(object? parameter) => TryConvert(parameter, out var value) && (canExecute?.Invoke(value) ?? true);

    public void Execute(object? parameter)
    {
        if (TryConvert(parameter, out var value) && (canExecute?.Invoke(value) ?? true)) execute(value);
    }

    public void NotifyCanExecuteChanged() => changed?.Invoke(this, EventArgs.Empty);

    private static bool TryConvert(object? parameter, out T? value)
    {
        switch (parameter)
        {
            case T typed:
                value = typed;
                return true;
            case null when default(T) is null:
                value = default;
                return true;
            default:
                value = default;
                return false;
        }
    }
}

/// <summary>
/// A command that runs a Task. While it runs it cannot execute again (no re-entry) and CanExecute is false,
/// so bound buttons disable themselves; <see cref="IsRunning"/> drives spinners. An exception is given to the
/// <c>onError</c> handler, or else rethrown on the dispatcher so Application.DispatcherUnhandledException
/// sees it: never swallowed. <see cref="Cancel"/> cancels the token passed to the delegate.
/// </summary>
public sealed class AsyncRelayCommand : ICommand, INotifyPropertyChanged
{
    private readonly Func<object?, CancellationToken, Task> execute;
    private readonly Func<object?, bool>? canExecute;
    private readonly Action<Exception>? onError;
    private EventHandler? changed;
    private CancellationTokenSource? cancellation;
    private bool isRunning;
    private bool lastRunCancelled;

    public AsyncRelayCommand(Func<Task> execute, Func<bool>? canExecute = null, Action<Exception>? onError = null)
        : this(execute is null ? throw new ArgumentNullException(nameof(execute)) : (_, _) => execute(),
               canExecute is null ? null : _ => canExecute(), onError)
    {
    }

    public AsyncRelayCommand(Func<CancellationToken, Task> execute, Func<bool>? canExecute = null, Action<Exception>? onError = null)
        : this(execute is null ? throw new ArgumentNullException(nameof(execute)) : (_, token) => execute(token),
               canExecute is null ? null : _ => canExecute(), onError)
    {
    }

    public AsyncRelayCommand(Func<object?, CancellationToken, Task> execute, Func<object?, bool>? canExecute, Action<Exception>? onError = null)
    {
        this.execute = execute ?? throw new ArgumentNullException(nameof(execute));
        this.canExecute = canExecute;
        this.onError = onError;
    }

    public event EventHandler? CanExecuteChanged
    {
        add { changed += value; if (canExecute is not null) CommandManager.RequerySuggested += value; }
        remove { changed -= value; if (canExecute is not null) CommandManager.RequerySuggested -= value; }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>True from the start of a run until its Task completes.</summary>
    public bool IsRunning
    {
        get => isRunning;
        private set
        {
            if (isRunning == value) return;
            isRunning = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsRunning)));
            NotifyCanExecuteChanged();
        }
    }

    public bool CanExecute(object? parameter) => !IsRunning && (canExecute?.Invoke(parameter) ?? true);

    /// <summary>Runs the command (ignored while it already runs). Errors go to onError or the dispatcher.</summary>
    public async void Execute(object? parameter)
    {
        Exception? failure = null;
        try
        {
            await ExecuteAsync(parameter).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        if (failure is null || (failure is OperationCanceledException && lastRunCancelled)) return;
        if (onError is not null) onError(failure);
        else ExceptionDispatchInfo.Capture(failure).Throw();
    }

    /// <summary>Runs the command and returns its Task: completes at once when it cannot execute; exceptions propagate.</summary>
    public async Task ExecuteAsync(object? parameter = null)
    {
        if (!CanExecute(parameter)) return;
        using var source = new CancellationTokenSource();
        cancellation = source;
        IsRunning = true;
        try
        {
            await execute(parameter, source.Token).ConfigureAwait(true);
        }
        finally
        {
            lastRunCancelled = source.IsCancellationRequested;
            cancellation = null;
            IsRunning = false;
        }
    }

    /// <summary>Requests cancellation of the running Task, if any.</summary>
    public void Cancel() => cancellation?.Cancel();

    public void NotifyCanExecuteChanged() => changed?.Invoke(this, EventArgs.Empty);
}

/// <summary>
/// Runs an action once input has been quiet for <see cref="Delay"/> (Swift's <c>Task.sleep</c> before a
/// search or save). Every <see cref="Trigger"/> restarts the wait; <see cref="Flush"/> runs a pending action now.
/// Runs on the dispatcher of the thread that created it.
/// </summary>
public sealed class Debouncer
{
    private readonly DispatcherTimer timer;
    private Action? pending;

    public Debouncer(TimeSpan delay, Action? action = null)
    {
        Action = action;
        timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = delay };
        timer.Tick += (_, _) => Flush();
    }

    /// <summary>The action <see cref="Trigger()"/> runs.</summary>
    public Action? Action { get; set; }

    public TimeSpan Delay { get => timer.Interval; set => timer.Interval = value; }

    /// <summary>True while an action waits.</summary>
    public bool IsPending => pending is not null;

    /// <summary>Restarts the wait for <see cref="Action"/>.</summary>
    public void Trigger() => Trigger(Action ?? throw new InvalidOperationException("The debouncer has no action."));

    /// <summary>Restarts the wait for <paramref name="action"/>, replacing a pending one.</summary>
    public void Trigger(Action action)
    {
        pending = action ?? throw new ArgumentNullException(nameof(action));
        timer.Stop();
        timer.Start();
    }

    /// <summary>Drops the pending action.</summary>
    public void Cancel()
    {
        timer.Stop();
        pending = null;
    }

    /// <summary>Runs the pending action now, if any.</summary>
    public void Flush()
    {
        timer.Stop();
        var action = pending;
        pending = null;
        action?.Invoke();
    }
}
