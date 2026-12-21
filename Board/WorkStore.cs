using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace AIWorkTracker;

public sealed class WorkStore
{
    public static string DataDirectory => Environment.GetEnvironmentVariable("AI_WORK_TRACKER_HOME")
        ?? Environment.GetEnvironmentVariable("WORK_OVERLAY_HOME") ?? DefaultDirectory();

    static string DefaultDirectory()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var current = Path.Combine(root, "AI_Work_Tracker");
        var legacy = Path.Combine(root, "Work_Overlay");
        return !File.Exists(Path.Combine(current, "board.db")) && File.Exists(Path.Combine(legacy, "board.db"))
            ? legacy : current;
    }

    static WorkStore() => SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());

    readonly string connectionString;
    public WorkStore()
    {
        Directory.CreateDirectory(DataDirectory);
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(DataDirectory, "board.db"), DefaultTimeout = 5
        }.ToString();
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS items (
                id TEXT PRIMARY KEY, revision INTEGER NOT NULL, status TEXT NOT NULL,
                updated INTEGER NOT NULL, body TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS by_status ON items(status, updated);
            """;
        command.ExecuteNonQuery();
    }

    public SqliteConnection Open()
    {
        var db = new SqliteConnection(connectionString);
        db.Open();
        return db;
    }

    // Older clients can still write the original status while an upgrade is in progress.
    static string Normalize(string status) => status == "ready_for_review" ? State.Done : status;

    static WorkItem ReadItem(string json)
    {
        var item = JsonSerializer.Deserialize<WorkItem>(json)!;
        return item with { Status = Normalize(item.Status) };
    }

    public List<WorkItem> List(string filter = "active", int limit = 100, int offset = 0)
    {
        filter = Normalize(filter);
        if (limit < 1 || offset < 0) throw new ArgumentException("Invalid page size or offset.");
        if (!State.Active(filter) && filter is not ("active" or "all" or "history" or State.Accepted or State.Archived))
            throw new ArgumentException("Unknown status filter.");
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT body FROM items
            WHERE $filter = 'all' OR status = $filter
                OR ($filter = 'done' AND status = 'ready_for_review')
                OR ($filter = 'active' AND status NOT IN ('accepted','archived'))
                OR ($filter = 'history' AND status IN ('accepted','archived'))
            ORDER BY updated DESC, id LIMIT $limit OFFSET $offset
            """;
        command.Parameters.AddWithValue("$filter", filter);
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$offset", offset);
        using var reader = command.ExecuteReader();
        List<WorkItem> items = [];
        while (reader.Read()) items.Add(ReadItem(reader.GetString(0)));
        return items;
    }

    public WorkItem Get(string id)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT body FROM items WHERE id=$id";
        command.Parameters.AddWithValue("$id", id ?? "");
        if (command.ExecuteScalar() is not string body) throw new ArgumentException("Unknown work item ID.");
        return ReadItem(body);
    }

    public WorkItem Create(string title, string summary = "", string link = "", string project = "")
    {
        var now = DateTimeOffset.UtcNow;
        return Write(new(Guid.NewGuid().ToString("N"), 1, title, State.Running,
            summary, "", "", link, "", now, now, project));
    }

    public WorkItem Report(string id, int revision, string status, string summary,
        string nextAction = "", string evidence = "", string? link = null, string? title = null, string? project = null)
    {
        status = Normalize(status);
        if (!State.Active(status)) throw new ArgumentException("Report in_flight, needs_you, blocked or done.");
        if (string.IsNullOrWhiteSpace(summary)) throw new ArgumentException("Include a progress summary.");
        if (status is State.Input or State.Blocked && string.IsNullOrWhiteSpace(nextAction))
            throw new ArgumentException("Include the specific question or unblock step in nextAction.");
        var old = Get(id);
        if (!State.Active(old.Status)) throw new ArgumentException("Closed item. Only a person can reopen it.");
        return Change(old, revision, old with
        {
            Status = status, Project = project ?? old.Project, Title = title ?? old.Title, Summary = summary, NextAction = nextAction,
            Evidence = evidence, Link = link ?? old.Link
        });
    }

    public WorkItem EditSubitem(string id, int revision, string action, string title = "", string subitemId = "")
    {
        var item = Get(id);
        if (!State.Active(item.Status)) throw new ArgumentException("Reopen this card before changing subitems.");
        var entries = item.Subitems.ToList();
        if (action == "add")
        {
            title = title?.Trim() ?? "";
            if (title.Length is 0 or > 120 || title.Any(char.IsControl))
                throw new ArgumentException("Enter a single-line subitem title of 1–120 characters.");
            entries.Add(new(Guid.NewGuid().ToString("N"), title, false));
        }
        else
        {
            var index = entries.FindIndex(s => s.Id == subitemId);
            if (index < 0) throw new ArgumentException("Unknown subitem ID.");
            if (action == "remove") entries.RemoveAt(index);
            else if (action is "complete" or "reopen")
                entries[index] = entries[index] with { Done = action == "complete" };
            else throw new ArgumentException("Use add, complete, reopen or remove.");
        }
        return Change(item, revision, item with { Subitems = entries.ToArray() });
    }

    public WorkItem ArchiveAccepted(string id, int revision)
    {
        var item = Get(id);
        if (item.Status != State.Accepted) throw new ArgumentException("Only accepted work can be archived by MCP.");
        return Change(item, revision, item with { Status = State.Archived });
    }

    public WorkItem Decide(WorkItem item, string decision, string feedback = "")
    {
        var next = decision switch
        {
            State.Done when item.Status == State.Running => item with { Status = State.Done },
            State.Accepted when item.Status == State.Done => item with { Status = State.Accepted },
            State.Archived => item with { Status = State.Archived },
            State.Running => item with { Status = State.Running, Feedback = feedback, NextAction = "", Evidence = "" },
            _ => throw new ArgumentException("Invalid review decision.")
        };
        return Change(item, item.Revision, next);
    }

    public void AcceptAll(IReadOnlyList<WorkItem> reviewed)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        var now = DateTimeOffset.UtcNow;
        foreach (var item in reviewed)
        {
            if (item.Status != State.Done) throw new ArgumentException("Only done cards can be accepted.");
            Write(db, item with { Status = State.Accepted, Revision = item.Revision + 1, Updated = now }, transaction);
        }
        transaction.Commit();
    }

    private static ArgumentException Conflict() => new("Item changed. Read its latest revision and feedback first.");

    WorkItem Change(WorkItem old, int revision, WorkItem next)
    {
        if (revision != old.Revision) throw Conflict();
        var now = DateTimeOffset.UtcNow;
        var doneAt = next.Status switch
        {
            State.Done when old.Status == State.Done => old.DoneAt ?? old.Updated,
            State.Done => now,
            State.Accepted or State.Archived => old.DoneAt,
            _ => null
        };
        return Write(next with { Revision = revision + 1, Updated = now, DoneAt = doneAt });
    }

    // The comparison and the write are one SQLite statement, including across MCP processes.
    WorkItem Write(WorkItem item)
    {
        using var db = Open();
        return Write(db, item);
    }

    static WorkItem Write(SqliteConnection db, WorkItem item, SqliteTransaction? transaction = null)
    {
        item = item.Validate();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = item.Revision == 1
            ? "INSERT INTO items(id, revision, status, updated, body) VALUES ($id,$rev,$status,$time,$body)"
            : "UPDATE items SET revision=$rev,status=$status,updated=$time,body=$body WHERE id=$id AND revision=$rev-1";
        command.Parameters.AddWithValue("$id", item.Id);
        command.Parameters.AddWithValue("$rev", item.Revision);
        command.Parameters.AddWithValue("$status", item.Status);
        command.Parameters.AddWithValue("$time", item.Updated.UtcTicks);
        command.Parameters.AddWithValue("$body", JsonSerializer.Serialize(item));
        if (command.ExecuteNonQuery() != 1) throw Conflict();
        return item;
    }
}
