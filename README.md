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
| `list_files` | optional `directory`, `offset` | Recursively list permitted project files, 100 per page |
| `read_file` | `name` | Strict UTF-8 text, at most 32 KiB |
| `create_file` | `name`, `content` | New file only, at most 32 KiB; existing files fail |

Use relative paths such as `rust/src/lib.rs`, `rust/Cargo.toml`, `dotnet/App/App.csproj` or `dotnet/App/Program.cs`. Creating a file also creates its parent folders. C#, Rust, Python, Go, JavaScript/TypeScript, C/C++, web assets, Markdown and common text manifests are supported. Dot-prefixed entries and bin, obj, target and node_modules directories are excluded. Existing files can be changed through an edit proposal. Existing links and junctions along the directory path are rejected. This is a demo for a trusted local Windows user, not isolation against malicious processes running under that same user: another local process could change filesystem links between validation and opening a file. Do not place hard links or sensitive data in the demo folder.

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

This standalone server does not use the harness, policy engine, workflow approvals or execution evidence. The model would be able to request the advertised tools inside the fixed demo scope. Adding the existing governed controller is a separate integration step; this prototype does not establish the full zero-authority architecture.

SDK transport reference: https://csharp.sdk.modelcontextprotocol.io/v2/concepts/transports/transports.html

For the private tunnel setup, see [Connect to ChatGPT](CHATGPT-CONNECTION.md). The launcher requires your provisioned tunnel and the official Windows tunnel client; no tunnel is started automatically.

## Review and apply an edit

Read the file with `read_file(name, includeVersion=true)`. Pass its version, an exact passage and the replacement to `propose_replacement`. The passage must occur exactly once. For whole-file changes the original `propose_edit` tool also works. The diff shows the changed region with up to two surrounding lines on each side.

Review the diff, then call `apply_edit(proposalId)`. The server checks the source hash and uses a staged file to replace the existing file. Edit proposals and applied receipts are stored in memory for ten minutes. Repeating an applied ID during that window returns its original receipt. All clients with tool access can request an apply. Configure write confirmation in your client if each write needs human review.

For a stale-file test, preview a replacement, save a different edit in Notepad, then try to apply the original proposal. Read again and generate a fresh preview after the rejection.
