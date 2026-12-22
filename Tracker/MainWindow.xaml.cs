using Microsoft.Data.Sqlite;
using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace AIWorkTracker;

public partial class MainWindow : Window
{
    readonly WorkStore store;
    readonly SqliteConnection observer;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    internal readonly HashSet<string> Expanded = [];
    internal readonly Dictionary<string, string> SubitemDrafts = [];
    ILookup<string, WorkItem> groups = Array.Empty<WorkItem>().ToLookup(i => i.Status);
    long version = -1;
    bool collapsed;
    internal bool Dense { get; private set; }
    readonly DispatcherTimer saveTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    double normalHeight, normalWidth;
    IntPtr handle;
    static readonly string[] ActiveStates = [State.Input, State.Blocked, State.Running, State.Done];
    IEnumerable<string> VisibleStates => ActiveStates.Where(s => s is State.Running or State.Done || groups.Contains(s));
    internal IEnumerable<Card> Cards => Columns.Children.OfType<StatusColumn>().SelectMany(col => col.Items.Children.OfType<Card>());
    string? filter;
    WorkItem? editing;
    internal Forms.NotifyIcon? TrayIcon { get; private set; }
    readonly Action<string, string> notify;
    readonly DispatcherTimer notificationTimer = new() { Interval = TimeSpan.FromSeconds(30) };

