using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using AIWorkTracker;

var tools = new BoardTools(new WorkStore());
if (args.Length > 0)
{
    await ReadApi.Run(args, tools);
    return;
}

var options = new McpServerOptions
{
    ServerInfo = new() { Name = "ai-work-tracker", Version = "1.0.0" },
    ServerInstructions = "Track one card per work item. Preserve its ID and revision. Check feedback on resume. Report done with evidence, leaving acceptance to the user.",
    ToolCollection =
    [
        McpServerTool.Create(tools.Create), McpServerTool.Create(tools.Get),
        McpServerTool.Create(tools.List), McpServerTool.Create(tools.Update),
        McpServerTool.Create(tools.Subitem), McpServerTool.Create(tools.Archive)
    ]
};
await using var server = McpServer.Create(new StdioServerTransport(options), options);
await server.RunAsync();

sealed class BoardTools(WorkStore store)
{
    static T Run<T>(Func<T> action)
    {
        try { return action(); }
        catch (ArgumentException ex) { throw new McpException(ex.Message); }
    }

    [McpServerTool(Name = "work_create", Destructive = false, OpenWorld = false)]
    [Description("Create one in-flight card. Supply the project name and the current chat link when known. Reuse its ID for subsequent updates. Optional link is HTTPS, codex://threads/<UUID> or claude://claude.ai/chat/<UUID>.")]
    public WorkItem Create(string title, string summary = "", string link = "", string project = "") =>
        Run(() => store.Create(title, summary, link, project));

    [McpServerTool(Name = "work_get", ReadOnly = true, OpenWorld = false)]
    [Description("Read one card including current revision, user feedback, evidence and link.")]
    public WorkItem Get(string id) => Run(() => store.Get(id));

    [McpServerTool(Name = "work_list", ReadOnly = true, OpenWorld = false)]
    [Description("List newest cards first. Filter by active (default), in_flight, blocked, needs_you, done, accepted, archived, history or all. Limit 1-100.")]
    public List<WorkItem> List(string filter = "active", int limit = 30, int offset = 0) =>
        Run(() => limit > 100 ? throw new ArgumentException("Limit cannot exceed 100.") : store.List(filter, limit, offset));

    [McpServerTool(Name = "work_update", OpenWorld = false)]
    [Description("Replace progress on an active card using its latest revision. Status must be in_flight, needs_you, blocked or done. Include nextAction for questions/blockers. Supply evidence for review. Omitted nextAction and evidence clear previous values. Project, title and link are preserved unless supplied.")]
    public WorkItem Update(string id, int revision, string status, string summary,
        string nextAction = "", string evidence = "", string? link = null, string? title = null, string? project = null) =>
        Run(() => store.Report(id, revision, status, summary, nextAction, evidence, link, title, project));

    [McpServerTool(Name = "work_subitem", OpenWorld = false)]
    [Description("Edit a checklist on an active card using its revision. For action add supply title. For complete, reopen or remove supply subitemId. Returns the updated card and revision. Parent status is unchanged.")]
    public WorkItem Subitem(string id, int revision, string action, string title = "", string subitemId = "") =>
        Run(() => store.EditSubitem(id, revision, action, title, subitemId));

    [McpServerTool(Name = "work_archive", OpenWorld = false)]
    [Description("Archive an already accepted item in history. Cannot accept, dismiss or remove active cards.")]
    public WorkItem Archive(string id, int revision) => Run(() => store.ArchiveAccepted(id, revision));
}
