using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Vault.App.Design;
using Vault.App.Tests.Support;
using Vault.Core;

namespace Vault.App.Tests.Views;

/// <summary>What the tests of the confirmations window, the account details tabs and the customer ledger share.</summary>
internal static class ConfirmTestSupport
{
    /// <summary>The picture folder of this package: %TEMP%\vault-snap\app-confirm-renders.</summary>
    public const string Pictures = "app-confirm-renders";

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    /// <summary>Pumps the dispatcher until <paramref name="condition"/> holds.</summary>
    public static void WaitFor(Func<bool> condition, string what) => StaTest.PumpUntil(condition, Timeout, what);

    /// <summary>A web session that never reaches Steam (the views only check that there is one).</summary>
    public static WebSession Session() => new() { SteamID = "76561198000000001", AccessToken = "access", RefreshToken = "refresh" };

    /// <summary>An account that is signed in and has everything the confirmations window needs.</summary>
    public static Account SignedIn(string name = "Main trader", string? login = null) => TestVault.Account(name, login, guard: true) with
    {
        Password = "hunter2",
        SteamID = "76561198000000001",
        WebSession = Session(),
    };

    public static Confirmation Trade(string id, string headline = "Trade with Gabe", params string[] summary) => new()
    {
        Id = id,
        Nonce = "n" + id,
        Type = (long)ConfirmationKind.Trade,
        TypeName = "Trade offer",
        Headline = headline,
        Summary = summary.Length == 0 ? ["You will give 2 items", "You will receive 1 item"] : [.. summary],
        AcceptLabel = "Accept",
        CancelLabel = "Cancel",
        CreationTime = DateTimeOffset.Now.AddMinutes(-95),
    };

    public static Confirmation Listing(string id, string headline = "Mann Co. Supply Crate Key") => new()
    {
        Id = id,
        Nonce = "n" + id,
        Type = (long)ConfirmationKind.MarketListing,
        TypeName = "Market listing",
        Headline = headline,
        Summary = ["Sell for $2.49 ($2.17 after fees)"],
        AcceptLabel = "Create listing",
        CancelLabel = "Cancel",
        CreationTime = DateTimeOffset.Now.AddHours(-26),
    };

    /// <summary>Every element under <paramref name="root"/>, visual and logical (a sheet window included).</summary>
    public static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        var seen = new HashSet<DependencyObject>();
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (!seen.Add(current)) continue;
            yield return current;
            if (current is Visual or System.Windows.Media.Media3D.Visual3D)
            {
                for (var i = VisualTreeHelper.GetChildrenCount(current) - 1; i >= 0; i--) stack.Push(VisualTreeHelper.GetChild(current, i));
            }
            foreach (var child in LogicalTreeHelper.GetChildren(current).OfType<DependencyObject>()) stack.Push(child);
        }
    }

    public static T FindIn<T>(DependencyObject root, string name)
        where T : FrameworkElement =>
        Descendants(root).OfType<T>().FirstOrDefault(element => element.Name == name)
        ?? throw new InvalidOperationException($"No {typeof(T).Name} named '{name}'.");

    /// <summary>The texts of every TextBlock under <paramref name="root"/>, in tree order.</summary>
    public static List<string> Texts(DependencyObject root) =>
        [.. Descendants(root).OfType<TextBlock>().Where(text => text.IsVisible).Select(text => text.Text)];

    /// <summary>The open alert of the window: its title, message and button titles.</summary>
    public static (string Title, string? Message, List<string> Buttons) Alert(Window owner)
    {
        StaTest.Flush();
        var sheet = SheetHost.Current(owner) ?? throw new InvalidOperationException("No alert is open.");
        // Alerts.Build: a StackPanel with the title, the message when there is one, then the row of buttons.
        var children = ((Panel)sheet.Content).Children.OfType<FrameworkElement>().ToList();
        var texts = children.OfType<TextBlock>().Select(t => t.Text).ToList();
        var row = children.OfType<Panel>().Last();
        var buttons = row.Children.OfType<Button>().Select(b => b.Content as string ?? "").ToList();
        return (texts[0], texts.Count > 1 ? texts[1] : null, buttons);
    }

    /// <summary>Presses the alert button titled <paramref name="title"/> as a click does.</summary>
    public static void PressAlert(Window owner, string title)
    {
        StaTest.Flush();
        var sheet = SheetHost.Current(owner) ?? throw new InvalidOperationException("No alert is open.");
        var button = Descendants(sheet.Content).OfType<Button>().First(b => b.Content as string == title);
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        StaTest.Flush();
    }

    public static bool HasAlert(Window owner)
    {
        StaTest.Flush();
        return SheetHost.Current(owner) is not null;
    }

    /// <summary>Clicks a button that is not named (a row's action) through the harness, so hidden or disabled ones fail.</summary>
    /// <summary>
    /// The open sheet's whole window, for a picture. ViewHarness.SavePng of an element draws it shifted by its own
    /// margin (an alert's content has 20 on each side, the sheet's card leaves room for its shadow), which cuts
    /// off the right edge and the buttons; the window itself has no offset.
    /// </summary>
    public static FrameworkElement SheetPicture(Window owner)
    {
        var content = SheetHost.Current(owner)?.Content ?? throw new InvalidOperationException("No sheet is open.");
        // Let the sheet's fade and slide in (Motion.SnappyFast, 0.18 s) finish, or the picture is half transparent.
        var opened = System.Diagnostics.Stopwatch.StartNew();
        StaTest.PumpUntil(() => opened.ElapsedMilliseconds >= 400, Timeout, "the sheet's opening animation");
        return Window.GetWindow(content) ?? (FrameworkElement)content;
    }

    /// <summary>A button's title: its string content, or the text of the TextBlock it holds.</summary>
    public static string? ButtonText(Button button) => button.Content switch
    {
        string text => text,
        TextBlock block => block.Text,
        _ => null,
    };

    public static void ClickIn(ViewHost host, DependencyObject root, string name) => host.Click(FindIn<FrameworkElement>(root, name));
}

/// <summary>Records what the views ask Windows to open (a browser, File Explorer), instead of opening it.</summary>
internal sealed class LaunchRecorder : Vault.App.Platform.IShellLauncher, IDisposable
{
    private readonly Vault.App.Platform.IShellLauncher previous = Vault.App.Platform.Shell.Launcher;

    public LaunchRecorder() => Vault.App.Platform.Shell.Launcher = this;

    public List<string> Opened { get; } = [];

    public bool Open(string target)
    {
        lock (Opened) Opened.Add(target);
        return true;
    }

    public bool Select(string path)
    {
        lock (Opened) Opened.Add("select:" + path);
        return true;
    }

    public void Dispose() => Vault.App.Platform.Shell.Launcher = previous;
}

/// <summary>Records what a view asks the app's windows to do, instead of doing it.</summary>
internal sealed class RecordingWindows : IAppWindows
{
    public List<(string Id, Guid? Value)> Opened { get; } = [];

    public List<(string Id, Guid? Value)> Dismissed { get; } = [];

    public int Activations { get; private set; }

    public OpenWindowAction OpenWindow => (id, value) => Opened.Add((id, value));

    public DismissWindowAction DismissWindow => (id, value) => Dismissed.Add((id, value));

    public void OpenSettings() => Opened.Add(("settings", null));

    public void Activate() => Activations++;

    public void Quit() => throw new InvalidOperationException("A view test must not quit the app.");

    public Window? Find(string id, Guid? value = null) => null;
}
