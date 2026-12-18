using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vault.App.Design;
using Vault.App.Tests.Support;
using Vault.Core;

namespace Vault.App.Tests.Views;

/// <summary>Fixtures and helpers of the account screens' tests (package 6).</summary>
internal static class AccountScreens
{
    /// <summary>The picture folder: <c>%TEMP%\vault-snap\app-accounts-renders</c>.</summary>
    public const string Pictures = "app-accounts-renders";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public static void WaitFor(Func<bool> condition, string what) => StaTest.PumpUntil(condition, Timeout, what);

    /// <summary>Every element under <paramref name="root"/>, visual and logical.</summary>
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

    public static T In<T>(DependencyObject root, string name) where T : FrameworkElement =>
        Descendants(root).OfType<T>().FirstOrDefault(element => element.Name == name)
        ?? throw new InvalidOperationException($"No {typeof(T).Name} named '{name}'.");

    /// <summary>The texts of the visible TextBlocks under <paramref name="root"/>.</summary>
    public static List<string> Texts(DependencyObject root) =>
        [.. Descendants(root).OfType<TextBlock>().Where(text => text.IsVisible).Select(text => text.Text)];

    /// <summary>The visible button whose content (or automation name) is <paramref name="title"/>.</summary>
    public static ButtonBase ButtonTitled(DependencyObject root, string title) =>
        Descendants(root).OfType<ButtonBase>().FirstOrDefault(button => button.IsVisible &&
            (button.Content as string == title || System.Windows.Automation.AutomationProperties.GetName(button) == title))
        ?? throw new InvalidOperationException($"No visible button '{title}'.");

    /// <summary>The visible text box whose automation name is <paramref name="name"/>.</summary>
    public static TextBox FieldNamed(DependencyObject root, string name) =>
        Descendants(root).OfType<TextBox>().FirstOrDefault(box => box.IsVisible && System.Windows.Automation.AutomationProperties.GetName(box) == name)
        ?? throw new InvalidOperationException($"No visible text box '{name}'.");

    /// <summary>Types into a text box that has no x:Name (a row's field) as <see cref="ViewHost.Type"/> does.</summary>
    public static void TypeInto(TextBox box, string text)
    {
        if (!box.IsVisible || !box.IsEnabled || box.IsReadOnly) throw new InvalidOperationException("The text box cannot be typed into.");
        _ = box.Focus();
        box.Text = text;
        box.CaretIndex = text.Length;
        StaTest.Flush();
    }

    /// <summary>Types one character after the caret, as a key press does.</summary>
    public static void Append(TextBox box, string text)
    {
        _ = box.Focus();
        box.SelectedText = "";
        box.CaretIndex = box.Text.Length;
        box.SelectedText = text;
        box.CaretIndex = box.Text.Length;
        StaTest.Flush();
    }

    /// <summary>What a picture of a sheet or alert should show: its whole window (its Content, or the window's, draws shifted by the chrome's margin and cut off).</summary>
    public static FrameworkElement WholeSheet(Sheet sheet) => Window.GetWindow((DependencyObject)sheet.Content)!;

    /// <summary>The open alert or sheet of the window.</summary>
    public static Sheet OpenSheet(Window owner)
    {
        WaitFor(() => SheetHost.Current(owner) is not null, "an alert or sheet to open");
        return SheetHost.Current(owner)!;
    }

    /// <summary>Presses the button titled <paramref name="title"/> of the window's alert.</summary>
    public static void PressAlert(ViewHost host, string title)
    {
        var sheet = OpenSheet(host.Window);
        host.Click(ButtonTitled((DependencyObject)sheet.Content, title));
        WaitFor(() => SheetHost.Current(host.Window) is null, "the alert to close");
    }

    /// <summary>A small PNG picture (a blue square with a darker band).</summary>
    public static byte[] Png(int width = 64, int height = 40)
    {
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6)), null, new Rect(0, 0, width, height));
            context.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x1E, 0x3A, 0x8A)), null, new Rect(0, height / 3.0, width, height / 3.0));
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    /// <summary>A web session whose refresh token expires on 2030-01-15 (an unsigned token: only its "exp" is read).</summary>
    public static WebSession Session()
    {
        static string Part(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var token = $"{Part("{\"alg\":\"none\"}")}.{Part("{\"exp\":1894665600}")}.c2ln";
        return new WebSession { SteamID = "76561198000000001", AccessToken = token, RefreshToken = token };
    }

    /// <summary>An account with every section filled: Guard, password, SteamID, revocation code, two details (one secret), notes, a file.</summary>
    public static Account FullAccount(string name = "Main trading account") => TestVault.Account(name, "main_trader", guard: true) with
    {
        Password = "hunter2-correct",
        SteamID = "76561198000000001",
        GuardSecrets = TestVault.GuardSecrets() with { RevocationCode = "R12345" },
        Fields =
        [
            new Field { Label = "Email", Value = "main.trader@example.com" },
            new Field { Label = "CD key", Value = "ABCDE-FGHIJ-KLMNO", Kind = FieldKind.Secret },
        ],
        Notes = "Bought in 2019 from the original owner.\nTrade hold ends in March.",
        Attachments = [new Attachment { Filename = "purchase receipt.pdf", Label = "Receipt", ByteCount = 48_213 }],
    };

    /// <summary>A vault that shows <paramref name="selected"/> (the first of the accounts) in the details column.</summary>
    public static TestVault VaultShowing(Account selected, params Account[] others)
    {
        var vault = new TestVault(new VaultDocument { Accounts = [selected, .. others] }, authenticate: _ => Task.FromResult(true));
        vault.Model.SelectedID = selected.Id;
        return vault;
    }

    public static Account Saved(TestVault vault, Guid id) => vault.Model.Accounts.First(account => account.Id == id);
}
