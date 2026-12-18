using System.Windows;
using System.Windows.Controls.Primitives;
using Vault.App.Design;

namespace Vault.App.Views;

/// <summary>
/// A view with <c>@EnvironmentObject var model: VaultModel</c>: the base of nearly every screen.
/// It finds the model in the <see cref="VaultScope"/>, refreshes itself after every model change, and
/// its XAML reads the model as <c>{Binding Model.StatusMessage}</c>. Bindings start only once the model
/// is in scope.
/// </summary>
public abstract class VaultView : AppView
{
    private VaultModel? model;
    private VaultModel? leaving;

    protected VaultView()
    {
        Observe(() => model);
    }

    /// <summary>
    /// The app's model. Throws when the view is used outside a <see cref="VaultScope"/>. A view that was taken out
    /// of its window has left the scope by the time WPF tells it so; <see cref="AppView.OnDisappear"/> still
    /// reads the model it had, as <c>.onDisappear</c> does in SwiftUI.
    /// </summary>
    public VaultModel Model => model ?? (IsDisappearing ? leaving : null) ?? throw new InvalidOperationException(
        $"{GetType().Name} has no VaultModel in scope. Its window root needs VaultScope.Set(root, model); " +
        "a sheet or popover must be presented with PresentSheet or ShowPopover.");

    /// <summary><c>@Environment(\.openWindow)</c>, <c>\.dismissWindow</c>, Settings and Quit.</summary>
    public IAppWindows Windows => VaultScope.GetWindows(this) ?? model?.Windows ?? NoAppWindows.Instance;

    private protected override bool IsReady => model is not null;

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property != VaultScope.ModelProperty) return;
        var next = (VaultModel?)e.NewValue;
        if (ReferenceEquals(model, next)) return;
        // Kept for OnDisappear only, and only when the view is on screen now (its Unloaded is still to come).
        leaving = next is null && IsLoaded ? model : null;
        model = next;
        ReadinessChanged();
    }

    private protected override void Disappeared() => leaving = null;

    /// <summary>The window this view is in (the owner of alerts, file dialogs and toasts).</summary>
    protected Window? OwnerWindow => Window.GetWindow(this);

    /// <summary>
    /// <c>.sheet { content }</c> from code: presents <paramref name="content"/> on this view's window with
    /// the model in scope. Await <c>Result</c> for what the sheet closed with.
    /// </summary>
    public Sheet PresentSheet(FrameworkElement content, bool closeOnEscape = false)
    {
        ArgumentNullException.ThrowIfNull(content);
        VaultScope.Copy(this, content);
        return SheetHost.Present(this, content, closeOnEscape);
    }

    /// <summary><c>.popover { content }</c>: shows <paramref name="content"/> anchored to <paramref name="anchor"/> with the model in scope.</summary>
    public Popover ShowPopover(FrameworkElement anchor, FrameworkElement content, PlacementMode placement = PlacementMode.Bottom,
        Thickness? padding = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        VaultScope.Copy(this, content);
        return Popover.Show(anchor, content, placement, padding);
    }

    /// <summary>
    /// <c>.sheet(isPresented: $flag) { content }</c>: the sheet is up exactly while
    /// <paramref name="isPresented"/> is true. When the user closes it, <paramref name="dismissed"/> must
    /// set the flag back to false. Call it in the constructor.
    /// </summary>
    protected void SheetWhen(Func<bool> isPresented, Action dismissed, Func<FrameworkElement> content)
    {
        ArgumentNullException.ThrowIfNull(dismissed);
        ArgumentNullException.ThrowIfNull(content);
        SheetWhen(() => isPresented() ? Present.Instance : null, dismissed, _ => content());
    }

    /// <summary>
    /// <c>.sheet(item: $item) { content($0) }</c>: the sheet is up while <paramref name="item"/> is not
    /// null, and is replaced when the item changes. When the user closes it, <paramref name="dismissed"/>
    /// must set the item back to null. Call it in the constructor.
    /// </summary>
    protected void SheetWhen<T>(Func<T?> item, Action dismissed, Func<T, FrameworkElement> content)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(dismissed);
        ArgumentNullException.ThrowIfNull(content);
        Sheet? shown = null;
        T? shownItem = null;
        OnChange(item, (_, current) =>
        {
            // The view came back on screen with its sheet still up.
            if (shown is not null && EqualityComparer<T?>.Default.Equals(shownItem, current)) return;
            if (shown is { } previous)
            {
                shown = null;
                shownItem = null;
                previous.Close();
            }
            if (current is null) return;
            var sheet = PresentSheet(content(current));
            shown = sheet;
            shownItem = current;
            sheet.Closed += (_, _) =>
            {
                if (!ReferenceEquals(shown, sheet)) return;
                shown = null;
                shownItem = null;
                dismissed();
            };
        }, initial: true);
    }

    /// <summary>
    /// <c>@Environment(\.dismiss)</c>: closes the sheet this view is in with <paramref name="result"/>, or
    /// else the window it is in.
    /// </summary>
    protected void Dismiss(object? result = null)
    {
        if (!SheetHost.Close(this, result)) OwnerWindow?.Close();
    }

    private sealed class Present
    {
        public static readonly Present Instance = new();
    }
}
