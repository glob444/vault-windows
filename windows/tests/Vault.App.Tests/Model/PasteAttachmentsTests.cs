using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Vault.App.Design;
using Vault.App.Platform;
using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;

namespace Vault.App.Tests.Model;

// Port of Tests/VaultAppTests/PasteAttachmentsTests.swift. The first five tests are about
// PastedAttachment.Read and the paste key, which are Platform/Pasteboard.cs; the platform package has its own,
// wider tests of them (PlatformPasteAttachmentTests). They are kept here too so that every Swift test of the
// file has its counterpart in one place.
//
// Not one-to-one:
// - Swift's named NSPasteboard is a MemoryPasteboard (it reads pictures through the same decoder as the
//   real clipboard); no test here touches the clipboard of the PC.
// - testOnlyPlainCommandVIsAPaste: ⌘V is Ctrl+V. WPF tells the V key by its key code, so "V" with Caps Lock
//   is the same key and has no case of its own; Caps Lock is not a modifier key in WPF.
[Collection(WpfCollection.Name)]
public sealed class PasteAttachmentsTests
{
    /// <summary>Swift: a new NSBitmapImageRep of 2 by 2 pixels with alpha, as PNG.</summary>
    private static byte[] PngFixture() => PlatformPictures.Encode(new PngBitmapEncoder(), PlatformPictures.Source(2, 2, new uint[4]));

    [Fact]
    public void TestScreenshotBecomesATimestampedPNG()
    {
        var board = new MemoryPasteboard();
        var png = PngFixture();
        board.SetData(png, PasteboardImageFormat.Png);
        var now = new DateTimeOffset(new DateTime(2026, 11, 17, 9, 5, 7, DateTimeKind.Local));
        var items = PastedAttachment.Read(board, now);
        Assert.Equal([new PastedAttachment("Pasted image 2026-11-17 at 09.05.07.png", png)], items);
    }