    public MainWindow(WorkStore store, Action<string, string>? notify = null)
    {
        InitializeComponent();
        this.store = store;
        this.notify = notify ?? ShowCompletion;
        notificationTimer.Tick += (_, _) => EndNotification();
        observer = store.Open();
        DefaultPosition();
        SourceInitialized += (_, _) =>
        {
            handle = new WindowInteropHelper(this).Handle;
            StyleFrame();
            var saved = Placement.Read();
            if (saved != null)
            {
                SetDensity(saved.Dense);
                if (saved.Apply(handle))
                {
                    SetPin(saved.Pinned);
                    SetCollapsed(saved.Compact);
                }
            }
        };
        Refresh();
        timer.Tick += (_, _) => TryAction(() => Refresh());
        Loaded += (_, _) => timer.Start();
        saveTimer.Tick += (_, _) => { saveTimer.Stop(); SavePosition(); };
        SizeChanged += (_, _) =>
        {
            bool narrow = ActualWidth < 510;
            Grid.SetRow(ViewOptions, narrow ? 1 : 0);
            ViewOptions.Margin = new Thickness(0, narrow ? 5 : 0, 0, 0);
            if (IsLoaded) { saveTimer.Stop(); saveTimer.Start(); }
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && AgentPopup.IsOpen) AgentPopup.IsOpen = false;
            else if (e.Key == Key.Escape && Picker.IsOpen) Picker.IsOpen = false;
            else if (e.Key == Key.Escape && Editor.IsVisible) CloseEditor();
            else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control && Editor.IsVisible)
                Save(this, e);
        };
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr window, int attribute, in int value, int size);

    void StyleFrame()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || SystemParameters.HighContrast) return;
        const int cornerPreference = 33, borderColor = 34, captionColor = 35;
        static int ColorRef(Brush brush)
        {
            var c = ((SolidColorBrush)brush).Color;
            return c.R | (c.G << 8) | (c.B << 16);
        }

        // Let Windows draw a single outline and keep its native resize surface.
        DwmSetWindowAttribute(handle, cornerPreference, 2, sizeof(int));
        DwmSetWindowAttribute(handle, captionColor, ColorRef(Background), sizeof(int));
        if (DwmSetWindowAttribute(handle, borderColor, ColorRef(WindowFrame.BorderBrush), sizeof(int)) == 0)
            WindowFrame.BorderThickness = new Thickness(0);
    }

    internal void Refresh(bool force = false, DateTimeOffset? asOf = null)
    {
        using var cmd = observer.CreateCommand();
        cmd.CommandText = "PRAGMA data_version";
        var latest = Convert.ToInt64(cmd.ExecuteScalar());
        var now = asOf ?? DateTimeOffset.UtcNow;
        bool reload = force || version != latest;
        var next = reload ? store.List("all", int.MaxValue).ToLookup(i => i.Status) : groups;
        var expired = next[State.Done].Where(item => item.Id != editing?.Id && item.Remaining(now) == TimeSpan.Zero).ToArray();
        if (expired.Length > 0)
        {
            try
            {
                store.AcceptAll(expired);
                foreach (var item in expired) Expanded.Remove(item.Id);
            }
            catch (ArgumentException) when (expired.Any(item => store.Get(item.Id).Revision != item.Revision))
            {
                // Another client changed the batch. Re-read before retrying on the next tick.
            }
            next = store.List("all", int.MaxValue).ToLookup(i => i.Status);
            reload = true;
        }
        if (!reload)
        {
            foreach (var card in Cards) card.UpdateAge(now);
            return;
        }
        var previous = version < 0 || collapsed || !SystemParameters.ClientAreaAnimation
            ? null : groups.SelectMany(group => group).Select(item => item.Id).ToHashSet();
        // Compare completion times so edits stay quiet and a reopened task can finish again.
        var finished = version < 0 ? [] : next[State.Done].ExceptBy(
            groups[State.Done].Select(i => (i.Id, i.DoneAt)), i => (i.Id, i.DoneAt)).ToArray();
        groups = next;
        RenderBoard();
        if (previous != null)
            foreach (var card in Cards.Where(c => !previous.Contains(c.Item.Id))) card.AnimateEntry();
        version = latest;
        if (finished.Length > 0)
        {
            var title = finished.Length == 1 ? "Work completed" : $"{finished.Length} items completed";
            var text = string.Join("\n", finished.Take(3).Select(i =>
                string.IsNullOrWhiteSpace(i.Project) ? i.Title : $"{i.Project} · {i.Title}"));
            if (text.Length > 250) text = text[..249] + "…";
            TryAction(() => notify(title, text));
        }
    }

    void RenderBoard()
    {
        var total = ActiveStates.Sum(status => groups[status].Count());
        var running = groups[State.Running].Count();
        var attention = total - running;
        var past = filter is State.Accepted or State.Archived;
        if (!past && filter != null && !VisibleStates.Contains(filter)) filter = null;
        Heading.Text = collapsed ? $"{total} active  ·  {attention} to check" : Title;
        Heading.Foreground = collapsed && attention > 0 ? Brushes.Wheat : Brushes.White;
        Heading.FontSize = collapsed ? 13 : 16;
        ActiveTab.Content = $"Active   {total}";
        CompletedTab.Content = $"Completed   {groups[State.Accepted].Count()}";
        ArchiveTab.Content = $"Archive   {groups[State.Archived].Count()}";
        var selected = filter switch { State.Accepted => CompletedTab, State.Archived => ArchiveTab, _ => ActiveTab };
        foreach (var tab in new[] { ActiveTab, CompletedTab, ArchiveTab })
        {
            bool current = selected == tab;
            tab.Background = current ? new SolidColorBrush(Color.FromRgb(47, 53, 67)) : Brushes.Transparent;
            tab.Foreground = current ? Brushes.White : (Brush)FindResource("Muted");
        }
        FilterButton.Visibility = past ? Visibility.Collapsed : Visibility.Visible;
        FilterTitle.Text = filter == null ? "All states" : Card.StyleFor(filter).Name;
        var states = filter is string single ? [single] : VisibleStates.ToArray();
        if (!Columns.Children.OfType<StatusColumn>().Select(col => col.Status).SequenceEqual(states))
        {
            Columns.Children.Clear();
            Columns.MinWidth = states.Length * 252;
            foreach (string status in states) Columns.Children.Add(new StatusColumn(this, status));
            Scroller.ScrollToLeftEnd();
        }
        foreach (StatusColumn column in Columns.Children)
            column.Update(groups[column.Status]);
        UpdateAgents();
        Footer.Text = past ? "Reopen an item to put it back in Active"
            : total == 0 ? "Local board" : $"{attention} to check    ·    {running} in flight";
    }

    void UpdateAgents()
    {
        var sessions = groups[State.Running].Where(i => WorkItem.ValidLink(i.Link))
            .GroupBy(i => i.Link)
            .Select(group => new { Link = group.Key, Name = SessionName(group.Key), Items = group.ToArray() })
            .ToArray();
        SessionList.ItemsSource = sessions;
        NoAgents.Visibility = sessions.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        AgentCount.Text = sessions.Length == 1 ? "1 agent" : $"{sessions.Length} agents";
    }

    static string SessionName(string link)
    {
        var uri = new Uri(link);
        var client = uri.Scheme switch { "codex" => "ChatGPT", "claude" => "Claude", _ => uri.Host };
        var id = uri.Segments.Last().TrimEnd('/');
        return id.Length == 0 ? $"{client} ↗" : $"{client}  ·  {id[..Math.Min(id.Length, 8)]} ↗";
    }

    void ShowAgents(object sender, RoutedEventArgs e)
    {
        AgentPopup.HorizontalOffset = AgentsButton.ActualWidth - AgentPanel.Width;
        AgentPopup.IsOpen = true;
    }

    void OpenSession(object sender, RoutedEventArgs e)
    {
        AgentPopup.IsOpen = false;
        OpenLink((string)((Button)sender).Tag);
    }

    internal void OpenLink(string link) => TryAction(() =>
    {
        if (WorkItem.ValidLink(link))
            Process.Start(new ProcessStartInfo(link) { UseShellExecute = true });
    });

    void SelectActive(object sender, RoutedEventArgs e) => Select(null);
    void SelectCompleted(object sender, RoutedEventArgs e) => Select(State.Accepted);
    void SelectArchive(object sender, RoutedEventArgs e) => Select(State.Archived);
    void Select(string? status)
    {
        filter = status;
        RenderBoard();
    }

    void Filter(object sender, RoutedEventArgs e)
    {
        PopulateFilters();
        Picker.HorizontalOffset = FilterButton.ActualWidth - PickerPanel.Width;
        Picker.IsOpen = true;
        Options.Children[0].Focus();
    }

    internal void PopulateFilters()
    {
        Options.Children.Clear();
        foreach (var state in VisibleStates.Prepend<string?>(null))
        {
            var (name, color) = state == null ? ("All states", "#B7C3D7") : Card.StyleFor(state);
            var row = new DockPanel { Width = 176 };
            row.Children.Add(new System.Windows.Shapes.Ellipse
            {
                Width = 8, Height = 8, Margin = new Thickness(0,0,10,0),
                Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color))
            });
            var mark = new TextBlock { Text = state == filter ? "✓" : "", Foreground = (Brush)FindResource("Mint") };
            DockPanel.SetDock(mark, Dock.Right);
            row.Children.Add(mark);
            row.Children.Add(new TextBlock { Text = name, Foreground = Brushes.White });
            var option = new Button { Content = row, Padding = new Thickness(9,8,9,8), Background =
                state == filter ? new SolidColorBrush(Color.FromRgb(48,57,70)) : Brushes.Transparent };
            option.Click += (_, _) => { Picker.IsOpen = false; Select(state); FilterButton.Focus(); };
            Options.Children.Add(option);
        }
    }

    void ShowError(string message)
    {
        Notice.Text = message;
        Notice.Visibility = Visibility.Visible;
    }

    internal void TryAction(Action action)
    {
        try { action(); }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    void ClearNotice(object sender, MouseButtonEventArgs e) => Notice.Visibility = Visibility.Collapsed;

    internal void Decide(WorkItem item, string status) =>
        ApplyDecision([item], () => store.Decide(item, status));

    internal void AcceptAll(WorkItem[] items) => ApplyDecision(items, () => store.AcceptAll(items));

    void ApplyDecision(WorkItem[] items, Action action) => TryAction(() =>
    {
        action();
        foreach (var item in items) Expanded.Remove(item.Id);
        Refresh(true);
    });

    internal void EditSubitem(WorkItem item, string action, string title = "", string subitemId = "") => TryAction(() =>
    {
        store.EditSubitem(item.Id, item.Revision, action, title, subitemId);
        if (action == "add") SubitemDrafts.Remove(item.Id);
        Refresh(true);
        if (action == "add") Cards.FirstOrDefault(c => c.Item.Id == item.Id)?.SubitemTitle.Focus();
    });

    void Add(object sender, RoutedEventArgs e) => Edit(null);

    internal void Edit(WorkItem? item)
    {
        if (collapsed) SetCollapsed(false);
        editing = item;
        EditorTitle.Text = item?.Title ?? "New work item";
        EditorMessage.Text = "";
        NewFields.Visibility = item == null ? Visibility.Visible : Visibility.Collapsed;
        ProjectName.Text = ItemLink.Text = ItemTitle.Text = "";
        Note.Text = item?.Feedback ?? "";
        NoteLabel.Text = item == null ? "Summary (optional)" : "Feedback for the next MCP check";
        SaveButton.Content = item == null ? "Create item" : "Save in flight";
        Body.IsEnabled = false;
        Editor.Visibility = Visibility.Visible;
        (item == null ? ItemTitle : Note).Focus();
        Note.SelectAll();
    }

    void Cancel(object sender, RoutedEventArgs e) => CloseEditor();
    void CloseEditor()
    {
        Editor.Visibility = Visibility.Collapsed;
        Body.IsEnabled = true;
        editing = null;
    }

    void Save(object sender, RoutedEventArgs e)
    {
        try
        {
            var item = editing == null ? store.Create(ItemTitle.Text, Note.Text, ItemLink.Text, ProjectName.Text)
                : store.Decide(editing, State.Running, Note.Text);
            if (editing != null && !string.IsNullOrWhiteSpace(Note.Text)) Expanded.Add(item.Id);
            else Expanded.Remove(item.Id);
            CloseEditor();
            filter = null;
            Refresh(true);
            Cards.FirstOrDefault(c => c.Item.Id == item.Id)?.BringIntoView();
        }
        catch (Exception ex)
        {
            if (Editor.IsVisible) EditorMessage.Text = ex.Message;
            else ShowError(ex.Message);
        }
    }

    void MoveWindow(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) ToggleSize(sender, e);
        else if (e.LeftButton == MouseButtonState.Pressed) { DragMove(); SavePosition(); }
    }

    void ToggleDensity(object sender, RoutedEventArgs e)
    {
        SetDensity(!Dense);
        SavePosition();
    }

    void SetDensity(bool enabled)
    {
        Dense = enabled;
        DensityButton.Foreground = (Brush)FindResource(enabled ? "Mint" : "Muted");
        DensityButton.Content = enabled ? "Full view" : "Compact";
        DensityButton.ToolTip = enabled ? "Show full cards" : "Compact mode";
        foreach (var card in Cards) card.ApplyDensity();
    }

    void ToggleSize(object sender, RoutedEventArgs e)
    {
        SetCollapsed(!collapsed);
        SavePosition();
    }

    void SetCollapsed(bool value)
    {
        if (!collapsed) { normalHeight = Height; normalWidth = Width; }
        collapsed = value;
        MinHeight = value ? 56 : 290;
        Height = value ? 56 : normalHeight;
        Width = value ? Math.Min(normalWidth, 372) : normalWidth;
        ResizeMode = value ? ResizeMode.CanMinimize : ResizeMode.CanResize;
        Body.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
        CompactButton.Content = value ? "\uE70D" : "\uE70E";
        CompactButton.ToolTip = value ? "Expand" : "Collapse";
        RenderBoard();
    }

    void Pin(object sender, RoutedEventArgs e) { SetPin(!Topmost); SavePosition(); }
    void SetPin(bool pin)
    {
        Topmost = pin;
        PinButton.Foreground = pin ? (Brush)FindResource("Mint") : (Brush)FindResource("Muted");
        PinButton.ToolTip = pin ? "Unpin from top" : "Keep on top";
    }

    void DefaultPosition()
    {
        var area = SystemParameters.WorkArea;
        Width = Math.Max(MinWidth, Math.Min(1132, area.Width - 40));
        Height = Math.Max(MinHeight, Math.Min(546, area.Height - 52));
        Left = area.Right - Width - 20;
        Top = area.Top + 26;
        SetPin(true);
        SetCollapsed(false);
    }

    void SavePosition()
    {
        if (handle == IntPtr.Zero || WindowState != WindowState.Normal) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        var position = Placement.Capture(handle, collapsed, Topmost,
            (int)Math.Round(normalWidth * dpi.DpiScaleX), (int)Math.Round(normalHeight * dpi.DpiScaleY));
        try { if (position != null) (position with { Dense = Dense }).Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowError($"Could not save window position. {ex.Message}");
        }
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel) SavePosition();
    }

    void Minimize(object sender, RoutedEventArgs e)
    {
        SavePosition();
        WindowState = WindowState.Minimized;
    }

    Forms.NotifyIcon GetTrayIcon()
    {
        if (TrayIcon == null)
        {
            var uri = new Uri("pack://application:,,,/AI Work Tracker;component/AIWorkTracker.ico");
            using var stream = Application.GetResourceStream(uri).Stream;
            var icon = new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("Show AI Work Tracker", null, (_, _) => RestoreFromTray());
            menu.Items.Add("Exit", null, (_, _) => Close());
            TrayIcon = new Forms.NotifyIcon { Text = Title, Icon = icon, ContextMenuStrip = menu };
            TrayIcon.BalloonTipClicked += (_, _) => RestoreFromTray();
            TrayIcon.BalloonTipClosed += (_, _) => EndNotification();
            TrayIcon.MouseClick += (_, click) =>
            {
                if (click.Button == Forms.MouseButtons.Left) RestoreFromTray();
            };
        }
        return TrayIcon;
    }

    void ShowCompletion(string title, string text)
    {
        var icon = GetTrayIcon();
        icon.Visible = true;
        // Windows may suppress the banner and never send a close event.
        notificationTimer.Stop();
        notificationTimer.Start();
        icon.ShowBalloonTip(6000, title, text, Forms.ToolTipIcon.Info);
    }

    void EndNotification()
    {
        notificationTimer.Stop();
        if (IsVisible && TrayIcon != null) TrayIcon.Visible = false;
    }

    void MinimizeToTray(object sender, RoutedEventArgs e) => TryAction(HideToTray);

    internal void HideToTray()
    {
        SavePosition();
        GetTrayIcon().Visible = true;
        Hide();
    }

    void RestoreFromTray()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        EndNotification();
    }

    void Exit(object sender, RoutedEventArgs e) => Close();
    protected override void OnClosed(EventArgs e)
    {
        timer.Stop();
        notificationTimer.Stop();
        saveTimer.Stop();
        if (TrayIcon != null)
        {
            TrayIcon.Visible = false;
            TrayIcon.ContextMenuStrip?.Dispose();
            TrayIcon.Icon?.Dispose();
            TrayIcon.Dispose();
            TrayIcon = null;
        }
        observer.Dispose();
        base.OnClosed(e);
    }
}
