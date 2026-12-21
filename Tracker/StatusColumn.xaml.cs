using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AIWorkTracker;

public partial class StatusColumn : UserControl
{
    public string Status { get; }

    readonly MainWindow owner;
    public StatusColumn(MainWindow owner, string status)
    {
        InitializeComponent();
        this.owner = owner;
        Status = status;
        var (name, color) = Card.StyleFor(status);
        Label.Text = name;
        AcceptAll.Click += (_, _) => owner.AcceptAll(Items.Children.OfType<Card>().Select(c => c.Item).ToArray());
        Dot.Fill = Label.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        Hint.Text = status switch
        {
            State.Done => "No items awaiting acceptance",
            State.Running => "No work in flight",
            State.Accepted => "No accepted items",
            _ => "No archived items"
        };
    }

    internal void Update(IEnumerable<WorkItem> items)
    {
        var next = items.ToArray();
        if (!Items.Children.OfType<Card>().Select(c => (c.Item.Id, c.Item.Revision))
            .SequenceEqual(next.Select(i => (i.Id, i.Revision))))
        {
            Items.Children.Clear();
            foreach (var item in next)
                Items.Children.Add(new Card(owner, item, owner.Expanded.Contains(item.Id)));
        }
        AcceptAll.Visibility = Status == State.Done && next.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Count.Text = next.Length.ToString();
        Empty.Visibility = next.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
