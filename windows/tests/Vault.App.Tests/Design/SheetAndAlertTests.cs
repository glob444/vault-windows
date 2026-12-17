using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using Vault.App.Design;
using Vault.App.Tests.Support;

namespace Vault.App.Tests.Design;

/// <summary>SheetHost (queue, dimming, results), Alerts (arrangement, roles, results) and the file dialog settings.</summary>
[Collection(WpfCollection.Name)]
public sealed class SheetAndAlertTests
{
    private static Window OffScreenOwner()
    {
        var owner = new Window
        {
            Left = -20_000,
            Top = -20_000,
            Width = 600,
            Height = 400,
            ShowInTaskbar = false,
            ShowActivated = false,
            Content = new Grid(),
        };
        AppTheme.Attach(owner);
        owner.Show();
        return owner;
    }

    [Fact]
    public void ArrangeAddsCancelAndPutsItLast()
    {
        var delete = AlertButton.Destructive("Delete");
        var arranged = Alerts.Arrange([AlertButton.Cancel(), delete]);
        Assert.Equal(["Delete", "Cancel"], arranged.Select(b => b.Title));
        // macOS adds Cancel to a confirmation dialog that has none (Accept all / Deny all).
        var added = Alerts.Arrange([new AlertButton("Accept all")]);
        Assert.Equal(["Accept all", "Cancel"], added.Select(b => b.Title));
        Assert.Equal(AlertRole.Cancel, added[1].Role);
    }

    [Fact]
    public void DestructiveIsNeverTheDefault()
    {
        Assert.Null(Alerts.DefaultButton(Alerts.Arrange([AlertButton.Destructive("Delete"), AlertButton.Cancel()])));
        var move = new AlertButton("Move");
        Assert.Same(move, Alerts.DefaultButton(Alerts.Arrange([move, AlertButton.Cancel()])));
        var ok = Alerts.Arrange([new AlertButton("OK")]);
        Assert.Single(ok);
        Assert.Same(ok[0], Alerts.DefaultButton(ok));
    }

    [Fact]
    public void AlertViewHasTheRightButtons() => StaTest.Run(() =>
    {
        var arranged = Alerts.Arrange([AlertButton.Destructive("Delete"), AlertButton.Cancel()]);
        var view = Alerts.Build("Delete Main?", "The account moves to Deleted and can be restored any time.", arranged);
        view.Measure(new Size(1000, 1000));
        var buttons = FindAll<Button>(view);
        Assert.Equal(["Delete", "Cancel"], buttons.Select(b => (string)b.Content));
        Assert.False(buttons[0].IsDefault);
        Assert.True(buttons[1].IsCancel);
        Assert.Equal("Delete Main?", System.Windows.Automation.AutomationProperties.GetName(view));
    });

    [Fact]
    public void SheetsQueueOnePerWindowAndDimTheOwner() => StaTest.Run(() =>
    {
        var owner = OffScreenOwner();
        try
        {
            var first = SheetHost.Present(owner, new Border { Width = 200, Height = 100 });
            var second = SheetHost.Present(owner, new Border { Width = 200, Height = 100 });
            Assert.True(first.IsOpen);
            Assert.False(second.IsOpen);
            Assert.Same(first, SheetHost.Current(owner));
            Assert.Equal(2, SheetHost.Count(owner));
            var layer = AdornerLayer.GetAdornerLayer((UIElement)owner.Content);
            Assert.NotNull(layer);
            Assert.NotNull(layer!.GetAdorners((UIElement)owner.Content));

            first.Close("done");
            Assert.True(first.Result.IsCompleted);
            Assert.Equal("done", first.Result.Result);
            Assert.True(second.IsOpen);
            Assert.True(SheetHost.Close(second.Content));
            Assert.Null(second.Result.Result);
            Assert.Equal(0, SheetHost.Count(owner));
            Assert.Null(layer.GetAdorners((UIElement)owner.Content));
        }
        finally
        {
            owner.Close();
        }
    });

