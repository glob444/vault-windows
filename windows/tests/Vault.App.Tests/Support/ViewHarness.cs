using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vault.App.Design;
using Vault.App.Views;

namespace Vault.App.Tests.Support;

/// <summary>
/// Puts a view in a real (off-screen) window with a model in scope, as the app does, and checks what no
/// test should have to remember. Call it inside <see cref="AppTest.Run(Action)"/>.
/// </summary>
/// <remarks>
/// After the test body the harness fails the test when:
/// <list type="bullet">
/// <item>WPF reported a binding error or warning while the view was up (a misspelt path, a missing
/// source, a failed conversion);</item>
/// <item>a <c>TextBox.Text</c> binding that writes back does not use
/// <c>UpdateSourceTrigger=PropertyChanged</c>, or binds to something that is not a string (the view's
/// refresh would then overwrite what the user is typing);</item>
/// <item>a refresh with nothing changed alters the view: elements are rebuilt, a selection, scroll
/// position, caret or text moves (a list bound straight to a model list instead of a SyncedList, a
/// computed property that returns a new object each time).</item>
/// </list>
/// </remarks>
/// <example>
/// <code>
/// AppTest.Run(() =>
/// {
///     using var vault = new TestVault(new VaultDocument { Accounts = [TestVault.Account("Main")] });
///     ViewHarness.Run(() => new FooterBar(), vault.Model, host =>
///     {
///         host.Click("LockButton");
///         Assert.False(vault.Model.Unlocked);
///     });
/// });
/// </code>
/// </example>
public static class ViewHarness
{
    private static readonly BindingListener Listener = InstallListener();

    /// <summary>
    /// Shows the view, runs <paramref name="test"/>, then runs the automatic checks and closes the window.
    /// </summary>
    /// <param name="view">Makes the view (called once, on the UI thread).</param>
    /// <param name="model">The model in scope; null for a view that needs none (an <see cref="AppView"/>).</param>
    /// <param name="test">The test body; null to only show, check and render the view.</param>
    /// <param name="windows">The window service in scope; by default the model's.</param>
    /// <param name="dark">Shows the view with the dark palette.</param>
    /// <param name="width">A fixed window width; by default the window takes the size of the view.</param>
    /// <param name="height">A fixed window height.</param>
    /// <param name="checkQuietRefresh">False only for a view that is meant to change by itself (an animation that adds elements).</param>
    public static void Run(Func<FrameworkElement> view, VaultModel? model, Action<ViewHost>? test = null, IAppWindows? windows = null,
        bool dark = false, double? width = null, double? height = null, bool checkQuietRefresh = true)
    {
        ArgumentNullException.ThrowIfNull(view);
        StaTest.Dispatcher.VerifyAccess();
        AppTheme.Apply(dark ? AppearanceMode.Dark : AppearanceMode.Light);
        ViewHost? host = null;
        try
        {
            host = new ViewHost(view(), model, windows, width, height, Listener);
            test?.Invoke(host);
            host.Drain();
            _ = host.Render();
            host.Check(checkQuietRefresh);
        }
        finally
        {
            host?.Close();
            AppTheme.Apply(AppearanceMode.Light);
        }
    }

    /// <summary>
    /// <see cref="Run"/> twice, with the light and then the dark palette. <paramref name="test"/> gets a new
    /// view each time; it must leave the model as it found it or not depend on it.
    /// </summary>
    public static void RunInLightAndDark(Func<FrameworkElement> view, VaultModel? model, Action<ViewHost>? test = null,
        IAppWindows? windows = null, double? width = null, double? height = null)
    {
        Run(view, model, test, windows, dark: false, width, height);
        Run(view, model, test, windows, dark: true, width, height);
    }

    /// <summary>The folder the pictures of <paramref name="folder"/> are written to: <c>%TEMP%\vault-snap\&lt;folder&gt;</c>.</summary>
    /// <param name="folder">One folder name per package, for example <c>app-shell-renders</c>.</param>
    public static string PictureFolder(string folder)
    {
        RequireFileName(folder, nameof(folder));
        return Path.Combine(Path.GetTempPath(), "vault-snap", folder);
    }

