using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Animation;
using Microsoft.Data.Sqlite;
using AIWorkTracker;

internal static class Program
{
    static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [STAThread]
    static void Main(string[] args)
    {
        var dir = Directory.CreateTempSubdirectory("AI_Work_Tracker_Checks_");
        Environment.SetEnvironmentVariable("AI_WORK_TRACKER_HOME", dir.FullName);
        try
        {
            var build = new DirectoryInfo(AppContext.BaseDirectory);
            string server = Path.Combine(build.Parent!.Parent!.Parent!.Parent!.FullName,
                "Server", "bin", build.Parent.Name, build.Name, "AIWorkTracker.Mcp.exe");
            Run(server, args.FirstOrDefault());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var file in dir.GetFiles()) file.Delete();
            dir.Delete();
        }
    }

    static void Run(string server, string? renderDir)
    {
        using var client = new Client(server);
        var names = client.Send("tools/list", new { }).GetProperty("tools").EnumerateArray()
            .Select(tool => tool.GetProperty("name").GetString()).ToHashSet();
        Check(names.SetEquals(["work_create", "work_get", "work_list", "work_update", "work_subitem", "work_archive"]), "Tool discovery");
        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        var store = new WorkStore();
        var notifications = new List<(string Title, string Text)>();
        void Notify(string title, string text) => notifications.Add((title, text));
        var window = new MainWindow(store, Notify);
        void Snapshot(string name, FrameworkElement? panel = null)
        {
            if (renderDir == null) return;
            foreach (var card in window.Cards)
            {
                card.BeginAnimation(UIElement.OpacityProperty, null);
                card.RenderTransform = Transform.Identity;
            }
            Directory.CreateDirectory(renderDir);
            var root = panel ?? (FrameworkElement)window.Content;
            var size = new Size(root.Width, double.PositiveInfinity);
            if (panel == null) size = new Size(window.Width, window.Height);
            else
            {
                root.Measure(size);
                size.Height = Math.Ceiling(root.DesiredSize.Height);
            }
            root.Measure(size);
            root.Arrange(new Rect(size));
            root.UpdateLayout();
            var target = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
            target.Render(root);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(target));
            using var f = File.Create(Path.Combine(renderDir, name + ".png"));
            png.Save(f);
        }
        Check(window.Columns.Children.Count == 2, "Hide empty attention columns");
        Check(window.SessionList.Items.Count == 0, "Empty agent list");
        Snapshot("empty");
        const string claude = "claude://claude.ai/chat/92afc95e-93be-413e-9ca6-fc9b2316884f";
        Check(WorkItem.ValidLink(claude) && !WorkItem.ValidLink(claude + "?q=unsafe")
            && !WorkItem.ValidLink("claude://code/new") && !WorkItem.ValidLink("codex://threads/new"), "Chat links");
        var card = client.Item("work_create", new { title = "Turret targeting", project = "Demo Game", summary = "Checking target priority",
            link = "codex://threads/210ba0df-b6aa-4740-9efd-d39cb9d7b985" });
        string id = card.Id;
        Check(card.Revision == 1 && card.Status == State.Running, "Initial status");
        window.Refresh();
        Check(window.Cards.Count() == 1, "MCP creation reached WPF");
        Check(window.Cards.Single().HasAnimatedProperties == SystemParameters.ClientAreaAnimation, "New card respects animation setting");
        var restored = new MainWindow(store);
        Check(!restored.Cards.Single().HasAnimatedProperties, "Do not animate existing items at startup");
        restored.Close();
        client.Error("work_create", new { title = " " });
        client.Error("work_create", new { title = "Bad link", link = "file:///C:/Windows/test.exe" });
        client.Error("work_update", new { id, revision = 1, status = "accepted", summary = "Bypass" });
        client.Error("work_update", new { id, revision = 1, status = "blocked", summary = "No next action" });
        card = client.Item("work_update", new { id, revision = 1, status = "ready_for_review",
            summary = "Prioritizes the nearest visible enemy.", evidence = "12 targeting checks passed." });
        Check(card.Status == "done" && store.List("ready_for_review").Single().Id == id, "Legacy status alias");
        client.Error("work_archive", new { id, revision = 2 });
        using (var other = new Client(server))
        {
            Check(other.Item("work_get", new { id }) == card, "Persistence across servers");
            other.Error("work_update", new { id, revision = 1, status = State.Running, summary = "Stale edit" });
            var needs = other.Item("work_create", new { title = "Enemy spawning", project = "Demo Game", link = claude });
            other.Item("work_update", new { id = needs.Id, revision = 1, status = State.Input,
                summary = "Two wave patterns are ready.", nextAction = "Use staggered or simultaneous spawns?" });
            other.Item("work_create", new { title = "Route planning", project = "Maps", summary = "Testing routes around damaged walls." });
        }
        window.Refresh();
        var cards = window.Cards.ToArray();
        Check(notifications.Single() == ("Work completed", "Demo Game · Turret targeting"),
            "Only the newly finished MCP card notifies");
        var restart = new MainWindow(store, Notify);
        restart.Refresh(true);
        restart.Close();
        Check(notifications.Count == 1, "No notification replay after restart");
        Check(cards.Select(c => c.Item.Status).SequenceEqual([State.Input, State.Running, State.Done]), "Triage order");
        Check(!cards[2].HasAnimatedProperties, "Status changes do not replay entry");
        Check(cards[2].ProjectLabel.Text == "Demo Game" && cards[2].Item.Link.StartsWith("codex:") &&
            cards[0].Item.Link == claude && cards.Select(c => c.NeedsAttention).SequenceEqual([true, false, true]), "Badge, links and pulse");
        Check(window.Columns.Children.Count == 3, "Show Needs you but hide empty Blocked");
        Check(cards[2].Age.Text.StartsWith("Took ") && Card.Duration(TimeSpan.FromSeconds(125)) == "2m 5s"
            && Card.Duration(TimeSpan.FromMinutes(105)) == "1h 45m", "Elapsed time");
        var done = cards[2];
        var finish = done.Item.DoneAt ?? throw new Exception("Missing finish time");
        Check(done.Countdown.Visibility == Visibility.Visible &&
            cards.Take(2).All(c => c.Countdown.Visibility == Visibility.Collapsed), "Countdown only on Done");
        foreach (var (seconds, fraction) in new[] { (-2, 1d), (0, 1d), (30, .5), (60, 0d), (65, 0d) })
        {
            done.UpdateAge(finish.AddSeconds(seconds));
            Check(done.TimeLeft.ScaleX == fraction, $"Countdown at {seconds}s");
        }
        foreach (var (minutes, expected) in new[] { (0, "Just now"), (8, "8m ago"), (120, "2h ago"), (1440, "1d ago") })
        {
            done.UpdateAge(finish.AddMinutes(minutes));
            Check(done.Age.Text.EndsWith(expected), "Live completion age");
        }
        done.UpdateAge(DateTimeOffset.UtcNow);
        Snapshot("active");
        window.PopulateFilters();
        Click((Button)window.Options.Children[3]);
        Check(window.Columns.Children.Count == 1 && window.Cards.Single().Item.Status == State.Done, "Filter by review");
        Click(window.ActiveTab);
        Click(window.CompactButton);
        Snapshot("compact");
        Click(window.CompactButton);
        var target = window.Cards.Single(c => c.Item.Id == id);
        Click(target.Expand);
        Snapshot("details");
        Click(target.ChangeButton);
        Snapshot("respond");
        window.Note.Text = "Check airborne targets too.";
        Click(window.SaveButton);
        var revised = client.Item("work_get", new { id });
        Check(revised.Status == State.Running && revised.Feedback == window.Note.Text, "Review feedback");
        client.Error("work_update", new { id, revision = 2, status = State.Done, summary = "Stale" });
        client.Item("work_update", new { id, revision = revised.Revision, status = State.Done, summary = "Airborne targets tested." });
        window.Refresh();
        var review = window.Cards.Single(c => c.Item.Id == id);
        Click(review.AcceptButton);
        Check(notifications.Count == 2, "Re-completion notifies again, acceptance stays quiet");
        var accepted = client.Item("work_get", new { id });
        Check(accepted.Status == State.Accepted, "Human acceptance");
        client.Error("work_update", new { id, revision = accepted.Revision, status = State.Running, summary = "Reopen" });
        client.Item("work_archive", new { id, revision = accepted.Revision });
        window.Refresh();
        Click(window.ArchiveTab);
        Check(window.Columns.Children.Count == 1, "Archive list");
        var archived = window.Cards.Single();
        Check(archived.Item.Status == State.Archived, "Archive in history");
        Click(archived.ChangeButton);
        Click(window.SaveButton);
        Check(client.Item("work_get", new { id }).Status == State.Running, "Human reopen");
        Click(window.NewButton);
        window.ProjectName.Text = "Atlas";
        window.ItemTitle.Text = "Release notes";
        Click(window.SaveButton);
        Check(client.Call("work_list", new { filter = "active" }).Contains("Release notes"), "UI creation");
        Check(store.List("active").Count == 4, "Active list");
        var manual = window.Cards.Single(c => c.Item.Title == "Release notes");
        Check(manual.ProjectLabel.Text == "Atlas", "Manual project badge");
        Check(manual.HasAnimatedProperties == SystemParameters.ClientAreaAnimation, "Manual entrance");
        Click(manual.Expand);
        manual.SubitemTitle.Text = "Proofread";
        Click(manual.AddSubitem);
        string parent = manual.Item.Id;
        Card Current() => window.Cards.Single(c => c.Item.Id == parent);
        var checklist = client.Item("work_get", new { id = parent });
        Check(checklist.Subitems.Single().Title == "Proofread" &&
            Current().Details.Visibility == Visibility.Visible, "Manual subitem saved");
        var row = (DockPanel)Current().Checklist.Children[0];
        ((CheckBox)row.Children[1]).RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Check(Current().Item.Subitems.Single().Done && Current().Item.Status == State.Running, "Check off without closing card");
        client.Error("work_subitem", new { id = parent, revision = checklist.Revision, action = "add", title = "Stale" });
        int revision = Current().Item.Revision;
        client.Error("work_subitem", new { id = parent, revision, action = "add", title = " " });
        var updated = client.Item("work_subitem", new { id = parent, revision, action = "add", title = "Publish" });
        var subitemId = updated.Subitems.Last().Id;
        var complete = client.Item("work_subitem", new { id = parent, revision = updated.Revision, action = "complete", subitemId });
        var reopened = client.Item("work_subitem", new { id = parent, revision = complete.Revision, action = "reopen", subitemId });
        Check(complete.Subitems.All(s => s.Done) && !reopened.Subitems.Last().Done, "MCP complete and reopen");
        client.Item("work_subitem", new { id = parent, revision = reopened.Revision, action = "remove", subitemId });
        window.Refresh();
        manual = Current();
        Check((string)manual.Progress.Content == "1/1 subitems done", "Progress after removal");
        Snapshot("checklist");
        Click(manual.ReviewButton);
        Check(notifications.Last().Text == "Atlas · Release notes", "Manual completion notification");
        Check(client.Item("work_get", new { id = manual.Item.Id }).Status == State.Done, "Manual review");
        var block = client.Item("work_create", new { title = "Preview rendering", project = "Studio" });
        client.Item("work_update", new { id = block.Id, revision = 1, status = State.Blocked,
            summary = "Preview failed to load.", nextAction = "Reopen the preview scene." });
        window.Refresh();
        Check(window.Cards.ElementAt(1).Item.Status == State.Blocked, "Blocker priority");
        var demo = client.Item("work_create", new { title = "Report export", project = "Atlas", summary = "CSV and PDF exports now use the selected date range." });
        var finished = client.Item("work_update", new { id = demo.Id, revision = 1, status = State.Done, project = "Reports", summary = "CSV and PDF exports now use the selected date range." });
        var edited = client.Item("work_update", new { id = demo.Id, revision = finished.Revision, status = State.Done, summary = finished.Summary, evidence = "Checked two fiscal quarters and an empty result." });
        Check(edited.DoneAt == finished.DoneAt && edited.DoneAt == finished.Updated, "Edit preserves completion time");
        window.Refresh();
        Check(window.Cards.Single(c => c.Item.Id == demo.Id).ProjectLabel.Text == "Reports", "MCP project update");
        foreach (var c in window.Cards.Where(c => c.Details.Visibility == Visibility.Visible)) Click(c.Expand);
        Check(window.Columns.Children.Count == 4, "Show both attention columns when occupied");
        var export = window.Cards.Single(c => c.Item.Id == demo.Id);
        export.UpdateAge(finished.Updated.AddSeconds(22));
        Snapshot("busy");
        Check(window.AgentCount.Text == "1 agent" && window.SessionList.Items.Count == 1, "Count linked work");
        Click(window.DensityButton);
        Check(window.Cards.All(c => c.Actions.Visibility == Visibility.Collapsed), "Compact actions");
        Check(export.Countdown.Visibility == Visibility.Visible && export.TimeLeft.ScaleX is > .63 and < .64,
            "Countdown remains in compact mode");
        Snapshot("compact_board");
        Click(window.DensityButton);
        var group = window.Columns.Children.OfType<StatusColumn>().Single(col => col.Status == State.Done);
        var batch = group.Items.Children.OfType<Card>().Select(c => c.Item).ToArray();
        Check(batch.Length == 2, "Review queue");
        try
        {
            store.AcceptAll([batch[0], batch[1] with { Revision = 999 }]);
            throw new Exception("Stale batch succeeded");
        }
        catch (ArgumentException) { }
        Check(store.List(State.Done).Count == 2, "Atomic rollback");
        Click(group.AcceptAll);
        Check(store.List(State.Accepted).Count == 2 && store.List("active").Count == 4, "Accept review only");
        var closed = store.Get(parent);
        Check(closed.Subitems.Single().Done, "Persist through acceptance");
        client.Error("work_subitem", new { id = parent, revision = closed.Revision, action = "add", title = "Closed" });
        CheckHttp(server, parent);
        Click(window.CompletedTab);
        Check(window.Cards.Count() == 2 && window.Cards.All(c => c.Item.Status == State.Accepted), "Completed list");
        Snapshot("completed");
        Click(window.ActiveTab);
        window.Width = 540;
        Snapshot("narrow");
        window.Width = 1132;
        client.Item("work_create", new { title = "Aim prediction", project = "Demo Game", summary = "Comparing projectile speed with target velocity.", link = card.Link });
        window.Refresh();
        Check(window.SessionList.Items.Count == 1, "Group linked work by session");
        Snapshot("agents", window.AgentPanel);
        var runningBlock = client.Item("work_get", new { id = block.Id });
        client.Item("work_update", new { id = block.Id, revision = runningBlock.Revision, status = "in_flight", summary = "Cleared" });
        window.Refresh();
        Check(window.Columns.Children.Count == 3, "Hide resolved Blocked column");
        CheckCountdown(window, store, client, notifications);
        window.Close();
        CheckRestore(store);
        Console.WriteLine("PASS: completion notifications, system tray, taskbar, HTTP reads, subitems, entrance animations, native borders and corners, review batch, completed list, compact board, agent list, durations, conditional columns, placement, columns, filter, project labels, pulse states, links, stdio handshake, six tools, validation, shared storage, stale writes, WPF sync, triage, feedback, acceptance, archive, reopen and manual creation.");
    }

    static void CheckCountdown(MainWindow window, WorkStore store, Client client, List<(string Title, string Text)> notifications)
    {
        var task = store.Create("Timed close");
        var done = store.Decide(task, State.Done);
        var deadline = done.DoneAt!.Value.AddMinutes(1);
        notifications.Clear();
        window.Refresh();
        Check(notifications.Single().Text == task.Title, "Card created and finished between polls");
        store.Report(task.Id, done.Revision, State.Done, "Edited evidence");
        window.Refresh();
        var card = window.Cards.Single(c => c.Item.Id == task.Id);
        var clock = card.StartCountdown(deadline.AddSeconds(-30));
        Check(card.TimeLeft.HasAnimatedProperties == SystemParameters.ClientAreaAnimation, "Respect animation preferences");
        if (SystemParameters.ClientAreaAnimation)
        {
            clock!.Controller!.SeekAlignedToLastTick(TimeSpan.FromMilliseconds(250), TimeSeekOrigin.BeginTime);
            var progress = card.TimeLeft.ScaleX;
            Check(Math.Abs(progress - 29.75 / 60) < .0001, "Countdown moves between one-second polls");
            card.UpdateAge(deadline.AddSeconds(-10));
            Check(card.TimeLeft.ScaleX == progress, "Age updates do not restart the countdown");
        }
        Click(window.CompletedTab);
        window.Refresh(asOf: deadline.AddTicks(-1));
        Check(store.Get(task.Id).Status == State.Done, "Keep card for a full minute");
        window.Refresh(asOf: deadline);
        var closed = client.Item("work_get", new { id = task.Id });
        Check(closed.Status == State.Accepted && closed.DoneAt == done.DoneAt &&
            closed.Revision == done.Revision + 2 && window.Cards.Any(c => c.Item.Id == task.Id),
            "Close at one minute even when Done is filtered out");
        Check(notifications.Count == 1, "No duplicates for edits or automatic close");
        var reopened = store.Decide(closed, State.Running);
        var again = store.Decide(reopened, State.Done);
        Click(window.ActiveTab);
        window.Refresh();
        window.Edit(again);
        window.Refresh(asOf: again.DoneAt!.Value.AddMinutes(2));
        Check(store.Get(task.Id).Status == State.Done, "Allow unfinished feedback");
        window.Note.Text = "One more change";
        Click(window.SaveButton);
        window.Refresh(asOf: deadline.AddMinutes(2));
        Check(store.Get(task.Id) is { Status: State.Running, DoneAt: null }, "Feedback cancels timed close");
    }

    static void CheckHttp(string server, string id)
    {
        var token = Guid.NewGuid().ToString("N");
        using var process = Process.Start(new ProcessStartInfo(server, "--http 0")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            Environment = { ["AI_WORK_TRACKER_TOKEN"] = token }
        })!;
        try
        {
            var url = process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            Check(url?.StartsWith("http://127.0.0.1:") == true, "Loopback listener");
            using var http = new HttpClient { BaseAddress = new Uri(url!), Timeout = TimeSpan.FromSeconds(5) };
            const string path = "/api/items";
            Check(http.GetAsync(path).Result.StatusCode == HttpStatusCode.Unauthorized, "Require bearer token");
            http.DefaultRequestHeaders.Authorization = new("Bearer", token);
            var item = http.GetFromJsonAsync<WorkItem>($"{path}/{id}").Result!;
            Check(item.Id == id && item.Subitems.Single().Done, "GET by ID includes checklist");
            Check(http.GetFromJsonAsync<WorkItem[]>(path + "?filter=accepted&limit=1&offset=1").Result!.Length == 1, "GET filtered page");
            foreach (var query in new[] { "filter=invalid", "limit=101", "offset=-1", "limit=oops" })
                Check(http.GetAsync(path + "?" + query).Result.StatusCode == HttpStatusCode.BadRequest, query);
            Check(http.GetAsync(path + "/unknown").Result.StatusCode == HttpStatusCode.NotFound, "Unknown card");
            Check(http.PostAsync(path, null).Result.StatusCode == HttpStatusCode.MethodNotAllowed, "Read only");
        }
        finally
        {
            if (!process.HasExited) process.Kill();
            process.WaitForExit(5000);
        }
    }

    [DllImport("user32.dll")]
    static extern IntPtr SendMessageW(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    static void CheckBorders(IntPtr hwnd, Placement bounds)
    {
        // Ask our test window which native resize target is under each border point.
        var x = bounds.X;
        var y = bounds.Y;
        int[] xs = [x + 2, x + bounds.Width / 2, x + bounds.Width - 3];
        int[] ys = [y + 2, y + bounds.Height / 2, y + bounds.Height - 3];
        int[,] hits = { { 13, 12, 14 }, { 10, 1, 11 }, { 16, 15, 17 } };
        for (int row = 0; row < 3; row++)
        for (int col = 0; col < 3; col++)
        {
            if (row == 1 && col == 1) continue;
            var result = SendMessageW(hwnd, 0x84, 0, (ys[row] << 16) | (xs[col] & 65535));
            Check(result == hits[row, col], $"Border {row},{col} returned {result} expected {hits[row, col]}");
        }
    }

    static void CheckRestore(WorkStore store)
    {
        var p = new Placement(-1200, 40, 900, 520, false, true);
        Check(p.Fits(new Rect(-1280,0,1280,720)) && !p.Fits(new Rect(-1280,0,900,720)), "Full work-area containment");
        new Placement(99000, 10, 440, 350, false, false, Dense: true).Save();
        var first = new MainWindow(store);
        var hwnd = new WindowInteropHelper(first).EnsureHandle();
        // Direct WM_NCHITTEST messages alone bypass the click-through corners of a layered window.
        Check(!first.AllowsTransparency && System.Windows.Shell.WindowChrome.GetWindowChrome(first) == null
            && first.ResizeMode == ResizeMode.CanResize, "Keep the native, non-layered resize frame");
        var original = Placement.Capture(hwnd, false, true, 0, 0)!;
        CheckBorders(hwnd, original);
        Check(first.Topmost && original.X != 99000 && first.Dense, "Offscreen fallback keeps compact cards");
        Click(first.DensityButton);
        Check(!first.Dense && Placement.Read()?.Dense == false, "Full view saved on click");
        var adjusted = original with { X = original.X + 4, Y = original.Y + 5, Width = original.Width - 46, Height = original.Height - 30 };
        Check(adjusted.Apply(hwnd), "Native placement");
        first.Close();
        Check(Placement.Read() == adjusted, "Saved bounds");
        var second = new MainWindow(store);
        var actual = Placement.Capture(new WindowInteropHelper(second).EnsureHandle(), false, true, 0, 0);
        Check(actual == adjusted, $"Restored {actual} expected {adjusted}");
        Check(!second.Dense, "Full view restored");
        Click(second.DensityButton);
        Check(Placement.Read()?.Dense == true, "Compact saved on click");
        second.Close();
        var messages = new List<string>();
        var third = new MainWindow(store, (title, text) => messages.Add(title + " " + text));
        new WindowInteropHelper(third).EnsureHandle();
        Check(third.Dense && (string)third.DensityButton.Content == "Full view", "Compact restored on launch");
        third.Opacity = 0;
        third.Show();
        CheckMinimize(third);
        CheckTray(third);
        Click(third.CompactButton);
        CheckMinimize(third);
        CheckTray(third);
        Click(third.TrayButton);
        store.Decide(store.Create("First task"), State.Done);
        store.Decide(store.Create("Second task"), State.Done);
        third.Refresh();
        third.Refresh(true);
        Check(messages.Count == 1 && messages[0].Contains("2 items completed") &&
            messages[0].Contains("First task") && messages[0].Contains("Second task") &&
            !third.IsVisible && third.TrayIcon!.Visible, "Batch completions without opening the hidden board");
        bool closed = false;
        third.Closed += (_, _) => closed = true;
        third.TrayIcon!.ContextMenuStrip!.Items[1].PerformClick();
        Check(closed && third.TrayIcon == null, "Exit from the tray disposes the notification icon");
    }

    static void CheckTray(MainWindow window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        var before = Placement.Capture(hwnd, false, window.Topmost, 0, 0);
        var body = window.Body.Visibility;
        Click(window.TrayButton);
        Check(!window.IsVisible && window.TrayIcon is { Visible: true, Icon: not null },
            $"Hide to tray with app icon. {window.Notice.Text}");
        window.TrayIcon!.ContextMenuStrip!.Items[0].PerformClick();
        Check(window.IsVisible && !window.TrayIcon.Visible && window.Dense &&
            window.Body.Visibility == body && Placement.Capture(hwnd, false, window.Topmost, 0, 0) == before,
            "Restore from tray with unchanged bounds, pin, density and collapsed state");
    }

    [DllImport("user32.dll")]
    static extern bool IsIconic(IntPtr hwnd);

    static void CheckMinimize(MainWindow window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        var before = Placement.Capture(hwnd, false, window.Topmost, 0, 0);
        var body = window.Body.Visibility;
        Click(window.MinimizeButton);
        Check(window.ShowInTaskbar && IsIconic(hwnd), "Minimize to the Windows taskbar");
        SendMessageW(hwnd, 0x0112, 0xF120, 0); // WM_SYSCOMMAND, SC_RESTORE
        Check(!IsIconic(hwnd) && window.WindowState == WindowState.Normal && window.Dense &&
            window.Body.Visibility == body && Placement.Capture(hwnd, false, window.Topmost, 0, 0) == before,
            "Restore the same window, position, pin, card density and collapsed state");
    }
}

