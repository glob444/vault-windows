using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Vault.App.Views;

/// <summary>
/// The base of every screen and part of a screen: what a SwiftUI <c>struct X: View</c> is in this app.
/// Use it directly for a view that does not read the vault model (the overlay cards); everything else
/// derives from <see cref="VaultView"/>.
///
/// The view is the binding source of its own XAML: the DataContext of its content root is the view, so
/// XAML reads the view's parameters (dependency properties), its state and its computed properties by
/// name, as a Swift <c>body</c> does. After anything changed that the view may show, the view raises
/// <c>PropertyChanged</c> with an empty name, and WPF re-reads every binding of the view: no property
/// ever needs its own change notification. See PORTING.md, "App architecture".
/// </summary>
public abstract class AppView : UserControl, INotifyPropertyChanged
{
    private static readonly PropertyChangedEventArgs Everything = new(string.Empty);

    private readonly List<Action> listSyncs = [];
    private readonly List<Watcher> watchers = [];
    private readonly List<Observation> observations = [];
    private readonly List<VaultTask> tasks = [];
    private readonly List<Shortcut> shortcuts = [];
    private bool unloaded;
    private bool appeared;
    private bool disappearing;
    private bool refreshQueued;

    protected AppView()
    {
        Loaded += (_, _) => HandleLoaded();
        Unloaded += (_, _) => HandleUnloaded();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// Whether the view has what its bindings need. False keeps the content without a DataContext, so no
    /// binding is evaluated (and none fails) before that.
    /// </summary>
    private protected virtual bool IsReady => true;

    /// <summary>True while the view refreshes: it is ready and not unloaded.</summary>
    protected bool IsLive => IsReady && !unloaded;

    // MARK: Parameters and state

    /// <summary>
    /// Declares a parameter of the view: a Swift <c>let x: T</c> or <c>var x = default</c> of a view
    /// struct. Set it in XAML (<c>Account="{Binding Value}"</c>) or in code. With
    /// <paramref name="twoWay"/> it is a Swift <c>@Binding var</c>: the view writes back through it.
    /// </summary>
    protected static DependencyProperty Parameter<TOwner, TValue>(string name, TValue? defaultValue = default, bool twoWay = false)
        where TOwner : AppView =>
        DependencyProperty.Register(name, typeof(TValue), typeof(TOwner), new FrameworkPropertyMetadata(defaultValue,
            twoWay ? FrameworkPropertyMetadataOptions.BindsTwoWayByDefault : FrameworkPropertyMetadataOptions.None));

    /// <summary>
    /// A <c>@State</c> setter: <c>set => SetState(ref field, value)</c>. Stores the value and refreshes
    /// the view when it differs. Returns whether it did.
    /// </summary>
    protected bool SetState<T>(ref T field, T value)
    {
        VerifyAccess();
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Invalidate();
        return true;
    }

    /// <summary>
    /// Refreshes the view soon: once per dispatcher turn, before the next render, however often it is
    /// called. Needed only after changing something that neither <see cref="SetState{T}"/>, a parameter
    /// nor an observed object covers.
    /// </summary>
    protected void Invalidate()
    {
        VerifyAccess();
        if (refreshQueued) return;
        refreshQueued = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(() =>
        {
            refreshQueued = false;
            Refresh();
        }));
    }

    /// <summary>For the test harness: a refresh although nothing changed.</summary>
    internal void InvalidateForTest() => Invalidate();