    [Fact]
    public void ClosingTheOwnerEndsItsSheets() => StaTest.Run(() =>
    {
        var owner = OffScreenOwner();
        var sheet = SheetHost.Present(owner, new Border { Width = 100, Height = 50 });
        owner.Close();
        Assert.True(sheet.IsClosed);
        Assert.Null(sheet.Result.Result);
    });

    [Fact]
    public void SheetSitsUnderTheOwnersTop()
    {
        var place = SheetHost.Placement(new Rect(100, 50, 600, 400), new Size(232, 132));
        Assert.Equal(100 + (600 - 232) / 2.0, place.X);
        Assert.Equal(50 + SheetHost.TopGap - SheetHost.ShadowRoom, place.Y);
    }

    [Fact]
    public void AlertReturnsThePressedButtonAndRunsItsAction() => StaTest.RunAsync(async () =>
    {
        var owner = OffScreenOwner();
        try
        {
            var deleted = false;
            var shown = Alerts.Show(owner, "Delete Main?", null, AlertButton.Destructive("Delete", () => deleted = true), AlertButton.Cancel());
            var sheet = SheetHost.Current(owner);
            Assert.NotNull(sheet);
            var delete = FindAll<Button>(sheet!.Content).First(b => (string)b.Content == "Delete");
            delete.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            var pressed = await shown;
            Assert.Equal("Delete", pressed.Title);
            Assert.True(deleted);
        }
        finally
        {
            owner.Close();
        }
    });

    [Fact]
    public void ConfirmIsFalseWhenDismissed() => StaTest.RunAsync(async () =>
    {
        var owner = OffScreenOwner();
        try
        {
            using var lockScreen = new CancellationTokenSource();
            var confirm = Alerts.Confirm(owner, "Clear change history?", "This removes saved edit versions.", "Clear change history", destructive: true, lockScreen.Token);
            Assert.NotNull(SheetHost.Current(owner));
            lockScreen.Cancel();
            Assert.False(await confirm);
            Assert.Null(SheetHost.Current(owner));

            var again = Alerts.Confirm(owner, "Move?", null, "Move");
            var cancel = FindAll<Button>(SheetHost.Current(owner)!.Content).Single(b => b.IsCancel);
            cancel.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Assert.False(await again);
        }
        finally
        {
            owner.Close();
        }
    });

    [Fact]
    public void FileDialogSettingsMatchThePanels()
    {
        var import = new OpenFileOptions { CanChooseFiles = true, CanChooseDirectories = true, AllowsMultipleSelection = true };
        var flags = FileDialogs.OpenFlags(import);
        Assert.NotEqual(0u, flags & FileDialogs.Interop.FosAllowMultiSelect);
        Assert.Equal(0u, flags & FileDialogs.Interop.FosPickFolders);
        var sda = new OpenFileOptions { CanChooseFiles = false, CanChooseDirectories = true };
        Assert.NotEqual(0u, FileDialogs.OpenFlags(sda) & FileDialogs.Interop.FosPickFolders);

        Assert.Empty(FileDialogs.Filters([]));
        Assert.Equal([("SVG image (*.svg)", "*.svg")], FileDialogs.Filters([FileType.Svg]));
        var two = FileDialogs.Filters([FileType.Svg, FileType.VaultArchive]);
        Assert.Equal(("All supported", "*.svg;*.vaultexport"), two[0]);
        Assert.Equal(3, two.Count);

        Assert.Equal("maFile", FileDialogs.DefaultExtension("Main.maFile", []));
        Assert.Equal("svg", FileDialogs.DefaultExtension(null, [FileType.Svg]));
        Assert.Null(FileDialogs.DefaultExtension("notes", []));
        Assert.True(FileType.VaultArchive.Matches(@"C:\x\backup.VAULTEXPORT"));
        Assert.False(FileType.Svg.Matches("logo.png"));
        Assert.True(FileType.All.Matches("anything"));
    }

    private static List<T> FindAll<T>(DependencyObject root) where T : DependencyObject
    {
        var found = new List<T>();
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is T match) found.Add(match);
            found.AddRange(FindAll<T>(child));
        }
        return found;
    }
}