    /// <summary>
    /// Draws <paramref name="element"/> as it is laid out now, on the background of its window, and writes
    /// it to <c>%TEMP%\vault-snap\&lt;folder&gt;\&lt;name&gt;-light.png</c> (<c>-dark.png</c> with the dark palette).
    /// Returns the full path. For a view in a harness window use <see cref="ViewHost.SavePng"/>; this one is
    /// for an element in another window (a sheet, a popover, an alert), which the test finds itself.
    /// </summary>
    /// <param name="element">Any element that is shown in a window (it must have been laid out).</param>
    /// <param name="folder">One folder name per package, for example <c>app-shell-renders</c>.</param>
    /// <param name="name">The file name without theme and extension, for example <c>sidebar-many-accounts</c>.</param>
    /// <param name="scale">2 for a picture with twice the pixels (small text is easier to judge).</param>
    public static string SavePng(FrameworkElement element, string folder, string name, double scale = 1)
    {
        ArgumentNullException.ThrowIfNull(element);
        RequireFileName(name, nameof(name));
        StaTest.Dispatcher.VerifyAccess();
        StaTest.Flush();
        var directory = PictureFolder(folder);
        _ = Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{name}-{(AppTheme.IsDark ? "dark" : "light")}.png");
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(Picture(element, scale)));
        using var stream = File.Create(path);
        encoder.Save(stream);
        return path;
    }

    /// <summary>The element as a bitmap, on the background of its window (a view alone is transparent where it draws nothing).</summary>
    internal static BitmapSource Picture(FrameworkElement element, double scale)
    {
        if (!(scale is >= 0.25 and <= 4)) throw new ArgumentOutOfRangeException(nameof(scale), scale, "A scale from 0.25 to 4.");
        if (element.ActualWidth < 1 || element.ActualHeight < 1)
        {
            throw new InvalidOperationException(
                $"{element.GetType().Name} has no size ({element.ActualWidth:0.#} x {element.ActualHeight:0.#}), so there is nothing to draw. Is it shown, and visible?");
        }
        var size = new Size(element.ActualWidth, element.ActualHeight);
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            var bounds = new Rect(size);
            var background = Window.GetWindow(element)?.Background ?? Application.Current.TryFindResource("WindowBackgroundBrush") as Brush;
            // A window of its own that is transparent (a popover, the tray panel) draws its own background.
            if (background is not null) context.DrawRectangle(background, null, bounds);
            // A brush of the element. Its coordinates are those of the element's parent: the element sits in them
            // at its offset (its margin, its place in a panel), so the viewbox starts there. Without that the
            // picture is shifted by the offset and loses its right and bottom edges. The viewbox has the size of
            // the layout slot, so empty edges are kept.
            var offset = VisualTreeHelper.GetOffset(element);
            var brush = new VisualBrush(element)
            {
                Stretch = Stretch.None,
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = new Rect(new Point(offset.X, offset.Y), size),
                ViewportUnits = BrushMappingMode.Absolute,
                Viewport = bounds,
            };
            context.DrawRectangle(brush, null, bounds);
        }
        var bitmap = new RenderTargetBitmap(
            Math.Max(1, (int)Math.Ceiling(size.Width * scale)), Math.Max(1, (int)Math.Ceiling(size.Height * scale)),
            96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static void RequireFileName(string value, string parameter)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameter);
        if (value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || value is "." or "..")
            throw new ArgumentException($"'{value}' is not a plain file name.", parameter);
    }

    private static BindingListener InstallListener()
    {
        var listener = new BindingListener();
        // Without a debugger WPF creates its trace sources only after Refresh.
        PresentationTraceSources.Refresh();
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning;
        _ = PresentationTraceSources.DataBindingSource.Listeners.Add(listener);
        return listener;
    }

    /// <summary>Collects what WPF's binding engine reports at warning level or worse, for the host that is up.</summary>
    internal sealed class BindingListener : TraceListener
    {
        private readonly List<string> messages = [];

        public bool Recording { get; set; }

        public IReadOnlyList<string> Take()
        {
            string[] taken = [.. messages];
            messages.Clear();
            return taken;
        }

        public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id, string? message)
        {
            if (Recording && eventType <= TraceEventType.Warning && message is not null) messages.Add($"{eventType} {id}: {message}");
        }

        public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id, string? format, params object?[]? args)
        {
            if (!Recording || eventType > TraceEventType.Warning || format is null) return;
            string text;
            try { text = args is { Length: > 0 } ? string.Format(System.Globalization.CultureInfo.InvariantCulture, format, args) : format; }
            catch (FormatException) { text = format; }
            messages.Add($"{eventType} {id}: {text}");
        }

        public override void Write(string? message)
        {
        }

        public override void WriteLine(string? message)
        {
        }
    }
}