    /// <summary>
    /// The list behind an <c>ItemsControl</c>: SwiftUI's <c>ForEach(source(), id: key)</c>. Declare it once
    /// (<c>Rows = SyncedList(() => Model.FilteredAccounts, account => account.Id);</c>), bind
    /// <c>ItemsSource="{Binding Rows}"</c>, and bind inside the item template to <c>Value</c>. The view
    /// brings it up to date in every refresh, keeping rows, scroll position and selection.
    /// </summary>
    protected KeyedList<TKey, T> SyncedList<TKey, T>(Func<IEnumerable<T>> source, Func<T, TKey> key)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        var list = new KeyedList<TKey, T>(key);
        listSyncs.Add(() => _ = list.Sync(source()));
        return list;
    }

    // MARK: Observing

    /// <summary>
    /// <c>@ObservedObject var x</c>: refreshes this view whenever the object changes. The delegate is
    /// evaluated again in every refresh, so it may return a parameter that changes
    /// (<c>Observe(() => Service)</c>) or null.
    /// </summary>
    protected void Observe(Func<ModelObject?> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var observation = new Observation(this, source);
        observations.Add(observation);
        if (IsLive) observation.Update();
    }

    /// <summary>
    /// <c>.onChange(of: value) { old, new in … }</c>: after a refresh in which <paramref name="value"/>
    /// differs from the refresh before, runs <paramref name="action"/>. With <paramref name="initial"/>
    /// it also runs once when the view appears (Swift's <c>initial: true</c>), with the same value twice.
    /// Call it in the constructor.
    /// </summary>
    protected void OnChange<T>(Func<T> value, Action<T, T> action, bool initial = false)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(action);
        watchers.Add(new Watcher<T>(value, action, initial));
    }

    /// <summary><c>.onChange(of: value) { … }</c> for an action that needs neither value.</summary>
    protected void OnChange<T>(Func<T> value, Action action, bool initial = false)
    {
        ArgumentNullException.ThrowIfNull(action);
        OnChange(value, (_, _) => action(), initial);
    }

    /// <summary>
    /// <c>.keyboardShortcut("d", modifiers: [.command, .option])</c> on a button of this view: while the view is
    /// on screen and enabled, the key runs <paramref name="action"/> from anywhere in the view's window
    /// (not while the window shows a sheet, which takes its input). <paramref name="isEnabled"/> is the
    /// button's <c>.disabled</c> state. Call it in the constructor. ⌘ is Ctrl; ⌥⌘ is Ctrl+Shift.
    /// </summary>
    protected void KeyboardShortcut(Key key, ModifierKeys modifiers, Action action, Func<bool>? isEnabled = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        var shortcut = new Shortcut(this, key, modifiers, action, isEnabled);
        shortcuts.Add(shortcut);
        if (IsLoaded) shortcut.Attach();
    }

    // MARK: Lifetime

    /// <summary><c>.onAppear</c>: the view came on screen. Its parameters are set and it has been refreshed once.</summary>
    protected virtual void OnAppear()
    {
    }

    /// <summary><c>.onDisappear</c>: the view left the screen (its window closed, its tab or row went away).</summary>
    protected virtual void OnDisappear()
    {
    }

    /// <summary>
    /// Runs in every refresh after the lists are up to date and before the bindings re-read: the place
    /// for the rare thing XAML cannot bind. Keep it cheap and never change state here.
    /// </summary>
    protected virtual void OnRefresh()
    {
    }

    /// <summary>
    /// <c>.task { … }</c> and every <c>Task { … }</c> a view starts: runs <paramref name="body"/> through
    /// <see cref="VaultTask"/> and cancels it when the view disappears. Start it from
    /// <see cref="OnAppear"/> or from an event handler; keep the result to cancel it earlier.
    /// </summary>
    protected VaultTask StartTask(Func<CancellationToken, Task> body)
    {
        _ = tasks.RemoveAll(task => task.IsCompleted);
        var started = VaultTask.Run(body);
        tasks.Add(started);
        return started;
    }

    private void HandleLoaded()
    {
        unloaded = false;
        foreach (var watcher in watchers) watcher.Reset();
        foreach (var shortcut in shortcuts) shortcut.Attach();
        ApplyDataContext();
        if (IsReady)
        {
            // Before OnAppear, so that it sees the lists and the watchers' first values.
            Refresh();
        }
        if (appeared) return;
        appeared = true;
        OnAppear();
    }

    private void HandleUnloaded()
    {
        unloaded = true;
        foreach (var observation in observations) observation.Stop();
        foreach (var task in tasks) task.Cancel();
        tasks.Clear();
        foreach (var shortcut in shortcuts) shortcut.Detach();
        if (!appeared) return;
        appeared = false;
        disappearing = true;
        try
        {
            OnDisappear();
        }
        finally
        {
            disappearing = false;
            Disappeared();
        }
    }

    /// <summary>True while <see cref="OnDisappear"/> runs.</summary>
    private protected bool IsDisappearing => disappearing;

    /// <summary>Runs after <see cref="OnDisappear"/>, also when it threw.</summary>
    private protected virtual void Disappeared()
    {
    }

    // MARK: Refresh

    /// <summary>Called when readiness may have changed (the model came into or left the scope).</summary>
    private protected void ReadinessChanged()
    {
        ApplyDataContext();
        if (IsLive) Invalidate();
        else foreach (var observation in observations) observation.Stop();
    }

    protected override void OnContentChanged(object oldContent, object newContent)
    {
        base.OnContentChanged(oldContent, newContent);
        if (oldContent is FrameworkElement old) old.ClearValue(DataContextProperty);
        ApplyDataContext();
        // The first refresh: queued, so it runs after the XAML that is loading now has set the
        // parameters, and before the first render.
        if (IsLive) Invalidate();
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        // A parameter of a view (a dependency property declared by a view class) changed: computed
        // properties, lists and watchers may depend on it.
        var owner = e.Property.OwnerType;
        if (owner != typeof(AppView) && owner != typeof(VaultView) && typeof(AppView).IsAssignableFrom(owner)) Invalidate();
    }

    private void ApplyDataContext()
    {
        // An explicit null (not an inherited DataContext) while the view is not ready: bindings wait
        // instead of failing against whatever the parent's DataContext happens to be.
        if (Content is FrameworkElement root) root.DataContext = IsReady ? this : null;
    }

    private void Refresh()
    {
        if (!IsLive) return;
        foreach (var observation in observations) observation.Update();
        foreach (var sync in listSyncs) sync();
        OnRefresh();
        PropertyChanged?.Invoke(this, Everything);
        foreach (var watcher in watchers.ToArray()) watcher.Check();
    }

    private void ObservedChanged(object? sender, EventArgs e) => Refresh();

    private sealed class Observation(AppView view, Func<ModelObject?> source)
    {
        private ModelObject? current;

        public void Update()
        {
            var next = source();
            if (ReferenceEquals(next, current)) return;
            Stop();
            current = next;
            // Weak: a view that is dropped without ever being unloaded must not stay alive through the model.
            if (current is not null) WeakEventManager<ModelObject, EventArgs>.AddHandler(current, nameof(ModelObject.Changed), view.ObservedChanged);
        }

        public void Stop()
        {
            if (current is not null) WeakEventManager<ModelObject, EventArgs>.RemoveHandler(current, nameof(ModelObject.Changed), view.ObservedChanged);
            current = null;
        }
    }

    /// <summary>A key binding on the view's window, there exactly while the view is loaded.</summary>
    private sealed class Shortcut(AppView view, Key key, ModifierKeys modifiers, Action action, Func<bool>? isEnabled) : ICommand
    {
        private Window? window;
        private KeyBinding? binding;

        // The window asks CanExecute whenever the key is pressed, so nothing needs to announce a change.
        event EventHandler? ICommand.CanExecuteChanged
        {
            add { }
            remove { }
        }

        public void Attach()
        {
            Detach();
            if (Window.GetWindow(view) is not { } owner) return;
            window = owner;
            binding = new KeyBinding(this, key, modifiers);
            _ = owner.InputBindings.Add(binding);
        }

        public void Detach()
        {
            if (window is not null && binding is not null) window.InputBindings.Remove(binding);
            window = null;
            binding = null;
        }

        public bool CanExecute(object? parameter) => view.IsLive && view.IsEnabled && view.IsVisible && isEnabled?.Invoke() != false;

        public void Execute(object? parameter)
        {
            if (CanExecute(parameter)) action();
        }
    }

    private abstract class Watcher
    {
        public abstract void Reset();

        public abstract void Check();
    }

    private sealed class Watcher<T>(Func<T> value, Action<T, T> action, bool initial) : Watcher
    {
        private bool hasValue;
        private T last = default!;

        public override void Reset() => hasValue = false;

        public override void Check()
        {
            var current = value();
            if (!hasValue)
            {
                hasValue = true;
                last = current;
                if (initial) action(current, current);
                return;
            }
            if (EqualityComparer<T>.Default.Equals(last, current)) return;
            var old = last;
            last = current;
            action(old, current);
        }
    }
}
