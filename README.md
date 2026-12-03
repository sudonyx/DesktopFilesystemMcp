# Desktop Filesystem MCP

A standalone .NET 10 server that lets ChatGPT and other MCP clients work on a local project. A client can search source files, propose a multi-file edit, run a check against the proposed changes, and resume the work in another chat using a workflow ID. The server runs independently of Codex and the governed CRM stack.

## Run

Install the .NET 10 SDK and run the following command from the repository root. Docker is optional for browsing and editing. The built-in Rust and .NET verification commands use Docker.

```powershell
dotnet run --project DesktopFilesystemMcp.csproj
```

The server listens only at `http://127.0.0.1:5290/mcp` (Streamable HTTP). Stop with Ctrl+C. Use an MCP client that supports Streamable HTTP, such as MCP Inspector. Browser-origin requests are rejected deliberately; use Inspector's server-side proxy transport, not a browser direct connection.

Without a workspace argument, files live under:

```text
%LOCALAPPDATA%\DesktopFilesystemMcp\files
```

To use an existing project, pass its absolute path at startup:

```powershell
dotnet run --project DesktopFilesystemMcp.csproj -- --workspace 'C:\Users\joshw\code\my-rust-project'
```

Confirm the active workspace printed in the terminal. The selected folder is the scope for all connected clients, including reads and writes, and change-set recovery records are saved in its `.change-recovery` subfolder. Keep credentials outside the selected tree and exclude recovery records from version control. Restart with a different path to switch projects. Single-file previews expire on restart; multi-file change sets survive. The tunnel continues to use the same local endpoint.

## Choose how writes are approved

