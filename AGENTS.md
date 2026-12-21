# AI Work Tracker

When the `ai_work_tracker` MCP server is connected, maintain one card per deliverable in the **AI Work Tracker** project. Check for a matching card before creating one and reuse it for follow-ups. Include the session link when available. Use the latest revision for updates and reread feedback on conflicts. Mark finished work `done` with verification evidence. See the [MCP tools](README.md#mcp-tools).

Run `dotnet run --project Checks -c Release -- dist/preview` to test against an isolated board. After major desktop changes, run `.\Build.ps1 -Restart` and verify that the published app is responding. Preserve the user's board and window settings.
