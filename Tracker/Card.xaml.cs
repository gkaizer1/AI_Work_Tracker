using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace AIWorkTracker;

public partial class Card : UserControl
{
    readonly MainWindow owner;
    public WorkItem Item { get; }
    bool expanded;
    internal bool NeedsAttention => Item.Status is State.Input or State.Done;
    public static (string Name, string Color) StyleFor(string status) => status switch
    {
        State.Input => ("Needs you", "#FFB594"),
        State.Blocked => ("Blocked", "#FF919E"),
        State.Done => ("Done", "#FFD17A"),
        State.Running => ("In flight", "#8EBCFF"),
        State.Accepted => ("Completed", "#79E6C5"),
        _ => ("Archived", "#C3CBDA")
    };

    public Card(MainWindow owner, WorkItem item, bool showDetails)
    {
        InitializeComponent();
        this.owner = owner;
        DataContext = Item = item;
        ProjectLabel.Text = string.IsNullOrWhiteSpace(item.Project) ? "Unassigned" : item.Project;
        var tint = (Color)ColorConverter.ConvertFromString(StyleFor(item.Status).Color);
        Action.Foreground = new SolidColorBrush(tint);
        if (NeedsAttention)
        {
            var border = new SolidColorBrush(tint);
            Frame.BorderBrush = border;
            if (SystemParameters.ClientAreaAnimation)
                border.BeginAnimation(Brush.OpacityProperty, new DoubleAnimation(0.22, 1, TimeSpan.FromSeconds(1.8))
                {
                    AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                });
        }
        SummaryArea.ToolTip = WorkItem.ValidLink(item.Link) ? $"Open {item.Link}" : "Show or hide details";
        Proof.Visibility = VisibleIf(item.Evidence.Length > 0);
        Feedback.Visibility = VisibleIf(item.Feedback.Length > 0);
        ReviewButton.Visibility = VisibleIf(item.Status == State.Running);
        Times.Text = $"Started {item.Created.LocalDateTime:g}  ·  Revision {item.Revision}";
        Age.ToolTip = item.Status == State.Done
            ? $"Done {(item.DoneAt ?? item.Updated).LocalDateTime:G}"
            : $"Last update {item.Updated.LocalDateTime:G}";
        Countdown.Visibility = VisibleIf(item.Status == State.Done);
        if (item.Status == State.Done) Loaded += (_, _) => StartCountdown(DateTimeOffset.UtcNow);
        UpdateAge(DateTimeOffset.UtcNow);
        LinkButton.Visibility = VisibleIf(WorkItem.ValidLink(item.Link));
        if (item.Link.StartsWith("codex://")) LinkButton.Content = "ChatGPT ↗";
        if (item.Link.StartsWith("claude://")) LinkButton.Content = "Claude ↗";
        AcceptButton.Visibility = VisibleIf(item.Status == State.Done);
        ArchiveButton.Visibility = VisibleIf(item.Status != State.Archived);
        ChangeButton.Content = item.Status switch
        {
            State.Done => "Request changes", State.Input => "Respond",
            State.Blocked => "Unblock", State.Running => "Add note", _ => "Reopen"
        };
        PopulateSubitems();
        SetExpanded(showDetails);
    }

    internal void AnimateEntry()
    {
        var slide = new TranslateTransform();
        RenderTransform = slide;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-12, 0, TimeSpan.FromMilliseconds(360))
            { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(280))
            { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
    }

    void PopulateSubitems()
    {
        var editable = State.Active(Item.Status);
        Progress.Visibility = VisibleIf(Item.Subitems.Length > 0);
        Progress.Content = $"{Item.Subitems.Count(s => s.Done)}/{Item.Subitems.Length} subitems done";
        NewSubitem.Visibility = VisibleIf(editable);
        SubitemTitle.TextChanged += (_, _) =>
        {
            EntryHint.Visibility = VisibleIf(SubitemTitle.Text.Length == 0);
            if (SubitemTitle.Text.Length == 0) owner.SubitemDrafts.Remove(Item.Id);
            else owner.SubitemDrafts[Item.Id] = SubitemTitle.Text;
        };
        SubitemTitle.Text = owner.SubitemDrafts.GetValueOrDefault(Item.Id, "");
        foreach (var entry in Item.Subitems)
        {
            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            var remove = new Button { Content = "×", ToolTip = "Remove subitem", Visibility = VisibleIf(editable),
                Padding = new Thickness(6, 2, 6, 2), FontSize = 15 };
            remove.Click += (_, _) => owner.EditSubitem(Item, "remove", subitemId: entry.Id);
            DockPanel.SetDock(remove, Dock.Right);
            row.Children.Add(remove);
            var toggle = new CheckBox
            {
                IsChecked = entry.Done, IsEnabled = editable, VerticalAlignment = VerticalAlignment.Center,
                Content = new TextBlock { Text = entry.Title, Foreground = entry.Done ? (Brush)FindResource("Muted") : Brushes.White,
                    TextDecorations = entry.Done ? TextDecorations.Strikethrough : null }
            };
            toggle.Click += (_, _) =>
            {
                toggle.IsChecked = entry.Done;
                owner.EditSubitem(Item, entry.Done ? "reopen" : "complete", subitemId: entry.Id);
            };
            row.Children.Add(toggle);
            Checklist.Children.Add(row);
        }
    }