/// <summary>A view on screen in a test window. Made by <see cref="ViewHarness.Run"/>.</summary>
public sealed class ViewHost
{
    private readonly ViewHarness.BindingListener listener;

    internal ViewHost(FrameworkElement view, VaultModel? model, IAppWindows? windows, double? width, double? height,
        ViewHarness.BindingListener listener)
    {
        this.listener = listener;
        View = view ?? throw new ArgumentNullException(nameof(view));
        Model = model;
        Window = model is null ? new Window() : new VaultWindow(model, windows ?? model.Windows);
        if (model is null) AppTheme.Attach(Window);
        // Off the screen and never activated: a test must not take the keyboard from the person at the PC.
        Window.Left = -20_000;
        Window.Top = -20_000;
        Window.ShowInTaskbar = false;
        Window.ShowActivated = false;
        Window.WindowStyle = WindowStyle.None;
        Window.ResizeMode = ResizeMode.NoResize;
        if (width is null && height is null) Window.SizeToContent = SizeToContent.WidthAndHeight;
        else
        {
            Window.Width = width ?? 600;
            Window.Height = height ?? 400;
        }
        Window.Content = view;
        _ = listener.Take();
        listener.Recording = true;
        Window.Show();
        Drain();
    }

    /// <summary>The view under test.</summary>
    public FrameworkElement View { get; }

    /// <summary>The window the view is in (the owner of its sheets and alerts).</summary>
    public Window Window { get; }

    /// <summary>The model in scope, if any.</summary>
    public VaultModel? Model { get; }

    /// <summary>Runs everything queued on the dispatcher. Call it after changing the model, before asserting on the view.</summary>
    public void Drain() => StaTest.Flush();

    /// <summary>The element with <c>x:Name</c> (or <c>Name</c>) <paramref name="name"/> of type <typeparamref name="T"/>. Fails when there is none.</summary>
    public T Find<T>(string name)
        where T : FrameworkElement =>
        TryFind<T>(name) ?? throw new InvalidOperationException(
            $"No {typeof(T).Name} named '{name}' in {View.GetType().Name}. Named elements: {string.Join(", ", All<FrameworkElement>().Select(e => e.Name).Where(n => n.Length > 0).Distinct())}");

    /// <summary>As <see cref="Find{T}"/>, or null.</summary>
    public T? TryFind<T>(string name)
        where T : FrameworkElement =>
        All<T>().FirstOrDefault(element => element.Name == name);

    /// <summary>Every element of type <typeparamref name="T"/> in the window, in visual order (template parts included).</summary>
    public IReadOnlyList<T> All<T>()
        where T : DependencyObject =>
        [.. Descendants(Window).OfType<T>()];

    /// <summary>
    /// Clicks the named button, toggle or list item as the user would: through its automation peer, so a
    /// hidden or disabled element fails the test instead of being clicked anyway. Drains afterwards.
    /// </summary>
    public void Click(string name) => Click(Find<FrameworkElement>(name));

    public void Click(FrameworkElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        var label = element.Name.Length > 0 ? $"'{element.Name}'" : element.GetType().Name;
        if (!element.IsVisible) throw new InvalidOperationException($"{label} is not visible, so the user cannot click it.");
        if (!element.IsEnabled) throw new InvalidOperationException($"{label} is disabled, so the user cannot click it.");
        var peer = UIElementAutomationPeer.CreatePeerForElement(element);
        if (peer?.GetPattern(PatternInterface.Invoke) is IInvokeProvider invoke) invoke.Invoke();
        else if (peer?.GetPattern(PatternInterface.Toggle) is IToggleProvider toggle) toggle.Toggle();
        else if (peer?.GetPattern(PatternInterface.SelectionItem) is ISelectionItemProvider item) item.Select();
        else throw new InvalidOperationException($"{label} ({element.GetType().Name}) is not something a click acts on.");
        Drain();
    }

