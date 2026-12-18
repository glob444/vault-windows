using System.Windows.Controls;
using System.Windows.Data;
using Vault.App.Tests.Support;

namespace Vault.App.Tests.Model;

/// <summary>ModelObject: the change notification every model object, service and clock uses.</summary>
[Collection(WpfCollection.Name)]
public sealed class ModelObjectTests
{
    private sealed class Counter : ModelObject
    {
        private int value;
        private string text = "";
        private int plain;

        public List<int> OldValues { get; } = [];

        public int Value
        {
            get => value;
            set => SetProperty(ref this.value, value, old => OldValues.Add(old));
        }

        public string Text
        {
            get => text;
            set => SetProperty(ref text, value);
        }

        /// <summary>A computed property: nothing ever raises a notification for it by name.</summary>
        public int Doubled => (Value + plain) * 2;

        public void SetPlain(int next)
        {
            plain = next;
            NotifyChanged();
        }
    }

    [Fact]
    public void ManyChangesInOneTurnMakeOneNotificationForEveryProperty() => AppTest.Run(() =>
    {
        var counter = new Counter();
        var events = new List<string>();
        counter.PropertyChanged += (_, e) => events.Add("property:" + e.PropertyName);
        counter.Changed += (_, _) => events.Add("changed");

        counter.Value = 1;
        counter.Text = "a";
        counter.Value = 2;
        Assert.Empty(events);

        AppTest.Drain();
        // One notification with an empty name (WPF: every property), then Changed.
        Assert.Equal(["property:", "changed"], events);

        AppTest.Drain();
        Assert.Equal(2, events.Count);
    });

    [Fact]
    public void AnEqualValueDoesNotNotifyOrRunDidSet() => AppTest.Run(() =>
    {
        var counter = new Counter { Value = 3, Text = "same" };
        AppTest.Drain();
        var changes = 0;
        counter.Changed += (_, _) => changes++;
        counter.OldValues.Clear();

        counter.Value = 3;
        counter.Text = "same";
        AppTest.Drain();

        Assert.Equal(0, changes);
        Assert.Empty(counter.OldValues);
    });

    [Fact]
    public void DidSetRunsAtOnceWithTheOldValue() => AppTest.Run(() =>
    {
        var counter = new Counter();
        counter.Value = 5;
        counter.Value = 7;
        Assert.Equal([0, 5], counter.OldValues);
    });

    [Fact]
    public void ABindingToAComputedPropertyIsRefreshed() => AppTest.Run(() =>
    {
        var counter = new Counter();
        var text = new TextBlock();
        _ = text.SetBinding(TextBlock.TextProperty, new Binding(nameof(Counter.Doubled)) { Source = counter });
        Assert.Equal("0", text.Text);

        counter.Value = 4;
        AppTest.Drain();
        Assert.Equal("8", text.Text);

        // A plain field behind the computed property, announced with NotifyChanged.
        counter.SetPlain(1);
        AppTest.Drain();
        Assert.Equal("10", text.Text);
    });

    [Fact]
    public void ASetterOnAnotherThreadThrows() => AppTest.Run(() =>
    {
        var counter = new Counter();
        var error = Record.Exception(() => Task.Run(() => counter.Value = 1).GetAwaiter().GetResult());
        _ = Assert.IsType<InvalidOperationException>(error);
        Assert.Equal(0, counter.Value);
    });
}