    void AddEntry(object sender, RoutedEventArgs e) => owner.EditSubitem(Item, "add", SubitemTitle.Text);

    void EntryKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter) return;
        e.Handled = true;
        AddEntry(sender, e);
    }

    static Visibility VisibleIf(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    internal AnimationClock? StartCountdown(DateTimeOffset now)
    {
        var remaining = Item.Remaining(now);
        if (!SystemParameters.ClientAreaAnimation || remaining == TimeSpan.Zero) return null;
        // Use one linear animation for the remaining time, independent of the board's polling interval.
        var clock = new DoubleAnimation(remaining / WorkItem.DoneLifetime, 0, remaining).CreateClock();
        TimeLeft.ApplyAnimationClock(ScaleTransform.ScaleXProperty, clock);
        return clock;
    }

    internal void UpdateAge(DateTimeOffset now)
    {
        bool done = Item.Status == State.Done;
        if (done)
        {
            var remaining = Item.Remaining(now);
            if (!TimeLeft.HasAnimatedProperties) TimeLeft.ScaleX = remaining / WorkItem.DoneLifetime;
            Countdown.ToolTip = $"Moves to Completed in {Math.Ceiling(remaining.TotalSeconds)}s";
        }
        var timestamp = done ? Item.DoneAt ?? Item.Updated : Item.Updated;
        var elapsed = now - timestamp;
        var ago = elapsed.TotalMinutes < 1 ? "Just now" : elapsed.TotalHours < 1 ? $"{elapsed.Minutes}m ago"
            : elapsed.TotalDays < 1 ? $"{elapsed.Hours}h ago" : $"{elapsed.Days}d ago";
        Age.Text = done ? $"Took {Duration(timestamp - Item.Created)}  ·  {ago}" : ago;
    }

    internal static string Duration(TimeSpan span) => span.TotalSeconds switch
    {
        < 1 => "<1s",
        < 60 => $"{span.Seconds}s",
        < 3600 => $"{span.Minutes}m {span.Seconds}s",
        < 86400 => $"{span.Hours}h {span.Minutes}m",
        _ => $"{span.Days}d {span.Hours}h"
    };

    internal void ApplyDensity() => SetExpanded(expanded);

    void SetExpanded(bool value)
    {
        expanded = value;
        Expand.Content = expanded ? "\uE70E" : "\uE70D";
        var small = owner.Dense && !expanded;
        Frame.Padding = small ? new Thickness(9, 5, 9, 7) : new Thickness(13, 10, 10, 10);
        Summary.Visibility = VisibleIf(!small && Item.Summary.Length > 0);
        Action.Visibility = VisibleIf(!small && Item.NextAction.Length > 0);
        Summary.MaxHeight = expanded ? double.PositiveInfinity : 36;
        Details.Visibility = VisibleIf(expanded);
        ChangeButton.Visibility = VisibleIf(expanded || Item.Status != State.Running);
        Actions.Visibility = VisibleIf(!small && (expanded || Item.Status != State.Running || Item.Link.Length > 0));
    }

    void OpenCard(object sender, RoutedEventArgs e)
    {
        if (WorkItem.ValidLink(Item.Link)) OpenLink(sender, e);
        else ToggleDetails(sender, e);
    }

    void ToggleDetails(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        SetExpanded(!expanded);
        if (expanded) owner.Expanded.Add(Item.Id);
        else owner.Expanded.Remove(Item.Id);
    }

    void Copy(object sender, RoutedEventArgs e) => owner.TryAction(() =>
    {
        Clipboard.SetText(Item.Id);
        CopyButton.Content = "Copied";
    });

    void OpenLink(object sender, RoutedEventArgs e) => owner.OpenLink(Item.Link);

    void Accept(object sender, RoutedEventArgs e) => owner.Decide(Item, State.Accepted);
    void Review(object sender, RoutedEventArgs e) => owner.Decide(Item, State.Done);
    void Archive(object sender, RoutedEventArgs e) => owner.Decide(Item, State.Archived);
    void Respond(object sender, RoutedEventArgs e) => owner.Edit(Item);
}