sealed class Client : IDisposable
{
    readonly Process process;
    int next;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public Client(string exe)
    {
        process = Process.Start(new ProcessStartInfo(exe)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            CreateNoWindow = true
        })!;
        Send("initialize", new { protocolVersion = "2025-11-25", capabilities = new { }, clientInfo = new { name = "checks", version = "1" } });
        process.StandardInput.WriteLine("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
    }

    public JsonElement Send(string method, object parameters)
    {
        var req = new { jsonrpc = "2.0", id = ++next, method, @params = parameters };
        process.StandardInput.WriteLine(JsonSerializer.Serialize(req));
        var line = process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        var reply = JsonSerializer.Deserialize<JsonElement>(line ?? throw new IOException("MCP exited unexpectedly."));
        if (!reply.TryGetProperty("result", out var result) || reply.GetProperty("id").GetInt32() != next)
            throw new IOException(line);
        return result;
    }

    public string Call(string name, object arguments, bool expectError = false)
    {
        var result = Send("tools/call", new { name, arguments });
        if ((result.TryGetProperty("isError", out var error) && error.GetBoolean()) != expectError)
            throw new InvalidOperationException($"{name}: {result}");
        return result.GetProperty("content")[0].GetProperty("text").GetString()!;
    }

    public WorkItem Item(string name, object args) => JsonSerializer.Deserialize<WorkItem>(Call(name, args), Json)!;
    public void Error(string name, object args) => Call(name, args, true);
    public void Dispose()
    {
        process.StandardInput.Close();
        if (!process.WaitForExit(5000))
        {
            process.Kill();
            throw new TimeoutException("MCP did not exit on EOF.");
        }
        if (process.ExitCode != 0) throw new IOException($"MCP exit code {process.ExitCode}");
        process.Dispose();
    }
}
