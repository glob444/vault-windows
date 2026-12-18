using System.Runtime.CompilerServices;
using System.Windows.Threading;
using Vault.App.Design;

namespace Vault.App;

/// <summary>
/// Swift's <c>@MainActor final class X: ObservableObject</c>: the base of <see cref="VaultModel"/>, the
/// Steam Guard clock and every service that a view observes.
///
/// Swift re-evaluates every view that observes the object after any <c>@Published</c> change, so a view
/// can read any computed property and never go stale. This class gives WPF the same guarantee: after any
/// change it raises <c>PropertyChanged</c> with an empty name once per dispatcher turn, which makes WPF
/// re-read every binding whose source is this object. Nobody keeps a list of which property depends on
/// which. Then it raises <see cref="Changed"/>, which views use to bring their lists up to date.
///
/// It belongs to the thread that created it (the UI thread), like <c>@MainActor</c>: a setter called from
/// another thread throws.
/// </summary>
public abstract class ModelObject : ObservableObject
{
    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private bool refreshQueued;

    /// <summary>
    /// Raised once after one or more changes, on the UI thread, right after the bindings were told to
    /// refresh (Swift's <c>objectWillChange</c>, delivered after the change instead of before it).
    /// </summary>
    public event EventHandler? Changed;

    /// <summary>The dispatcher of the thread this object belongs to.</summary>
    protected Dispatcher Dispatcher => dispatcher;

    /// <summary>
    /// A <c>@Published</c> setter: stores <paramref name="value"/> and schedules the refresh when it differs.
    /// Returns whether it did. Hides the base method on purpose, so that no setter can raise a
    /// notification for one property only.
    /// </summary>
    protected new bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        dispatcher.VerifyAccess();
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        NotifyChanged();
        return true;
    }

    /// <summary>
    /// A <c>@Published</c> setter with <c>didSet</c>: as above, then runs <paramref name="didSet"/> with the
    /// old value. Like Swift's <c>didSet</c> it runs only when the value changed (see PORTING.md: the few
    /// Swift <c>didSet</c> bodies that must also run for an equal value call their logic directly).
    /// </summary>
    protected bool SetProperty<T>(ref T field, T value, Action<T> didSet, [CallerMemberName] string? propertyName = null)
    {
        ArgumentNullException.ThrowIfNull(didSet);
        var oldValue = field;
        if (!SetProperty(ref field, value, propertyName)) return false;
        didSet(oldValue);
        return true;
    }

    /// <summary>As above for a <c>didSet</c> that does not read the old value.</summary>
    protected new bool SetProperty<T>(ref T field, T value, Action didSet, [CallerMemberName] string? propertyName = null)
    {
        ArgumentNullException.ThrowIfNull(didSet);
        if (!SetProperty(ref field, value, propertyName)) return false;
        didSet();
        return true;
    }

    /// <summary>
    /// Says that something views may show has changed without a <c>@Published</c> setter running (a plain
    /// field that a computed property reads). Cheap; many calls in one dispatcher turn make one refresh.
    /// </summary>
    public void NotifyChanged()
    {
        dispatcher.VerifyAccess();
        if (refreshQueued) return;
        refreshQueued = true;
        // DataBind runs before Render and before input, so the screen never shows a half-applied change.
        _ = dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(RaiseChanged));
    }

    private void RaiseChanged()
    {
        refreshQueued = false;
        OnPropertyChanged(string.Empty);
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
