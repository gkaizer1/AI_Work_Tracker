namespace AIWorkTracker;

public static class State
{
    public const string Running = "in_flight", Input = "needs_you", Blocked = "blocked",
        Done = "done", Accepted = "accepted", Archived = "archived";

    public static bool Active(string value) => value is Running or Input or Blocked or Done;
}

public sealed record Subitem(string Id, string Title, bool Done);

public sealed record WorkItem(string Id, int Revision, string Title, string Status,
    string Summary, string NextAction, string Evidence, string Link, string Feedback,
    DateTimeOffset Created, DateTimeOffset Updated, string Project = "", DateTimeOffset? DoneAt = null)
{
    public Subitem[] Subitems { get; init; } = [];

    public static readonly TimeSpan DoneLifetime = TimeSpan.FromMinutes(1);
    public TimeSpan Remaining(DateTimeOffset now) =>
        TimeSpan.FromTicks(Math.Clamp((DoneAt ?? Updated).UtcTicks + DoneLifetime.Ticks - now.UtcTicks, 0, DoneLifetime.Ticks));

    public WorkItem Validate()
    {
        static string Clean(string? value, string name, int max)
        {
            value = value?.Trim() ?? "";
            if (value.Length > max || value.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')))
                throw new ArgumentException($"Invalid {name}. Use at most {max} characters without control codes.");
            return value;
        }

        var title = Clean(Title, "title", 120);
        if (title.Length == 0 || title.IndexOfAny(['\r','\n','\t']) >= 0)
            throw new ArgumentException("Enter a single-line title.");
        var link = Clean(Link, "link", 2048);
        if (link.Length > 0 && !ValidLink(link))
            throw new ArgumentException("Use HTTPS, codex://threads/<UUID> or claude://claude.ai/chat/<UUID>.");
        return this with
        {
            Title = title, Link = link, Project = Clean(Project, "project", 64).ReplaceLineEndings(" "), Summary = Clean(Summary, "summary", 1000),
            NextAction = Clean(NextAction, "next action", 600),
            Evidence = Clean(Evidence, "evidence", 2000), Feedback = Clean(Feedback, "feedback", 1000)
        };
    }

    public static bool ValidLink(string link)
    {
        if (link.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.IsWellFormedOriginalString()
                && uri.UserInfo.Length == 0 && uri.Host.Length > 0;
        // Permit only navigation to an existing chat. Never launch commands, files or new prompts.
        const string codex = "codex://threads/", claude = "claude://claude.ai/chat/";
        var prefix = link.StartsWith(codex, StringComparison.Ordinal) ? codex : claude;
        return link.StartsWith(prefix, StringComparison.Ordinal) && link.Length == prefix.Length + 36
            && Guid.TryParseExact(link.AsSpan(prefix.Length), "D", out _);
    }
}