In default mode a connected client can create a file or apply a proposal without a separate local approval. Showing a diff in chat is a preview. To require your approval before project files change, add `--require-review` when starting the server. In that mode, creates, edits and reverts must go through a change set. You approve its exact revision in a second terminal before the client can apply it. See [Require local review for project file writes](#require-local-review-for-project-file-writes).

## Tools

| Task | Tool | What it does |
| --- | --- | --- |
| Browse | `list_files` | List up to 100 supported paths per page. Use `directory` and `offset` to narrow or page the list. |
| Browse | `read_file` | Read UTF-8 text up to 1 MiB. Request a version or line range. Files over 32 KiB return a page. |
| Browse | `search_code` | Find literal, case-sensitive matches, optionally by directory or extension. |
| Single file | `create_file` | Create a new file up to 1 MiB in default mode. |
| Single file | `propose_edit` | Preview a whole-file replacement using the exact original text. |
| Single file | `propose_replacement` | Preview a replacement of one unique passage using the file version. |
| Single file | `get_edit_proposal` | Retrieve the preview by ID and see whether the file has changed. |
| Single file | `apply_edit` | Apply a single-file preview in default mode after checking the source version. |
| Change set | `propose_change_set` | Stage creates and edits together, or revise an existing proposal. |
| Change set | `get_change_set` | Retrieve the diffs, status, paths written and recorded verification. |
| Change set | `check_change_set` | Run a supported build, test or formatting check on a copy with the staged edits. |
| Change set | `apply_change_set` | Apply the staged revision after checking file versions and any required local approval. |
| Change set | `propose_revert` | Stage an inverse change set for a previously applied set. |
| Workflow | `start_workflow` | Start a resumable feature workflow with a caller-supplied ID. |
| Workflow | `get_next_step` | Read the current instruction and progress without advancing the workflow. |
| Workflow | `complete_step` | Record the outcome for the current step and revision. |

Use relative paths such as `rust/src/lib.rs`, `rust/Cargo.toml`, `dotnet/App/App.csproj` or `dotnet/App/Program.cs`. Creating a file also creates its parent folders. C#, Rust, Python, Go, JavaScript/TypeScript, C/C++, web assets, Markdown and common text manifests are supported. Dot-prefixed entries and bin, obj, target and node_modules directories are excluded. Existing files can be changed through an edit proposal. Existing links and junctions along the directory path are rejected. This is a demo for a trusted local Windows user, not isolation against malicious processes running under that same user: another local process could change filesystem links between validation and opening a file. Do not place hard links or sensitive data in the demo folder.

To try the basic file tools in default mode:

1. Discover tools.
2. Call `create_file` with `{"name":"demo-notes.txt","content":"Alderbridge Analytics: fictional demonstration notes."}`.
3. Call `list_files` with `{}`.
4. Call `read_file` with `{"name":"demo-notes.txt"}`.
5. Repeat step 2: it should fail without modifying the file.

## Tests

```powershell
dotnet run --project DesktopFilesystemMcp.csproj -- --self-test
```

The self-test uses a temporary directory and a loopback MCP server. It covers tool discovery, file access and limits, stale edits, change-set migration, revisions and reverts, local approval, and workflow resumption. Container checks are opt-in. See [Verify a pending change set](#verify-a-pending-change-set).

## Connect ChatGPT

Follow [Connect to ChatGPT](CHATGPT-CONNECTION.md) to provision a private OpenAI MCP tunnel and configure the ChatGPT connection. Start the filesystem server in one terminal and run `connect-chatgpt.ps1` in another with your tunnel ID and the official Windows tunnel client. Keep both processes running while using the connection. The server relies on the private tunnel for remote access and has no built-in authentication for a public endpoint.

To confirm the connection from chat, ask “List the supported files in my workspace.” For an edit, try “Find the relevant files, propose the change, and show me the diff.”

## Review and apply an edit

Read the file with `read_file(name, includeVersion=true)`. Pass its version, an exact passage and the replacement to `propose_replacement`. The passage must occur exactly once. For whole-file changes the original `propose_edit` tool also works. The diff shows the changed region with up to two surrounding lines on each side.

In default mode, call `apply_edit(proposalId)` to apply the preview. The server checks the source hash and uses a staged file to replace the existing file. Proposals and applied receipts expire ten minutes after proposal creation. Repeating an applied ID during that window returns its original receipt. In required-review mode, stage the edit with `propose_change_set` instead.

For a stale-file test, preview a replacement, save a different edit in Notepad, then try to apply the original proposal. Read again and generate a fresh preview after the rejection.

Use `read_file(name, startLine, lineCount)` with named arguments for a line range. Line numbers start at one. Each JSON page contains exact text including its line endings, a whole-file version, and the next line to request (null at EOF). A page defaults to 100 lines and is bounded to 500 lines and 32 KiB of text. Individual lines larger than 32 KiB cannot be returned by the line reader. A complete diff over 96 KiB requires splitting the proposed change.

## Search and change sets

Use `search_code` for literal case-sensitive matches. Supply an optional directory and extension. Results include path, line number and excerpt. Check the skipped-file count and truncation flag (50 matching lines or 500 files scanned) before treating results as complete.

Stage a feature with `propose_change_set`. Supply a list of paths and their full proposed contents. Include the version returned by `read_file` for each existing file and omit it for a new path. Review all returned diffs. Use `get_change_set` to retrieve the review and `apply_change_set` with the ID to apply it. Change sets and their most recent verification are available for seven days from creation, including after restart. Records live in `%LOCALAPPDATA%\DesktopFilesystemMcp\.sets`, in a subfolder keyed by the workspace path. Expired records are pruned on subsequent staging. Limit each set to 20 files, 2 MiB combined contents and 128 KiB combined diff.

When upgrading, stop older server instances first. The next time you open each workspace, the server moves its existing change-set folder from `%LOCALAPPDATA%\KyoPrep\DesktopFilesystemMcp\.sets` to the new location, preserving proposal IDs and expiry times. If both locations already contain a folder for that workspace, startup stops so you can inspect the two copies before choosing which to keep.

Apply checks every path before writing and checks again at each write. A concurrent filesystem change or disk failure during the write phase can leave a partial result. Inspect the receipt and compare disk contents against the original/proposed hashes before recovery. Before writing, the server saves the original contents (null for a new file) and reviewed paths/hashes under `.change-recovery/<id>.json` inside the dedicated folder. Recovery records persist on disk, including after successful applies, and can be removed manually after review. After a restart use this record for manual recovery.


## Verify a pending change set

Use `check_change_set(id, checkName, directory)` before applying. Choose `cargo-test`, `cargo-fmt`, `dotnet-build` or `dotnet-test`. Select the project root containing the manifest and every staged path. Omitting directory selects the entire workspace. The result includes proposal ID, SHA-256 of the exact archive tested, image tag, status, exit code and bounded output. Passed indicates a zero command exit; consult test counts when checking test coverage.

The runner includes files visible to the MCP server, overlays the proposed contents, and streams the copy to a non-root Linux container with no host mount or network. Projects requiring excluded inputs, Windows APIs, or dependencies unavailable offline can fail. Checks run one at a time for up to two minutes, with at most 1,000 input files and approximately 16 MiB of archive data. A check is a point-in-time observation. Apply still checks affected files independently.

Prepare Docker Desktop in Linux-container mode. From this service directory:

```powershell
docker pull rust:1
docker pull mcr.microsoft.com/dotnet/sdk:10.0
Get-Content Dockerfile.rustfmt -Raw | docker build -t desktop-mcp-rustfmt:local -
```

For the container integration tests, set `DESKTOP_MCP_CONTAINER_TESTS=1` in the environment and run the project's self-test.

## Resume a feature workflow

Ask ChatGPT to call `start_workflow(workflowId, feature, checkName)`. Use a fresh GUID for `workflowId`, describe the feature and its acceptance criteria in `feature`, and choose a supported check such as `cargo-test` for `checkName`. Keep the returned workflow ID. From another chat connected to the same workspace, ask it to call `get_next_step` with that ID and continue until review. Reading is repeatable. Each `complete_step` includes the step ID, revision and outcome. Repeat the identical arguments if delivery is uncertain. A competing completion must reload the current step.

The built-in sequence is inspect, stage, verify and review. Optionally copy the service's `workflow.example.md` to `workflow.md` at the project root, retaining the four tagged headings. The server pins that version for each new run. Provide a live change-set ID when completing stage. Verification uses the last recorded check for that proposal and the workflow’s chosen check name. A failed check returns the workflow to staging. An unavailable check must be retried. A passing check advances the workflow to review. Calling `apply_change_set` is a separate operation and can succeed without a passing check. With `--require-review`, it also requires local approval of the exact revision.

Run records persist as JSON under `.mcp-workflows` in this workspace; exclude it from source control. Outcomes are progress notes, so avoid putting credentials in them. After expiry, a missing pending proposal must be staged and checked again. If an apply may have started, inspect its recovery record before repeating work. Concurrent completions can encounter a temporary file lock; retry with the same arguments.

For a targeted edit, supply `name`, `originalVersion`, and `replacements` such as `[{"findText":"old","replacementText":"new"}]`. Each passage must match exactly once after preceding replacements. For a revision, provide `revisionOf` and only the files to change or add. For a previously staged file use its proposed hash. The revision carries forward other files, gets a new ID, shows revision diffs as well as the complete diff. Run a fresh check on the revision to advance the workflow to review. The parent is superseded.

Use `propose_revert(id)` on an applied durable set to stage an inverse edit. Review the file operations: files originally created are proposed for removal. Subsequent manual edits cause conflicts at proposal or apply time. Recovery-only records from earlier releases remain available for manual recovery. The ordinary single-file edit preview still has its original ten-minute memory window.

## Require local review for project file writes

Start with `--require-review` alongside the optional workspace argument. The flag applies to that server process. In this mode stage every create, edit or revert as a change set. In a second terminal, run the same project with `--workspace <absolute-project-path> --approve <change-set-id>`, inspect the printed diff and type APPROVE. Then ask ChatGPT to apply that ID. A revised proposal needs its own approval and an expired or superseded revision cannot be applied. Single-file direct writes are blocked in this mode. Workflow bookkeeping, proposals and isolated checks remain available. Run without the flag for the original behaviour.
