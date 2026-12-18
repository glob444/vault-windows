using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vault.App.Design;
using Vault.App.Platform;
using Vault.App.Tests.Support;
using Vault.App.Views;
using Vault.Core;
using Xunit;
using static Vault.App.Tests.Views.ConfirmTestSupport;

namespace Vault.App.Tests.Views;

/// <summary>CustomerList, CustomerRow, CustomerDetailsPane and the customer editor with its rows.</summary>
[Collection(WpfCollection.Name)]
public sealed class CustomerLedgerViewTests
{
    private const double ListWidth = 280;
    private const double ListHeight = 520;
    private const double PaneWidth = 560;
    private const double PaneHeight = 1000;

    private static TestVault Vault(params Customer[] customers)
    {
        var vault = new TestVault(new VaultDocument { Accounts = [TestVault.Account("Main")] });
        vault.Model.CustomerLedger = new CustomerLedger { Customers = [.. customers] };
        return vault;
    }

    private static Customer Person(string name, string steam = "", string tags = "", string discord = "") =>
        new() { Name = name, Steam = steam, Tags = tags, Discord = discord, CreatedAt = new DateTimeOffset(2026, 3, 4, 10, 0, 0, TimeSpan.Zero) };

    /// <summary>A small picture as PNG bytes (a teal frame with a darker block), for a screenshot attachment.</summary>
    private static byte[] Png(int width = 160, int height = 90)
    {
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x3A, 0xA8, 0xA0)), null, new Rect(0, 0, width, height));
            context.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x20, 0x40, 0x60)), null, new Rect(width / 4.0, height / 4.0, width / 2.0, height / 2.0));
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    /// <summary>Ada with every kind of detail, an alt that is Grace's main account, a screenshot and a document.</summary>
    private static (TestVault Vault, Customer Ada, Customer Grace) Ledger()
    {
        var grace = Person("Grace Hopper", steam: "76561198000000042", tags: "vip");
        var ada = Person("Ada Lovelace", steam: "76561198000000001", tags: "vip, repeat buyer", discord: "ada#1815") with
        {
            Fields = [new Field { Label = "Telegram", Value = "@ada" }, new Field { Label = "Trade URL", Value = "" }],
            Notes = "Buys keys every Friday. Pays with PayPal, never asks for refunds.",
            Alts = [new AltAccount { Note = "Grace Hopper", Steam = "76561198000000042" }, new AltAccount { Note = "Smurf", Steam = "" }],
        };
        var linkable = Person("Charles Babbage", steam: "STEAM_0:1:21");
        var vault = Vault(ada, grace, linkable);
        Assert.Equal(2, vault.Model.AttachCustomerFiles([new PastedAttachment("Receipt.png", Png()), new PastedAttachment("Invoice March.pdf", [1, 2, 3])], ada.Id));
        vault.Model.SelectedCustomerID = ada.Id;
        return (vault, vault.Model.CustomerFor(ada.Id)!, grace);
    }

    private static CustomerEditor Editor(ViewHost host) => ((CustomerDetailsPane)host.View).Editor ?? throw new InvalidOperationException("No editor.");

    // MARK: CustomerList

    [Fact]
    public void TheListShowsTheLedgerError() => AppTest.Run(() =>
    {
        using var vault = Vault();
        vault.Model.CustomerLedger = null;
        vault.Model.CustomerLedgerError = "Could not open the customer ledger (The data is damaged.). Nothing will be saved over it.";
        ViewHarness.RunInLightAndDark(() => new CustomerList(), vault.Model, host =>
        {
            Assert.True(host.Find<FrameworkElement>("ErrorPanel").IsVisible);
            Assert.Equal(vault.Model.CustomerLedgerError, host.Find<TextBlock>("ErrorText").Text);
            Assert.False(host.Find<Button>("NewCustomerButton").IsEnabled);
            host.SavePng(Pictures, "customers-list-error");
        }, width: ListWidth, height: ListHeight);
    });

    [Fact]
    public void AnEmptyLedgerOffersTheFirstCustomer() => AppTest.Run(() =>
    {
        using var vault = Vault();
        ViewHarness.RunInLightAndDark(() => new CustomerList(), vault.Model, host =>
        {
            Assert.Equal("No customers yet", host.Find<TextBlock>("EmptyText").Text);
            Assert.Equal("0", host.Find<TextBlock>("CountLabel").Text);
            host.SavePng(Pictures, "customers-list-empty");
            host.Click("EmptyNewCustomerButton");
            Assert.Equal(1, vault.Model.CustomerCount);
            Assert.NotNull(vault.Model.SelectedCustomer);
            Assert.False(host.Find<FrameworkElement>("EmptyPanel").IsVisible);
            Assert.Single(host.All<CustomerRow>());
            vault.Model.DeleteCustomer(vault.Model.SelectedCustomerID!.Value);
            host.Drain();
        }, width: ListWidth, height: ListHeight);
    });

    [Fact]
    public void ThePlusButtonAddsACustomer() => AppTest.Run(() =>
    {
        using var vault = Vault(Person("Ada"));
        ViewHarness.Run(() => new CustomerList(), vault.Model, host =>
        {
            vault.Model.CustomerSearchText = "nobody";
            host.Drain();
            host.Click("NewCustomerButton");
            Assert.Equal(2, vault.Model.CustomerCount);
            Assert.Equal("", vault.Model.CustomerSearchText);
            Assert.Equal("", vault.Model.SelectedCustomer!.Name);
        }, width: ListWidth, height: ListHeight);
    });

    [Fact]
    public void OneCustomerIsListed() => AppTest.Run(() =>
    {
        using var vault = Vault(Person("Ada Lovelace", tags: "vip, repeat buyer"));
        ViewHarness.RunInLightAndDark(() => new CustomerList(), vault.Model, host =>
        {
            var row = Assert.Single(host.All<CustomerRow>());
            Assert.Contains("Ada Lovelace", Texts(row));
            Assert.Contains("vip · repeat buyer", Texts(row));
            Assert.Equal("1", host.Find<TextBlock>("CountLabel").Text);
            host.SavePng(Pictures, "customers-list-one");
        }, width: ListWidth, height: ListHeight);
    });

    [Fact]
    public void ManyCustomersAreSortedAndTheSelectionShows() => AppTest.Run(() =>
    {
        var (vault, ada, _) = Ledger();
        using (vault)
        {
            var extra = new[]
            {
                Person("", discord: "nameless#0001"),
                Person("Zed with an extraordinarily long customer name that cannot fit in the list column", steam: "76561198000000099"),
                Person("Bob", discord: "  bob#2  "),
                Person("Carol"),
            };
            vault.Model.CustomerLedger = vault.Model.CustomerLedger! with { Customers = vault.Model.CustomerLedger.Customers.AddRange(extra) };
            ViewHarness.RunInLightAndDark(() => new CustomerList(), vault.Model, host =>
            {
                var rows = host.All<CustomerRow>();
                Assert.Equal(7, rows.Count);
                Assert.Equal("Ada Lovelace", rows[0].Customer!.DisplayName);
                Assert.True(rows[0].IsSelected);
                Assert.Equal("bob#2", rows.Single(r => r.Customer!.Name == "Bob").Subtitle);
                Assert.Equal("No details yet", rows.Single(r => r.Customer!.Name == "Carol").Subtitle);
                Assert.Equal("Unnamed customer", rows.Single(r => r.Customer!.Name.Length == 0).Customer!.DisplayName);
                Assert.Equal("2 screenshots or files", rows[0].FilesHelp);
                host.SavePng(Pictures, "customers-list-many");

                var carol = rows.Single(r => r.Customer!.Name == "Carol");
                host.Click(FindIn<Button>(carol, "RowButton"));
                Assert.Equal(carol.Customer!.Id, vault.Model.SelectedCustomerID);
                vault.Model.SelectedCustomerID = ada.Id;
                host.Drain();
            }, width: ListWidth, height: ListHeight);
        }
    });

    [Fact]
    public void SearchingFiltersAndSaysWhenNothingMatches() => AppTest.Run(() =>
    {
        using var vault = Vault(Person("Ada Lovelace", steam: "76561198000000001"), Person("Grace Hopper"));
        ViewHarness.RunInLightAndDark(() => new CustomerList(), vault.Model, host =>
        {
            host.Type("SearchField", "grace");
            Assert.Equal("grace", vault.Model.CustomerSearchText);
            Assert.Equal("Grace Hopper", Assert.Single(host.All<CustomerRow>()).Customer!.Name);
            Assert.Equal("1", host.Find<TextBlock>("CountLabel").Text);
            host.Type("SearchField", "zzz");
            Assert.Equal("Nothing matches", host.Find<TextBlock>("EmptyText").Text);
            Assert.False(host.Find<FrameworkElement>("EmptyNewCustomerButton").IsVisible);
            host.SavePng(Pictures, "customers-list-no-match");
            host.Type("SearchField", "");
        }, width: ListWidth, height: ListHeight);
    });

    // MARK: CustomerDetailsPane

    [Fact]
    public void WithoutASelectionThePaneSaysWhatToDo() => AppTest.Run(() =>
    {
        using var vault = Vault();
        ViewHarness.RunInLightAndDark(() => new CustomerDetailsPane(), vault.Model, host =>
        {
            Assert.Equal("Add your first customer with +", host.Find<TextBlock>("EmptyText").Text);
            Assert.Null(((CustomerDetailsPane)host.View).Editor);
            host.SavePng(Pictures, "customers-pane-first");
        }, width: PaneWidth, height: 500);

        using var other = Vault(Person("Ada"));
        ViewHarness.Run(() => new CustomerDetailsPane(), other.Model, host =>
            Assert.Equal("Pick a customer", host.Find<TextBlock>("EmptyText").Text), width: PaneWidth, height: 500);
    });

    [Fact]
    public void TheEditorShowsEveryDetail() => AppTest.Run(() =>
    {
        var (vault, ada, grace) = Ledger();
        using (vault)
        {
            ViewHarness.RunInLightAndDark(() => new CustomerDetailsPane(), vault.Model, host =>
            {
                var editor = Editor(host);
                Assert.Equal("Ada Lovelace", host.Find<TextBox>("NameField").Text);
                Assert.StartsWith("Added " + AccountDateText.Abbreviated(ada.CreatedAt) + " · edited ", host.Find<TextBlock>("DatesLabel").Text);
                Assert.Equal("76561198000000001", host.Find<TextBox>("SteamField").Text);
                Assert.Equal(["STEAM_0:1:19867136", "[U:1:39734273]"], editor.SteamFormats.Values);
                Assert.True(host.Find<FrameworkElement>("OpenSteamButton").IsVisible);
                Assert.Equal(2, host.All<CustomerFieldRow>().Count);
                Assert.Equal(2, host.All<CustomerAltRow>().Count);
                Assert.True(host.All<CustomerAltRow>()[0].IsFirst);
                Assert.Equal(grace.Id, Assert.Single(editor.Linked.Values).Id);
                Assert.True(host.Find<FrameworkElement>("LinkCustomerMenu").IsVisible);
                Assert.False(host.Find<FrameworkElement>("NotesPlaceholder").IsVisible);
                var files = host.All<CustomerAttachmentRow>();
                Assert.Equal(2, files.Count);
                Assert.True(files[0].IsImage);
                Assert.NotNull(files[0].Picture);
                Assert.False(files[1].IsImage);
                Assert.Equal("3 bytes", files[1].SizeText);
                Assert.Equal("Remove Invoice March.pdf", files[1].RemoveHelp);
                host.SavePng(Pictures, "customers-editor-full");
            }, width: PaneWidth, height: PaneHeight + 400);
        }
    });

    [Fact]
    public void ANewCustomerStartsEmptyWithTheCursorInTheName() => AppTest.Run(() =>
    {
        using var vault = Vault(Person(""));
        vault.Model.SelectedCustomerID = vault.Model.Customers[0].Id;
        ViewHarness.RunInLightAndDark(() => new CustomerDetailsPane(), vault.Model, host =>
        {
            Assert.Same(host.Find<TextBox>("NameField"), FocusManager.GetFocusedElement(host.Window));
            Assert.True(host.Find<FrameworkElement>("NotesPlaceholder").IsVisible);
            Assert.False(host.Find<FrameworkElement>("AltsCard").IsVisible);
            Assert.False(host.Find<FrameworkElement>("LinkedPanel").IsVisible);
            Assert.False(host.Find<FrameworkElement>("SteamFormatsList").IsVisible);
            Assert.False(host.Find<FrameworkElement>("CopySteamButton").IsVisible);
            host.SavePng(Pictures, "customers-editor-new");
        }, width: PaneWidth, height: PaneHeight);
    });

    [Fact]
    public void LongTextStaysInsideTheEditor() => AppTest.Run(() =>
    {
        var long1 = Person("Maximilian Alexander Konstantin von Habsburg-Lothringen the Third of Many", steam: "https://steamcommunity.com/profiles/76561198000000001/",
            tags: "vip, repeat buyer, wholesale, slow payer, prefers evenings, speaks German", discord: "a_really_long_discord_username_that_goes_on") with
        {
            Fields = [new Field { Label = "A detail label that is far too long for its column", Value = "A value that is also much longer than the space it is given in the row" }],
        };
        using var vault = Vault(long1);
        vault.Model.SelectedCustomerID = long1.Id;
        ViewHarness.RunInLightAndDark(() => new CustomerDetailsPane(), vault.Model, host =>
        {
            Assert.Equal(["76561198000000001", "STEAM_0:1:19867136", "[U:1:39734273]"], Editor(host).SteamFormats.Values);
            host.SavePng(Pictures, "customers-editor-long");
        }, width: PaneWidth, height: PaneHeight);
    });

    [Fact]
    public void TypingEditsTheStoredCustomer() => AppTest.Run(() =>
    {
        var (vault, ada, _) = Ledger();
        using (vault)
        {
            ViewHarness.Run(() => new CustomerDetailsPane(), vault.Model, host =>
            {
                host.Type("NameField", "Ada King");
                host.Type("SteamField", "STEAM_0:1:21");
                host.Type("DiscordField", "ada");
                host.Type("TagsField", "vip");
                host.Type("NotesField", "Line one\nLine two");
                FindIn<TextBox>(host.All<CustomerFieldRow>()[1], "ValueField").Text = "https://steamcommunity.com/tradeoffer/new/";
                host.Drain();
                var alt = host.All<CustomerAltRow>()[1];
                FindIn<TextBox>(alt, "NoteField").Text = "Second smurf";
                FindIn<TextBox>(alt, "SteamField").Text = "76561198000000077";
                host.Drain();
                var files = host.All<CustomerAttachmentRow>();
                FindIn<TextBox>(files[0], "CaptionField").Text = "Payment screenshot";
                host.Drain();

                var stored = vault.Model.CustomerFor(ada.Id)!;
                Assert.Equal("Ada King", stored.Name);
                Assert.Equal("STEAM_0:1:21", stored.Steam);
                Assert.Equal("ada", stored.Discord);
                Assert.Equal("vip", stored.Tags);
                Assert.Equal("Line one\nLine two", stored.Notes);
                Assert.Equal("https://steamcommunity.com/tradeoffer/new/", stored.Fields[1].Value);
                Assert.Equal("@ada", stored.Fields[0].Value);
                Assert.Equal(("Second smurf", "76561198000000077"), (stored.Alts[1].Note, stored.Alts[1].Steam));
                Assert.Equal("Payment screenshot", stored.Attachments[0].Label);
                Assert.Equal(["76561197960265771", "[U:1:43]"], Editor(host).SteamFormats.Values);
                // Writing the same editor again keeps the editor (and the caret) in place.
                Assert.Same(Editor(host), ((CustomerDetailsPane)host.View).Editor);
            }, width: PaneWidth, height: PaneHeight + 400);
        }
    });

    [Fact]
    public void TheCopyAndOpenButtonsUseTheShownValues() => AppTest.Run(() =>
    {
        var (vault, _, _) = Ledger();
        using (vault)
        using (var launcher = new LaunchRecorder())
        {
            ViewHarness.Run(() => new CustomerDetailsPane(), vault.Model, host =>
            {
                host.Click("CopySteamButton");
                Assert.Equal("76561198000000001", vault.Pasteboard.ReadString());
                host.Click("CopyDiscordButton");
                Assert.Equal("ada#1815", vault.Pasteboard.ReadString());
                var format = host.All<Button>().First(b => ButtonText(b) == "[U:1:39734273]");
                Assert.Equal("Copy [U:1:39734273]", Ui.GetHelp(format));
                host.Click(format);
                Assert.Equal("[U:1:39734273]", vault.Pasteboard.ReadString());
                // The "_" shows as typed: it is not taken for an access key.
                var steam2 = host.All<Button>().First(b => ButtonText(b) == "STEAM_0:1:19867136");
                Assert.Equal("STEAM_0:1:19867136", Assert.IsType<TextBlock>(steam2.Content).Text);
                host.Click(steam2);
                Assert.Equal("STEAM_0:1:19867136", vault.Pasteboard.ReadString());
                host.Click(FindIn<Button>(host.All<CustomerFieldRow>()[0], "CopyButton"));
                Assert.Equal("@ada", vault.Pasteboard.ReadString());
                Assert.False(FindIn<Button>(host.All<CustomerFieldRow>()[1], "CopyButton").IsVisible);
                host.Click(FindIn<Button>(host.All<CustomerAltRow>()[0], "CopyButton"));
                Assert.Equal("76561198000000042", vault.Pasteboard.ReadString());
                Assert.False(FindIn<Button>(host.All<CustomerAltRow>()[1], "OpenButton").IsVisible);

                host.Click("OpenSteamButton");
                host.Click(FindIn<Button>(host.All<CustomerAltRow>()[0], "OpenButton"));
                WaitFor(() => { lock (launcher.Opened) return launcher.Opened.Count == 2; }, "both profiles to open");
                lock (launcher.Opened)
                {
                    Assert.Contains("https://steamcommunity.com/profiles/76561198000000001", launcher.Opened[0], StringComparison.Ordinal);
                    Assert.Contains("https://steamcommunity.com/profiles/76561198000000042", launcher.Opened[1], StringComparison.Ordinal);
                }
            }, width: PaneWidth, height: PaneHeight + 400);
        }
    });

    [Fact]
    public void DetailsAndAltsAreAddedRemovedAndLinked() => AppTest.Run(() =>
    {
        var (vault, ada, grace) = Ledger();
        using (vault)
        {
            ViewHarness.Run(() => new CustomerDetailsPane(), vault.Model, host =>
            {
                // Add detail: a menu of the presets.
                var addDetail = host.Find<MenuButton>("AddDetailMenu");
                host.Click(addDetail);
                var presets = addDetail.Menu!;
                Assert.True(presets.IsOpen);
                Assert.Equal(Customer.DetailPresets, presets.Items.Cast<string>());
                var wallet = (MenuItem)presets.ItemContainerGenerator.ContainerFromIndex(2);
                wallet.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                presets.IsOpen = false;
                host.Drain();
                Assert.Equal(["Telegram", "Trade URL", "Wallet address"], vault.Model.CustomerFor(ada.Id)!.Fields.Select(f => f.Label));
                var removeTelegram = FindIn<Button>(host.All<CustomerFieldRow>()[0], "RemoveButton");
                Assert.Equal("Remove Telegram", Ui.GetHelp(removeTelegram));
                host.Click(removeTelegram);
                Assert.Equal(["Trade URL", "Wallet address"], vault.Model.CustomerFor(ada.Id)!.Fields.Select(f => f.Label));

                // Add alt puts the cursor in the new alt's Steam field.
                host.Click("AddAltButton");
                var alts = vault.Model.CustomerFor(ada.Id)!.Alts;
                Assert.Equal(3, alts.Count);
                var newRow = host.All<CustomerAltRow>().Single(row => row.Alt!.Id == alts[2].Id);
                Assert.Same(FindIn<TextBox>(newRow, "SteamField"), FocusManager.GetFocusedElement(host.Window));
                host.Click(FindIn<Button>(newRow, "RemoveButton"));
                Assert.Equal(2, vault.Model.CustomerFor(ada.Id)!.Alts.Count);

                // Link a customer: Charles has a Steam ID and is not linked yet.
                var link = host.Find<MenuButton>("LinkCustomerMenu");
                Assert.Equal("Add another customer's Steam account as this one's alt", Ui.GetHelp(link));
                host.Click(link);
                var others = link.Menu!;
                var charles = (MenuItem)others.ItemContainerGenerator.ContainerFromIndex(0);
                Assert.Equal("Charles Babbage", ((Customer)charles.DataContext).DisplayName);
                charles.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                others.IsOpen = false;
                host.Drain();
                Assert.Equal(("Charles Babbage", "STEAM_0:1:21"), (vault.Model.CustomerFor(ada.Id)!.Alts[2].Note, vault.Model.CustomerFor(ada.Id)!.Alts[2].Steam));
                Assert.False(host.Find<FrameworkElement>("LinkCustomerMenu").IsVisible);
                Assert.Equal(2, Editor(host).Linked.Count);

                // A linked customer opens.
                var linkedButton = host.All<Button>().First(b => Ui.GetHelp(b) == "Open Grace Hopper: you saved a Steam account they share");
                host.Click(linkedButton);
                Assert.Equal(grace.Id, vault.Model.SelectedCustomerID);
                Assert.Equal(grace.Id, Editor(host).CustomerID);
            }, width: PaneWidth, height: PaneHeight + 400);
        }
    });

    [Fact]
    public void DeletingACustomerAsksFirst() => AppTest.Run(() =>
    {
        var (vault, ada, _) = Ledger();
        using (vault)
        {
            ViewHarness.Run(() => new CustomerDetailsPane(), vault.Model, host =>
            {
                host.Click("DeleteButton");
                var alert = Alert(host.Window);
                Assert.Equal("Delete Ada Lovelace?", alert.Title);
                Assert.Equal("Their details, context and 2 screenshots or files are removed for good.", alert.Message);
                Assert.Equal(["Delete customer", "Cancel"], alert.Buttons);
                ViewHarness.SavePng(SheetPicture(host.Window), Pictures, "customers-delete-alert");
                PressAlert(host.Window, "Cancel");
                Assert.NotNull(vault.Model.CustomerFor(ada.Id));

                host.Click("DeleteButton");
                PressAlert(host.Window, "Delete customer");
                Assert.Null(vault.Model.CustomerFor(ada.Id));
                Assert.NotEqual(ada.Id, vault.Model.SelectedCustomerID);
            }, width: PaneWidth, height: PaneHeight + 400);
        }
    });

    [Fact]
    public void RemovingAFileAsksAndRemovesThatFile() => AppTest.Run(() =>
    {
        var (vault, ada, _) = Ledger();
        using (vault)
        {
            ViewHarness.Run(() => new CustomerDetailsPane(), vault.Model, host =>
            {
                var invoice = host.All<CustomerAttachmentRow>()[1];
                host.Click(FindIn<Button>(invoice, "RemoveButton"));
                var alert = Alert(host.Window);
                Assert.Equal("Remove Invoice March?", alert.Title);
                Assert.Equal("The file is deleted for good. Use Save… first to keep a copy.", alert.Message);
                Assert.Equal(["Remove", "Cancel"], alert.Buttons);
                PressAlert(host.Window, "Remove");
                var left = Assert.Single(vault.Model.CustomerFor(ada.Id)!.Attachments);
                Assert.Equal("Receipt.png", left.Filename);
            }, width: PaneWidth, height: PaneHeight + 400);
        }
    });

    [Fact]
    public void APastedPictureIsAttachedToThisCustomer() => AppTest.Run(() =>
    {
        var (vault, ada, grace) = Ledger();
        using (vault)
        {
            ViewHarness.Run(() => new CustomerDetailsPane(), vault.Model, host =>
            {
                vault.Pasteboard.SetData(Png(40, 40), PasteboardImageFormat.Png);
                Assert.True(Editor(host).PasteAction(vault.Pasteboard));
                host.Drain();
                Assert.Equal(3, vault.Model.CustomerFor(ada.Id)!.Attachments.Count);
                Assert.Empty(vault.Model.CustomerFor(grace.Id)!.Attachments);
                Assert.Equal(3, host.All<CustomerAttachmentRow>().Count);
            }, width: PaneWidth, height: PaneHeight + 400);
        }
    });

    // MARK: Helpers

    [Theory]
    [InlineData(0, "Zero KB")]
    [InlineData(1, "1 byte")]
    [InlineData(999, "999 bytes")]
    [InlineData(1000, "1 KB")]
    [InlineData(12_345, "12 KB")]
    [InlineData(1_000_000, "1 MB")]
    [InlineData(1_234_567, "1.2 MB")]
    [InlineData(2_500_000_000, "2.5 GB")]
    public void FileSizesReadAsFinderShowsThem(long bytes, string expected) => Assert.Equal(expected, FileSizeText.Format(bytes));

    [Theory]
    [InlineData("shot.PNG", true)]
    [InlineData("photo.heic", true)]
    [InlineData("scan.tiff", true)]
    [InlineData("notes.pdf", false)]
    [InlineData("png", false)]
    [InlineData("archive.png.zip", false)]
    public void PicturesAreKnownByTheirExtension(string name, bool image) => Assert.Equal(image, CustomerEditor.IsImage(name));

    [Fact]
    public void SteamFormatsLeaveOutTheTypedForm()
    {
        Assert.Equal(["76561197960265729", "[U:1:1]"], CustomerEditor.FormatTexts(" steam_0:1:0 "));
        Assert.Equal(["STEAM_0:1:19867136", "[U:1:39734273]"], CustomerEditor.FormatTexts("76561198000000001"));
        Assert.Empty(CustomerEditor.FormatTexts("not an id"));
        Assert.Empty(CustomerEditor.FormatTexts(""));
    }
}