    /// <summary>Replaces the text of the named text box as typing does (the caret ends up after the text). Drains afterwards.</summary>
    public void Type(string name, string text)
    {
        var box = Find<TextBox>(name);
        if (!box.IsVisible || !box.IsEnabled || box.IsReadOnly) throw new InvalidOperationException($"'{name}' cannot be typed into (hidden, disabled or read-only).");
        _ = box.Focus();
        box.Text = text;
        box.CaretIndex = text.Length;
        Drain();
    }

    /// <summary>Renders the window's content to a bitmap (at 96 dpi), as proof that it can be drawn.</summary>
    public BitmapSource Render()
    {
        Drain();
        var target = (FrameworkElement)Window.Content;
        var width = Math.Max(1, (int)Math.Ceiling(target.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(target.ActualHeight));
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(target);
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>
    /// Writes a picture of the view as it looks now to
    /// <c>%TEMP%\vault-snap\&lt;folder&gt;\&lt;name&gt;-light.png</c> (<c>-dark.png</c> with the dark palette, so the
    /// same call inside <see cref="ViewHarness.RunInLightAndDark"/> gives both files) and returns the path.
    /// Look at the pictures: the automatic checks do not see clipped text or a wrong color.
    /// </summary>
    /// <param name="folder">One folder name per package, for example <c>app-shell-renders</c>.</param>
    /// <param name="name">The file name without theme and extension: the view and its state, for example <c>sidebar-search-no-result</c>.</param>
    /// <param name="element">
    /// What to draw: by default the whole content of the harness window. Pass the content of a sheet, a
    /// popover or an alert (each is a window of its own; find it through <c>Window.OwnedWindows</c> or
    /// <see cref="OpenWindows"/>) to draw that.
    /// </param>
    /// <param name="scale">2 for a picture with twice the pixels.</param>
    public string SavePng(string folder, string name, FrameworkElement? element = null, double scale = 1)
    {
        Drain();
        return ViewHarness.SavePng(element ?? (FrameworkElement)Window.Content, folder, name, scale);
    }

    /// <summary>
    /// The windows that are open besides the harness window, newest last: the sheets, alerts and popovers
    /// the view has presented (<c>.Content</c> of one is what <see cref="SavePng"/> takes as its element).
    /// </summary>
    public IReadOnlyList<Window> OpenWindows() =>
        [.. Application.Current.Windows.OfType<Window>().Where(window => !ReferenceEquals(window, Window) && window.IsVisible)];

    /// <summary>The binding errors and warnings WPF reported since the view was shown (or since the last call).</summary>
    public IReadOnlyList<string> TakeBindingErrors() => listener.Take();

    /// <summary>
    /// Fails when a refresh with nothing changed alters the view. The harness calls it after every test
    /// body; call it yourself at a point of interest. <paramref name="alsoNotify"/> are further objects
    /// the view observes (a service, the Guard clock).
    /// </summary>
    public void AssertQuietRefresh(params ModelObject[] alsoNotify)
    {
        Drain();
        var before = Snapshot();
        Model?.NotifyChanged();
        foreach (var observed in alsoNotify) observed.NotifyChanged();
        foreach (var view in All<AppView>()) view.InvalidateForTest();
        Drain();
        var after = Snapshot();
        var differences = before.DifferencesTo(after);
        if (differences.Count > 0)
        {
            throw new InvalidOperationException(
                "A refresh with nothing changed altered the view (lists must use SyncedList, and a bound property must not return a new object on every read):\n  " +
                string.Join("\n  ", differences));
        }
    }

    internal void Check(bool quietRefresh)
    {
        Drain();
        var problems = new List<string>();
        problems.AddRange(TextBoxProblems());
        if (quietRefresh)
        {
            try { AssertQuietRefresh(); }
            catch (InvalidOperationException error) { problems.Add(error.Message); }
        }
        problems.AddRange(listener.Take().Select(message => "Binding: " + message));
        if (problems.Count > 0) throw new InvalidOperationException($"{View.GetType().Name} failed the view checks:\n" + string.Join("\n", problems));
    }

    internal void Close()
    {
        listener.Recording = false;
        _ = listener.Take();
        Window.Close();
        StaTest.Flush();
    }

    private List<string> TextBoxProblems()
    {
        var problems = new List<string>();
        foreach (var box in All<TextBox>())
        {
            if (BindingOperations.GetBindingExpression(box, TextBox.TextProperty) is not { } expression) continue;
            var binding = expression.ParentBinding;
            // A part of a control template: the control that owns it decides.
            if (binding.RelativeSource is { Mode: RelativeSourceMode.TemplatedParent }) continue;
            // TextBox.Text binds two-way by default.
            if (binding.Mode is BindingMode.OneWay or BindingMode.OneTime) continue;
            var label = box.Name.Length > 0 ? $"TextBox '{box.Name}'" : $"A TextBox bound to '{binding.Path?.Path}'";
            if (binding.UpdateSourceTrigger != UpdateSourceTrigger.PropertyChanged)
            {
                problems.Add($"{label}: its Text binding needs UpdateSourceTrigger=PropertyChanged. With the default (LostFocus) a refresh of the view puts the old text back while the user types.");
            }
            if (expression.ResolvedSource is { } source && expression.ResolvedSourcePropertyName is { Length: > 0 } property &&
                source.GetType().GetProperty(property) is { } info && info.PropertyType != typeof(string))
            {
                problems.Add($"{label}: its Text binding writes to {source.GetType().Name}.{property}, a {info.PropertyType.Name}. Bind to a string property and convert in its setter; a converted value is rewritten while the user types.");
            }
        }
        return problems;
    }

    private ViewSnapshot Snapshot()
    {
        var elements = Descendants(Window).ToList();
        var state = new List<(DependencyObject Element, string State)>();
        foreach (var element in elements)
        {
            switch (element)
            {
                case TextBox box:
                    state.Add((box, $"text '{box.Text}', caret {box.CaretIndex}, selection {box.SelectionStart}+{box.SelectionLength}"));
                    break;
                case Selector selector:
                    state.Add((selector, $"selected index {selector.SelectedIndex}"));
                    break;
                case ScrollViewer scroll:
                    state.Add((scroll, $"scrolled to {scroll.HorizontalOffset:0.##},{scroll.VerticalOffset:0.##}"));
                    break;
            }
        }
        return new ViewSnapshot(elements, state, FocusManager.GetFocusedElement(Window) as DependencyObject);
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        var count = root is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetChildrenCount(root) : 0;
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var below in Descendants(child)) yield return below;
        }
        // An open popup is a tree of its own.
        if (root is Popup { Child: { } popupChild })
        {
            yield return popupChild;
            foreach (var below in Descendants(popupChild)) yield return below;
        }
    }

