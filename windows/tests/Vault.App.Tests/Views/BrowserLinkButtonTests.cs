using System.Windows;
using System.Windows.Controls;
using Vault.App.Tests.Support;
using Vault.App.Views;

namespace Vault.App.Tests.Views;

/// <summary>
/// Port of Tests/VaultAppTests/BrowserLinkButtonTests.swift. Swift builds mouse events for button 3 and hands
/// them to <c>otherMouseDown</c> and <c>otherMouseUp</c>; here the same two methods get the point of the event.
/// </summary>
[Collection(WpfCollection.Name)]
public sealed class BrowserLinkButtonTests
{
    [Fact]
    public void TestMiddleClickAndContextMenuOpenOnceAndRespectDisabledState() => AppTest.Run(() =>
    {
        var opens = 0;
        var copies = 0;
        var button = new BrowserLinkButton
        {
            Title = "Trade URL", Url = new Uri("https://steamcommunity.com/id/me/tradeoffers/privacy"),
            Open = () => opens += 1, Copy = () => copies += 1,
        };
        ViewHarness.Run(() => button, null, host =>
        {
            var inner = host.Find<Button>("LinkButton");
            // button.frame = NSRect(x: 0, y: 0, width: 160, height: 30)
            inner.Width = 160;
            inner.Height = 30;
            host.Drain();
            var point = new Point(10, 10);
            button.OtherMouseDown(point);
            button.OtherMouseUp(point);
            Assert.Equal(1, opens);
            button.OtherMouseUp(point);
            Assert.Equal(1, opens); // A release without a press must not open another tab
            button.OtherMouseDown(point);
            button.OtherMouseUp(new Point(300, 10));
            Assert.Equal(1, opens); // Dragging outside cancels the middle click
            var menu = button.MenuFor();
            Assert.NotNull(menu);
            Assert.Equal(new[] { "Open in new tab", "Copy link" }, menu.Items.OfType<MenuItem>().Select(item => (string)item.Header));
            foreach (var item in menu.Items.OfType<MenuItem>()) item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Equal(2, opens);
            Assert.Equal(1, copies);
            button.IsEnabled = false;
            button.OtherMouseDown(point);
            button.OtherMouseUp(point);
            Assert.Null(button.MenuFor());
            Assert.Equal(2, opens);
            // Windows: the menu is the button's own context menu, which WPF does not show for a disabled button.
            Assert.False(inner.IsEnabled);
            Assert.False(ContextMenuService.GetShowOnDisabled(inner));
        }, width: 240, height: 80);
    });
}
