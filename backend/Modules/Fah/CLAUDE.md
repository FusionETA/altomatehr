# Modules/Fah — context for Claude

FAH ("Friendly AltomateHR") is the assistant admins chat with inside the app.

- **Instructions**: the `Persona` text in `FahService.cs`. It lists the menu
  and screens by name, so it has to follow every rename in
  `frontend/src/features/admin/lib/nav.ts`.
- **Tools** come from the MCP server (separate repo: `AltomatehrMCP`,
  `src/tools/*.ts`). FAH offers only the ones on the allow-list in
  `FahTools.cs`; its keys may write only what
  `Modules/ApiKeys/ActingKeyWriteAllowlistMiddleware.cs` lets through.
- **Not through MCP**: imports, company changes and announcements run inside
  AltomateHR itself (`FahImportService`, `FahCompanyChanges`, `FahAnnouncements`),
  so they are not in `FahTools.cs` or the MCP repo.
- **Changes need Confirm**: a write is previewed first and only made when the
  admin presses Confirm on the card. No chat text can make it happen.

The `fah-check` agent (`.claude/agents/fah-check.md`) keeps FAH in step with
the app before each merge to main. It reads everything after the bookmark
below and moves it when done.

fah-check bookmark: 06e1fde