    private static string Describe(DependencyObject element) =>
        element is FrameworkElement { Name.Length: > 0 } named ? $"{element.GetType().Name} '{named.Name}'" : element.GetType().Name;

    private sealed record ViewSnapshot(List<DependencyObject> Elements, List<(DependencyObject Element, string State)> State, DependencyObject? Focus)
    {
        public List<string> DifferencesTo(ViewSnapshot later)
        {
            var differences = new List<string>();
            var same = Math.Min(Elements.Count, later.Elements.Count);
            var first = 0;
            while (first < same && ReferenceEquals(Elements[first], later.Elements[first])) first++;
            if (first < same || Elements.Count != later.Elements.Count)
            {
                var was = first < Elements.Count ? Describe(Elements[first]) : "nothing";
                var now = first < later.Elements.Count ? Describe(later.Elements[first]) : "nothing";
                var parent = first < Elements.Count && VisualTreeHelper.GetParent(Elements[first]) is { } owner ? Describe(owner) : "the window";
                differences.Add($"elements were rebuilt: {Elements.Count} before, {later.Elements.Count} after; the first that differs was {was} and is now {now} (inside {parent})");
                return differences;
            }
            for (var i = 0; i < State.Count; i++)
            {
                if (State[i].State != later.State[i].State) differences.Add($"{Describe(State[i].Element)}: {State[i].State} became {later.State[i].State}");
            }
            if (!ReferenceEquals(Focus, later.Focus)) differences.Add("the focused element changed");
            return differences;
        }
    }
}
