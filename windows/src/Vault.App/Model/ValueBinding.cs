namespace Vault.App;

/// <summary>
/// SwiftUI's <c>Binding&lt;Value&gt;</c> built from a getter and a setter
/// (<c>Binding(get:set:)</c>, <c>model.customerBinding(...)</c>): a value that lives somewhere else and
/// can be read and written. XAML binds to <see cref="Value"/> two-way:
/// <c>Text="{Binding Notes.Value, UpdateSourceTrigger=PropertyChanged}"</c> where <c>Notes</c> is a
/// property of the view that returns the binding. It raises no notification of its own: the view's
/// refresh after a model change re-reads it (see PORTING.md, "App architecture").
/// </summary>
public sealed class ValueBinding<T>
{
    private readonly Func<T> get;
    private readonly Action<T> set;

    public ValueBinding(Func<T> get, Action<T> set)
    {
        this.get = get ?? throw new ArgumentNullException(nameof(get));
        this.set = set ?? throw new ArgumentNullException(nameof(set));
    }

    /// <summary>Swift's <c>wrappedValue</c>.</summary>
    public T Value
    {
        get => get();
        set => set(value);
    }

    /// <summary><c>Binding.constant(value)</c>: writes are ignored.</summary>
    public static ValueBinding<T> Constant(T value) => new(() => value, _ => { });
}