    [Fact]
    public void TestTIFFImageIsConvertedToPNG()
    {
        var board = new MemoryPasteboard();
        var tiff = PlatformPictures.Encode(new TiffBitmapEncoder(), PlatformPictures.Source(2, 2, new uint[4]));
        board.SetData(tiff, PasteboardImageFormat.Tiff);
        var item = PastedAttachment.Read(board).FirstOrDefault();
        Assert.NotNull(item);
        Assert.EndsWith(".png", item.Filename, StringComparison.Ordinal);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, item.Data[..4]);
    }

    [Fact]
    public void TestTextIsLeftToTheFocusedField()
    {
        var board = new MemoryPasteboard();
        _ = board.SetString("a note");
        Assert.Empty(PastedAttachment.Read(board));
        _ = board.ClearContents();
        Assert.Empty(PastedAttachment.Read(board));
    }

    [Fact]
    public void TestCopiedFilesAttachButFoldersAreSkipped()
    {
        using var root = new TempDirectory();
        var file = root.File("receipt.pdf");
        var folder = root.File("Folder");
        File.WriteAllBytes(file, "pdf"u8.ToArray());
        _ = Directory.CreateDirectory(folder);

        var board = new MemoryPasteboard();
        board.WriteFiles([file, folder]);
        Assert.Equal([new PastedAttachment("receipt.pdf", "pdf"u8.ToArray())], PastedAttachment.Read(board));

        // Only a folder: nothing to attach, and its name is not pasted as an image.
        var folderOnly = new MemoryPasteboard();
        folderOnly.WriteFiles([folder]);
        Assert.Empty(PastedAttachment.Read(folderOnly));
    }

    [Fact]
    public void TestOnlyPlainCommandVIsAPaste()
    {
        Assert.True(PasteShortcut.IsPaste(Key.V, ModifierKeys.Control));
        Assert.False(PasteShortcut.IsPaste(Key.V, ModifierKeys.Control | ModifierKeys.Shift));
        Assert.False(PasteShortcut.IsPaste(Key.V, ModifierKeys.Control | ModifierKeys.Alt));
        Assert.False(PasteShortcut.IsPaste(Key.V, ModifierKeys.None));
        Assert.False(PasteShortcut.IsPaste(Key.C, ModifierKeys.Control));
    }

    [Fact]
    public void TestPastedImageIsSavedEncryptedOnTheAccount() => AppTest.Run(() =>
    {
        using var root = new TempDirectory();
        using var key = SymmetricKey.Generate(256);
        var store = new VaultStore(Path.Combine(root.Path, "store"));
        var account = new Account { DisplayName = "Example account", Login = "example" };
        var document = new VaultDocument { Accounts = [account] };
        store.Save(document, key);
        // A Swift SymmetricKey is a value: the model gets its own copy, which it erases when it locks.
        using var model = new VaultModel(store, new SymmetricKey(key.Span), document, Path.Combine(root.Path, "inbox"));
        try
        {
            var text = new MemoryPasteboard();
            _ = text.SetString("not an image");
            Assert.False(model.PasteAttachments(text, account));
            Assert.Empty(model.Accounts[0].Attachments);

            var board = new MemoryPasteboard();
            var png = PngFixture();
            board.SetData(png, PasteboardImageFormat.Png);
            Assert.True(model.PasteAttachments(board, account));
            var attachment = model.Accounts[0].Attachments.First;
            Assert.NotNull(attachment);
            Assert.StartsWith("Pasted image ", attachment.Filename, StringComparison.Ordinal);
            Assert.Equal(png.Length, attachment.ByteCount);
            Assert.Equal(png, store.LoadAttachment(attachment.Id, key));

            model.Lock();
            Assert.False(model.PasteAttachments(board, account));
        }
        finally
        {
            _ = model.FlushAllHistory();
        }
    });

    // MARK: Windows only

    /// <summary>Without a pasteboard argument the model reads its own pasteboard (Swift's default argument, <c>.general</c>).</summary>
    [Fact]
    public void ThePasteReadsTheModelsOwnPasteboardAndNamesWhatItAttached() => AppTest.Run(() =>
    {
        using var files = new TempDirectory();
        var account = TestVault.Account("Main");
        using var vault = new TestVault(new VaultDocument { Accounts = [account] });
        var model = vault.Model;

        Assert.False(model.PasteAttachments(account));

        var one = files.File("receipt.final.pdf");
        File.WriteAllBytes(one, [1, 2, 3]);
        vault.Pasteboard.WriteFiles([one]);
        Assert.True(model.PasteAttachments(account));
        Assert.Equal("Attached receipt.final.pdf", model.StatusMessage);
        var first = Assert.Single(model.Accounts[0].Attachments);
        // The label is the name without its last extension.
        Assert.Equal(("receipt.final.pdf", "receipt.final", 3L), (first.Filename, first.Label, first.ByteCount));

        var two = files.File("b.txt");
        File.WriteAllBytes(two, [4]);
        _ = vault.Pasteboard.ClearContents();
        vault.Pasteboard.WriteFiles([one, two]);
        // The account as the caller still has it (without the first attachment): the model's own copy is used.
        Assert.True(model.PasteAttachments(account));
        Assert.Equal("Attached 2 files", model.StatusMessage);
        Assert.Equal(["receipt.final.pdf", "receipt.final.pdf", "b.txt"], model.Accounts[0].Attachments.Select(attachment => attachment.Filename));
        foreach (var attachment in model.Accounts[0].Attachments)
        {
            Assert.Equal(attachment.ByteCount, model.Store.LoadAttachment(attachment.Id, model.Key!).Length);
        }
        _ = model.FlushAllHistory();
    });

    private sealed class CatcherFixture
    {
        public CatcherFixture()
        {
            Catcher = new PasteAttachmentCatcher { Attach = Attached };
            Field = new TextBox { Width = 120 };
            Root = new StackPanel { Width = 200, Height = 80, Children = { Field, Catcher } };
        }

        public PasteAttachmentCatcher Catcher { get; }
        public TextBox Field { get; }
        public StackPanel Root { get; }
        public List<IPasteboard> Calls { get; } = [];
        public bool Answer { get; set; } = true;

        private bool Attached(IPasteboard pasteboard)
        {
            Calls.Add(pasteboard);
            return Answer;
        }
    }

    [Fact]
    public void TheCatcherTakesAPlainPasteOfItsWindowAndNothingElse() => AppTest.Run(() =>
    {
        using var vault = new TestVault();
        var f = new CatcherFixture();
        ViewHarness.Run(() => f.Root, vault.Model, host =>
        {
            // Invisible, and no obstacle for the mouse or the keyboard.
            Assert.Equal((0d, 0d), (f.Catcher.ActualWidth, f.Catcher.ActualHeight));
            Assert.False(f.Catcher.IsHitTestVisible);
            Assert.False(f.Catcher.Focusable);

            // A key that is not a paste.
            Assert.False(f.Catcher.Catch(f.Field, isPaste: false));
            Assert.Empty(f.Calls);

            // A paste with something to attach is used up; the pasteboard is the model's.
            Assert.True(f.Catcher.Catch(f.Field, isPaste: true));
            Assert.Same(vault.Model.Pasteboard, Assert.Single(f.Calls));

            // Nothing to attach (text): the key goes on to the focused field.
            f.Answer = false;
            Assert.False(f.Catcher.Catch(f.Field, isPaste: true));
            Assert.Equal(2, f.Calls.Count);
            f.Answer = true;

            // No action: nothing is caught.
            var attach = f.Catcher.Attach;
            f.Catcher.Attach = null;
            Assert.False(f.Catcher.Catch(f.Field, isPaste: true));
            f.Catcher.Attach = attach;

            // A catcher that is not shown catches nothing.
            f.Catcher.Visibility = Visibility.Collapsed;
            host.Drain();
            Assert.False(f.Catcher.Catch(f.Field, isPaste: true));
            f.Catcher.Visibility = Visibility.Visible;
            host.Drain();
            Assert.True(f.Catcher.Catch(f.Field, isPaste: true));
            Assert.Equal(3, f.Calls.Count);

            // A key press that is not a paste, sent the way the keyboard sends it, is left alone.
            var press = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(host.Window)!, 0, Key.F13) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            f.Field.RaiseEvent(press);
            Assert.False(press.Handled);
            Assert.Equal(3, f.Calls.Count);
        });
    });

    [Fact]
    public void TheCatcherLeavesThePasteToASheetAndToAWindowOfItsOwn() => AppTest.Run(() =>
    {
        using var vault = new TestVault();
        var f = new CatcherFixture();
        ViewHarness.Run(() => f.Root, vault.Model, host =>
        {
            // Swift: window.attachedSheet == nil.
            var sheetField = new TextBox { Width = 100 };
            var sheet = SheetHost.Present(host.Window, new StackPanel { Width = 160, Height = 60, Children = { sheetField } });
            host.Drain();
            Assert.NotNull(SheetHost.Current(host.Window));
            Assert.False(f.Catcher.Catch(f.Field, isPaste: true));
            Assert.False(f.Catcher.Catch(sheetField, isPaste: true));
            Assert.Empty(f.Calls);
            sheet.Close();
            host.Drain();
            Assert.Null(SheetHost.Current(host.Window));
            Assert.True(f.Catcher.Catch(f.Field, isPaste: true));
            _ = Assert.Single(f.Calls);

            // Swift: event.window === window. A key press in another window is not this catcher's.
            var other = PlatformTestWindow.Show(new TextBox { Width = 100 });
            try
            {
                host.Drain();
                Assert.False(f.Catcher.Catch(other.Content, isPaste: true));
                _ = Assert.Single(f.Calls);
            }
            finally
            {
                other.Close();
            }
        }, checkQuietRefresh: false);
    });

    [Fact]
    public void TheCatcherStopsListeningWhenItLeavesTheWindow() => AppTest.Run(() =>
    {
        using var vault = new TestVault();
        var f = new CatcherFixture();
        ViewHarness.Run(() => f.Root, vault.Model, host =>
        {
            Assert.True(f.Catcher.Catch(f.Field, isPaste: true));
            f.Root.Children.Remove(f.Catcher);
            host.Drain();
            Assert.False(f.Catcher.Catch(f.Field, isPaste: true));
            _ = Assert.Single(f.Calls);

            // Back in the window it listens again.
            f.Root.Children.Add(f.Catcher);
            host.Drain();
            Assert.True(f.Catcher.Catch(f.Field, isPaste: true));
            Assert.Equal(2, f.Calls.Count);
        }, checkQuietRefresh: false);
    });
}
