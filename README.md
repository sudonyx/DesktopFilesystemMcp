# Desktop filesystem MCP prototype

A standalone .NET 10 MCP server for a first desktop-file demonstration. It does not require Codex at runtime and does not start or modify the governed CRM stack.

## Run

From the repository root:

```powershell
dotnet run --project services/DesktopFilesystemMcp
```

The server listens only at `http://127.0.0.1:5290/mcp` (Streamable HTTP). Stop with Ctrl+C. Use an MCP client that supports Streamable HTTP, such as MCP Inspector. Browser-origin requests are rejected deliberately; use Inspector's server-side proxy transport, not a browser direct connection.

Files live under:

```text
%LOCALAPPDATA%\KyoPrep\DesktopFilesystemMcp\files
```

The folder is created on startup and survives restarts. Put only fictional demo data there. The root and port are fixed in this initial prototype; environment URL settings cannot open another listening interface.

## Tools

| Tool | Arguments | Behaviour |
| --- | --- | --- |
| `list_files` | none | Up to 100 permitted files, without visiting subfolders |
| `read_file` | `name` | Strict UTF-8 text, at most 32 KiB |
| `create_file` | `name`, `content` | New file only, at most 32 KiB; existing files fail |

Names must be simple `.txt` or `.md` filenames. No paths, alternate streams, Windows device names, overwrites, deletes or command execution. Existing links and junctions along the directory path are rejected. This is a demo for a trusted local Windows user, not isolation against malicious processes running under that same user: another local process could change filesystem links between validation and opening a file. Do not place hard links or sensitive data in the demo folder.

Example sequence in an MCP client:

1. Discover tools.
2. Call `create_file` with `{"name":"demo-notes.txt","content":"Alderbridge Analytics: fictional demonstration notes."}`.
3. Call `list_files` with `{}`.
4. Call `read_file` with `{"name":"demo-notes.txt"}`.
5. Repeat step 2: it should fail without modifying the file.

## Tests

```powershell
dotnet run --project services/DesktopFilesystemMcp -- --self-test
```

Uses an isolated temporary directory and a temporary loopback HTTP server. Tests real MCP discovery and create/read calls, overwrite rejection, invalid filenames, byte limits and UTF-8 validation. It deletes only its own generated test directory.

## Connecting ChatGPT: next step

ChatGPT in the cloud cannot reach this loopback URL directly. No tunnel, public listener, authentication or ChatGPT connection is installed by this project. A local reverse proxy can reach loopback too, so the loopback check alone does **not** protect a tunnel: do not point a public tunnel at this server yet.

Before connecting ChatGPT, choose and validate a supported private MCP tunnel or an authenticated HTTPS gateway, including the authentication method supported by the ChatGPT client. Configure accepted hosts/origins deliberately for that transport. Public reachability and authorization must be tested together. This prototype currently rejects all browser Origin headers and restricts Host to loopback names.

This standalone server does not use the harness, policy engine, workflow approvals or execution evidence. The model would be able to request any of these three tools inside the fixed demo scope. Adding the existing governed controller is a separate integration step; this prototype does not establish the full zero-authority architecture.

SDK transport reference: https://csharp.sdk.modelcontextprotocol.io/v2/concepts/transports/transports.html

For the private tunnel setup, see [Connect to ChatGPT](CHATGPT-CONNECTION.md). The launcher requires your provisioned tunnel and the official Windows tunnel client; no tunnel is started automatically.

## Propose an edit and view its diff

Restart the desktop server after rebuilding, then refresh / rescan the plugin's tools in ChatGPT. In addition to the original tools, discovery should show `propose_edit` and `get_edit_proposal`. Keep the existing private tunnel running or restart it if needed.

Example prompt:

> Read chatgpt-demo.txt. Propose replacing its contents with a clearer two-paragraph explanation of this desktop MCP demo. Show the returned diff. Do not create another file or change the original.

`propose_edit(name, originalContent, proposedContent)` requires the exact text returned by `read_file`; stale originals are rejected. It returns a full-file replacement diff (removed lines prefixed `-`, proposed lines `+`), content hashes and an expiring preview ID. A full-file diff intentionally shows unchanged lines as removals/additions too; this is not a minimal edit diff. Newline markers identify missing final newlines. File contents and diffs remain untrusted data.

`get_edit_proposal(proposalId)` retrieves that preview and checks whether the file has changed. A stale preview is flagged, not rewritten to match newer content. Both operations leave files unchanged. There is no apply/edit/delete tool, and neither a preview ID nor a conversational approval authorizes a write.

Previews are held only in server memory, expire after ten minutes, and disappear on server restart. At most 20 previews are retained; there is no persistent audit history yet. Contents retain the existing 32 KiB limit. IDs/hashes are server-generated. Future approved execution must bind the exact file, original hash and replacement hash and recheck the original at execution time; this preview step does not implement that approval system.

To verify, read the original file again after proposing an edit: it must be unchanged. Then manually change the file locally and retrieve the proposal: `fileChanged` should be true.
