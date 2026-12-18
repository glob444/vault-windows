using System.Windows;
using System.Windows.Controls;
using Vault.App.Tests.Support;
using Vault.Core;

namespace Vault.App.Tests.Views;

/// <summary>AppView: parameters, state, refresh, onChange, onAppear, tasks.</summary>
[Collection(WpfCollection.Name)]
public sealed class AppViewTests
{
    private static ProbeStore Store(int items = 2) => new()
    {
        Items = Enumerable.Range(1, items).Select(id => new ProbeItem(id, "item " + id)).ToValueList(),
    };

    [Fact]
    public void OnAppearSeesParametersAndListsAndOnDisappearFollowsTheWindow() => AppTest.Run(() =>
    {
        var view = new ProbeView { Store = Store(), Prefix = "> " };
        ViewHarness.Run(() => view, null, host =>
        {
            Assert.Equal(["appear with 2 rows"], view.Lifetime);
            Assert.Equal("> 2 items, title ''", host.Find<TextBlock>("SummaryText").Text);
            Assert.Same(view, ((FrameworkElement)view.Content).DataContext);
        });
        Assert.Equal(["appear with 2 rows", "disappear"], view.Lifetime);
    });

    [Fact]
    public void ManyChangesInOneTurnMakeOneRefresh() => AppTest.Run(() =>
    {
        var store = Store();
        var view = new ProbeView { Store = store };
        ViewHarness.Run(() => view, null, host =>
        {
            var before = view.Refreshes;
            view.Draft = "a";
            view.Draft = "ab";
            view.Prefix = "p";
            Assert.Equal(before, view.Refreshes);

            host.Drain();
            Assert.Equal(before + 1, view.Refreshes);
            Assert.Equal("p2 items, title ''ab", host.Find<TextBlock>("SummaryText").Text);

            // An equal value is no change.
            view.Draft = "ab";
            view.Prefix = "p";
            host.Drain();
            Assert.Equal(before + 1, view.Refreshes);
        });
    });

    [Fact]
    public void OnChangeGetsTheOldAndTheNewValueAndInitialRunsOnce() => AppTest.Run(() =>
    {
        var store = Store();
        var view = new ProbeView { Store = store };
        ViewHarness.Run(() => view, null, host =>
        {
            // initial: true runs when the view appears, with the same value twice; without it nothing runs.
            Assert.Equal([("", "")], view.DraftChanges);
            Assert.Empty(view.TitleChanges);

            view.Draft = "a";
            store.Title = "t";
            host.Drain();
            Assert.Equal([("", ""), ("", "a")], view.DraftChanges);
            Assert.Equal([("", "t")], view.TitleChanges);

            // A refresh that changes neither value runs neither action.
            store.Items = store.Items.Add(new ProbeItem(9, "nine"));
            host.Drain();
            Assert.Equal(2, view.DraftChanges.Count);
            _ = Assert.Single(view.TitleChanges);

            store.Title = "u";
            host.Drain();
            Assert.Equal([("", "t"), ("t", "u")], view.TitleChanges);
        });
    });

    [Fact]
    public void ObserveFollowsTheObjectTheParameterNames() => AppTest.Run(() =>
    {
        var first = Store(1);
        var second = Store(3);
        var view = new ProbeView { Store = first };
        ViewHarness.Run(() => view, null, host =>
        {
            var text = host.Find<TextBlock>("SummaryText");
            view.Store = second;
            host.Drain();
            Assert.Equal("3 items, title ''", text.Text);
            Assert.Equal(3, view.Rows.Count);

            var before = view.Refreshes;
            first.Title = "the view no longer shows this one";
            host.Drain();
            Assert.Equal(before, view.Refreshes);

            second.Title = "shown";
            host.Drain();
            Assert.Equal(before + 1, view.Refreshes);
            Assert.Equal("3 items, title 'shown'", text.Text);

            view.Store = null;
            host.Drain();
            Assert.Equal("no store", text.Text);
            Assert.Empty(view.Rows);
        });
    });

    [Fact]
    public void AViewThatLeftTheScreenIsNotRefreshed() => AppTest.Run(() =>
    {
        var store = Store();
        var view = new ProbeView { Store = store };
        ViewHarness.Run(() => view, null);
        var after = view.Refreshes;
        store.Title = "later";
        view.Draft = "later";
        AppTest.Drain();
        Assert.Equal(after, view.Refreshes);
    });

    [Fact]
    public void ATaskStartedByTheViewIsCancelledWhenTheViewDisappears() => AppTest.Run(() =>
    {
        var view = new ProbeView { Store = Store() };
        VaultTask? task = null;
        var started = false;
        ViewHarness.Run(() => view, null, host =>
        {
            task = view.Start(async cancellation =>
            {
                started = true;
                await Task.Delay(Timeout.Infinite, cancellation);
            });
            host.Drain();
            Assert.True(started);
            Assert.False(task.IsCancelled);
        });
        Assert.NotNull(task);
        Assert.True(task.IsCancelled);
        AppTest.Drain();
        Assert.True(task.IsCompleted);
    });

    [Fact]
    public void AViewWithoutItsModelWaitsInsteadOfFailing() => AppTest.Run(() =>
    {
        var view = new ModelProbeView();
        // No model in scope: the harness would report every binding that was evaluated and failed.
        ViewHarness.Run(() => view, null, host =>
        {
            Assert.Null(((FrameworkElement)view.Content).DataContext);
            Assert.Equal("", host.Find<TextBlock>("ShownText").Text);
            var error = Assert.Throws<InvalidOperationException>(() => view.Model);
            Assert.Contains("VaultScope.Set", error.Message);
            Assert.Equal(0, view.Refreshes);
        });
    });
}
