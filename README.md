# NodeGraph

Build and run node-based workflows, written in C#: typed nodes defined with attributes, item-based data flow, schedules, webhooks and plugins. It comes as two apps on one shared runtime:

- **NodeGraph Desktop** (`src/NodeGraph.Desktop`): a native editor. Everything runs inside the app.
- **NodeGraph Server** (`src/NodeGraph.Server`): a web server with a REST API and a browser-based editor (`web/`), for a machine you reach over the network.

Design: [docs/design/01-contracts.md](docs/design/01-contracts.md)

Plugins (SSH, LLM Chat, Read/Write File, yt-dlp and more) live in their own repository, [nodegraph-plugins](https://github.com/jerhemy/nodegraph-plugins), and are installed from the app's **Plugins → Browse**.

## Layout

| Path | What |
|---|---|
| `src/NodeGraph.Desktop` | The desktop app: a native editor (Avalonia) with the canvas, palette, inspector and run results. Runs NodeGraph in-process. |
| `src/NodeGraph.Server` | The web server: the REST API (`/api/...`) over `NodeGraphService`, and it serves the web editor. |
| `web/` | The web editor (React + Vite), served by `NodeGraph.Server`. |
| `src/NodeGraph.Runtime` | NodeGraph's runtime, shared by both apps: `NodeGraphHost` (builds everything), `NodeGraphService` (workflows, runs, activation, dashboard, credentials, plugins), JSON file storage, the plugin manager and the webhook listener. |
| `src/NodeGraph.Abstractions` | Node SDK: attributes, `NodeBase`/`TriggerBase`, items, descriptors. Ships the source generator. |
| `src/NodeGraph.Abstractions.Generators` | Source generator: descriptors, port properties, item binding, `DN0001`–`DN0009` diagnostics. |
| `src/NodeGraph.Nodes.Core` | Built-in nodes (triggers, If/Merge/Wait/Stop and Error, item shaping and sorting, JSON tools, Hash/Encode, HTTP Request, Template). |
| `src/NodeGraph.Workflows` | Workflow definition model, node type registry, validator. |
| `src/NodeGraph.Engine` | Executor, `{{ }}` expressions, run service, cron scheduler, node dispatcher. |
| `plugins/` | The plugins folder when running from source (not in git): plugins you install or write land here. |
| `tools/` | `gen-icons.mjs` regenerates the app's icons from Lucide (`cd tools; npm install; node gen-icons.mjs`). |

## Run it

Requirements: the [.NET 10 SDK](https://dot.net) (not just the runtime: NodeGraph compiles plugins itself).

Desktop app:

```powershell
dotnet run --project src/NodeGraph.Desktop
```

Web server (also needs Node.js to build the editor), then open http://localhost:5180:

```powershell
cd web; npm ci; npm run build; cd ..
dotnet run --project src/NodeGraph.Server --launch-profile http
```

While working on the editor, run `npm run dev` in `web/` as well and open http://localhost:5173 instead: Vite reloads on save and proxies `/api` and `/hooks` to the server.

Web server in Docker (needs only Docker; the image builds the editor and the server itself), then open http://localhost:5180:

```powershell
docker compose up -d --build
```

- **Data** lives in two volumes: `nodegraph-data` (`/data`: workflows, runs, credentials and their keys, plugin builds and their NuGet packages) and `nodegraph-plugins` (`/plugins`), which holds the plugins you install from *Plugins → Browse* or write yourself. File nodes put relative paths in `/data/files` (`NodeGraph__FilesPath`), as the app's own folder isn't writable.
- **Only this computer** can reach it by default, because NodeGraph has no sign-in and anyone who can open it can run workflows and write plugins. To open it to a network you trust, put `NODEGRAPH_BIND=0.0.0.0` in a `.env` file next to `compose.yaml`. `NODEGRAPH_PORT` changes the port, `TZ` the container's timezone.
- **Editing plugins on the host:** replace the `nodegraph-plugins` volume with a folder, e.g. `./plugins:/plugins` (see `compose.yaml`).
- The image is the .NET SDK, not just the runtime, because NodeGraph compiles plugins itself, plus `xz-utils` so it can unpack `.tar.xz` tool downloads. It runs as an unprivileged user (uid 1654).

Both apps listen on port 5180 for webhooks (the desktop app falls back to a free port when 5180 is taken).

**Where data lives:**
- Running from source, **both apps** use the repository's `src/NodeGraph.Server/data` and `plugins/`. Don't run both at once against it: each would run the active workflows' schedules.
- The **released web server** uses `data/` and `plugins/` in the folder it runs from.
- The **released desktop app** uses a per-user folder: `%LOCALAPPDATA%\NodeGraph` on Windows, `~/.local/share/NodeGraph` on Linux, `~/Library/Application Support/NodeGraph` on macOS, holding `data/` and `plugins/`.
- Override either with the environment variables `NodeGraph__DataPath` and `NodeGraph__PluginsPath`, or put settings in a JSON file and point `NODEGRAPH_SETTINGS` at it, e.g. `{ "Urls": "http://0.0.0.0:8080" }`.

Hover over the status text in the toolbar to see which data folder is in use.

## Running workflows

- **Manual:** *Run* (Ctrl+Enter) runs the editor's current state, saved or not. *Run to here* on a selected node runs only that node and what it depends on. Node cards show their status and how many items each output produced, and wires show how many items passed through. Select a node to see its output, input and logs.
- **Schedule:** switch the workflow on with *Active* on the Dashboard (or tick *Active* in the editor's workflow panel and save). Schedule triggers then fire on their cron (5 fields, or 6 with seconds; IANA timezone).
- **Webhook:** an *active*, saved workflow with a Webhook trigger answers at `http://<this computer>:5180/hooks/{workflowId}/{path}`; the workflow panel shows the full address. The request becomes one item: `{ method, path, query, headers, body }`. With *Respond: when finished* the response is the workflow's result (see below); a workflow without a *Workflow Output* node responds with the output of the node that finished last. This is the only thing NodeGraph listens for on the network. If port 5180 is taken, webhooks only work on this computer and the status bar says so.
- **From another program:** `POST /api/workflows/{id}/runs` (body `{ "payload": … }`, optional) starts a run and returns `{ runId }` straight away. Add `"ifRevision": 7` to run it only if the saved workflow is still at that revision (otherwise 409 with `currentRevision`, and nothing runs). `GET /api/runs/{runId}/result` returns `{ runId, status, result, error }`; add `?wait=30` to hold the request until the run finishes or 30 seconds pass (at most 120), then check `status`. `GET /api/runs/{runId}` has the full record, with every node's items and logs.
- **Plugin triggers:** a trigger from a plugin (the Slack plugin's *Slack Message*, for example) runs for as long as its workflow is *active*: NodeGraph starts its loop when you activate the workflow, and stops it when you deactivate or delete the workflow. It restarts the loop when you change the trigger's settings or credential, or when its plugin is updated. Other edits leave it running, and new runs use the saved workflow. A trigger that fails is restarted after 5 seconds, then up to every 5 minutes; the log says why. These runs show as *trigger* runs.

### Getting results back

Put a **Workflow Output** node (under *Flow*) where the workflow's answer is. What reaches it becomes the run's `result`: one item as itself, several as a list, or always a list with *Always a list* on. It passes the items on, so it needn't be the last node. Several Workflow Output nodes (on different branches of an *If*, say) join their items in the order they finish. A run that fails has no result. The result is kept even when the workflow doesn't save execution data. A plugin can be told of every run's result as it finishes: see [Run listeners](#run-listeners).

### Keeping it running

Schedules and webhooks run while NodeGraph runs, so it lives in the **system tray** (the menu bar on macOS). The first time you close the window, NodeGraph asks whether to keep running there or quit, and remembers. The tray icon's menu has *Open NodeGraph*, *Dashboard*, how many workflows are active and when the next one runs, *Keep running when the window is closed* (to change your answer), *Start NodeGraph when you sign in*, and *Quit NodeGraph*, which stops schedules, webhooks and any running workflows. Unsaved edits stay in the hidden window; quitting asks about them.

Only one NodeGraph runs per data folder, so schedules never fire twice: opening NodeGraph again brings the running one's window back. That's also the way back on Linux desktops that don't show tray icons (GNOME without the AppIndicator extension).

**Start NodeGraph when you sign in** (in the tray menu) starts it in the tray, without opening the window, so schedules keep running after a restart. It also turns on keeping NodeGraph running when the window is closed. It uses each system's own per-user startup list, so it needs no admin rights, and it shows up there where you can also turn it off:

| System | Entry |
|---|---|
| Windows | `NodeGraph` under `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`; listed in Task Manager's *Startup apps* |
| macOS | `~/Library/LaunchAgents/app.nodegraph.plist` |
| Linux | `~/.config/autostart/nodegraph.desktop` (GNOME, KDE, XFCE, the Raspberry Pi desktop and others) |

The entry starts NodeGraph with `--minimized`. If you move or update NodeGraph, the entry follows the copy you open next.

### Dashboard

The **Dashboard** (NodeGraph's start page) lists every workflow with its triggers, an *Active* switch, its last run, a strip of recent runs (oldest on the left), and when it runs next, with totals across the top: active workflows, runs and failures in the last 24 hours, and how many workflows' last run failed. Search by name or trigger, or filter to active, inactive or failing workflows. Click a workflow to open it in the editor, or a run to show it on the canvas. *Run*, *Duplicate* and *Delete* are on each row. A workflow with problems can't be activated or run. The page refreshes every few seconds.

Expressions go in `{{ }}` and use a small JavaScript-like language: `$json`, `$('Node').item.json`, `.first()`, `.all()`, `$input`, `$itemIndex`, `$now`, `$workflow`, `$execution`, operators, ternaries, `?.`/`??`, arrow functions with `map`/`filter`/`reduce`, and string, `Math`, `JSON` and `Object` helpers. A template that is exactly one `{{ }}` block keeps its type (number, boolean, object); anything else becomes text.

### Export and import

A workflow travels to another NodeGraph as a file (`Name.workflow.json`). In the web editor: *Export* on a workflow's row or in its toolbar, *Export all* (or the ones your search and filter show) for a zip of files, and *Import* on the Workflows page, which takes files or such a zip.

- **What is in a file:** the graph (nodes, their settings and values, connections, the workflow's settings) and what it needs: every node type, with the plugin that provides it. **Not in it:** the workflow's id, whether it was active, any credential's id or secret (only each credential's kind and name), and no plugin code. Values you typed into a node (a URL, a header, a command) are exported as they are, so don't type a secret into a node: use a credential.
- **Importing** checks the file first: a node type that isn't installed is named with its plugin and the import is refused until you install it; each credential the workflow used is listed for you to pick one of yours (one with the same kind and name is suggested), or to pick later in the editor.
- **How it arrives:** always as a new workflow (never over an existing one; a taken name gets "(imported)"), always inactive, and marked *Imported* on the Workflows page and in the workflow's settings. The mark is set by the import and a save can't change or remove it. Read what its nodes do before you switch it on.
- **From another program:** `GET /api/workflows/{id}/export` (add `?download=true` for a file name), `GET /api/workflows/export?ids=a,b` (a zip), `POST /api/workflows/import/check` (the file as the body: what is missing and which credentials to pick; saves nothing), `POST /api/workflows/import` (`{ "file": …, "credentials": { "<node id>": { "<slot>": "<credential id>" } }, "name": …, "origin": { "kind": "draft", "by": "…", "note": "…" } }`; the last three optional), and `POST /api/workflows/import/unpack` (a zip as the body: its files, read and handed back). A program that hands over a workflow it wrote says so with `origin.kind` `draft`: it arrives the same way, marked as a draft by that program. A file's `extensions` object is for other programs' own additions; NodeGraph accepts and ignores it.

### Backup and restore

A backup is the whole install in one zip, made to bring the same NodeGraph back (after a move, a rebuild, a mistake). In the web editor: *Backup* on the Workflows page.

- **What is in it:** every workflow with its id and whether it was active, every credential **together with the keys that decrypt them** (`data/credentials`, `data/credentials.json`, `data/keys`), run history (optional), `plugin-approvals.json` and the plugins folder (what starts with a dot at its top, such as `.git`, is left out). The files folder (`NodeGraph:FilesPath`) is added only if you ask. **Not in it:** plugin builds, downloaded tools and NuGet packages, which are made again.
- **It holds secrets.** Whoever has the file has every saved secret, and run history records the data that went through the runs. The zip isn't encrypted: keep it where you would keep the passwords themselves.
- **A restore replaces, it doesn't merge.** The file is uploaded and checked first, and you are shown what it holds beside what is here; nothing has changed yet. When you confirm, NodeGraph restarts and puts the backup in place as it starts, before anything is read: runs that were going are stopped by the restart. What was here before is kept in `data/replaced-by-restore-<time>` (one such folder: the next restore deletes it). A backup made without run history leaves the run history that is here.
- **The restart:** in Docker the container comes back by itself (`restart: unless-stopped`). Run any other way, NodeGraph stops and you start it again. Plugins are built again on that first start, without asking for approval a second time, which takes a moment and needs the network.
- **Active workflows** come back active, so their schedules and triggers start again. Tick *Restore every workflow inactive* when the NodeGraph the backup came from is still running, or both would run them.
- **Windows:** there the keys are protected for the Windows user (DPAPI), so a backup made on Windows gives back its credentials only to that user on that computer. A backup made in Docker or on Linux works anywhere.
- **From another program:** `GET /api/backup` (`?runs=false` leaves run history out, `?files=true` adds the files folder), `POST /api/backup/restore` (the zip as the body, `Content-Type: application/zip`: checks and unpacks it, and answers with what it holds), `GET` and `DELETE /api/backup/restore` (the upload that is waiting; throw it away), and `POST /api/backup/restore/apply` (`{ "inactive": false, "restart": true }`, both optional; with `restart` false the restore happens whenever NodeGraph next starts).

### Editing

- **Add nodes** by dragging them from the palette onto the canvas, or by clicking one (it lands in the middle of the view). Search filters the palette; Enter adds the first match.
- **Connect** by dragging from an output dot to an input dot, or onto a node to use its first matching input. Links between types that don't fit are refused; ports that can't take the link fade while you drag. Square dots receive all items at once; round ones get one item at a time.
- **Pass on one field:** when you drop a wire on an input, the web editor asks what goes into it: the whole item, or one of its fields (`body.host`, `items[0].id`), listed with their values from the last run. Type a name to use a field that isn't listed. The wire shows the field; change it by double-clicking the wire, or in the inspector under the input. An output that doesn't fit an input as a whole can still be connected by picking a field. `$json` in the node's other inputs is still the whole item. A list goes in as one value: use *Split Out* to run once per entry. A required input whose field is missing fails the node and says which. The desktop editor shows and keeps the field, but can't set it yet.
- **Canvas:** drag empty space (or use the right or middle button) to pan, scroll to zoom, *F* to fit everything in view. Delete removes the selection; Ctrl+A selects everything; Ctrl/Shift-click adds to the selection.
- **Inspector:** a node's name, parameters, inline input values (a value, or a `{{ expression }}`), settings and notes. With nothing selected it shows the workflow's settings, its problems (click one to jump to the node) and its run history (click a run to show it on the canvas).
- Ctrl+S saves. Problems are checked as you edit; the toolbar shows the count.

### Node palette

The palette is a tree built from each node's `Category`. Use `/` for sub-folders: `Category = "Data/JSON"` puts a node under *Data → JSON*, and plugins do the same, so `Category = "AI/LLM"` files a plugin's node under *AI → LLM*. Folders show how many nodes they hold and can be collapsed. Searching opens every folder with a match, and also matches category names. Top-level folders come in the order Triggers, Flow, Items, Data, Text, Network, Files, AI; the others follow alphabetically.

### Working with JSON

Paths in the JSON nodes look like `customer.name`, `items[0].id`, `items[-1]` (last), `items[*].name` (every element), `meta.*` (every property) or `["key.with.dots"]`. A leading `$.` is allowed.

- **Parse JSON** (`json.parse`): text to data. Comments and trailing commas are accepted. Invalid text fails the node, or goes to the *Invalid* output.
- **To JSON Text** (`json.stringify`): data to text, indented or compact.
- **Keep / Remove Fields** (`json.fields`): trims data to the paths you list (one per line), keeping the objects and lists around them, or removes those paths. For example, `data[*].hostname` and `data[*].ip` keep only those two fields of every lease.
- **Get Value** (`json.get`): the value at a path. With a wildcard, take the first match, a list of matches, or one item per match. A path that matches nothing goes to *Missing*.
- **Read File** / **Write File** (plugins): load a `.json`, `.jsonl` or text file, trim it, and save the result or pass it on.

Other built-ins: **Sort** and **Remove Duplicates** (by field paths) under *Items*, **Stop and Error** under *Flow*, and **Hash / Encode** (SHA-256/512, SHA-1, MD5, HMAC-SHA256, Base64, URL, hex) under *Data → Encoding*.

### Run results

Each node's *Last run* section shows its status, time taken and attempts, its output items per port (as JSON), the items it received, and its log lines. Log lines come from two sources: the engine describes what it did (items received, how the node ran, the values its expressions produced for the first three items, retries, what it emitted, and why it was skipped or failed), and the node's own code logs through `context.Logger`. Runs are kept in `data/runs/`.

## Plugins

Nodes don't have to be built in. NodeGraph loads plugins from its plugins folder (see *Where data lives*). Each plugin loads in its own isolated load context, so a plugin's NuGet packages don't clash with NodeGraph's or with other plugins'.

**No restarts.** NodeGraph watches the plugins folder:
- **Add** a plugin, or approve its packages, and its nodes appear in the palette within a few seconds.
- **Save a change** and the new version replaces the old one's node types. Runs already in progress finish on the version they started with.
- **Delete** a plugin and its node types are removed. Workflows that use them then show the node as missing.

If a new version fails to build or load, the previous version keeps serving, and the Plugins page shows which version is running.

The **Plugins** page (in the toolbar) lists every installed plugin, by its title (or its file name without one), with its state (loaded, needs approval, building, failed), version, when it was built and loaded, the nodes it adds, its packages and what they bring in, its tools and whether they're downloaded, and any compile errors and warnings. *Open plugins folder* opens it in your file manager.

**Old versions are freed.** Each version loads into an unloadable context. When a version is replaced or removed, it's unloaded and freed from memory once nothing uses it, usually within a couple of seconds; then its build folder is deleted. A run that started on the old version keeps it alive until it finishes, and the log warns if one stays in memory for more than a minute. Freeing relies on System.Text.Json's cache-reset handler (the one hot reload uses); if a runtime ever lacks it, NodeGraph logs a warning at startup and old versions stay in memory until a restart.

**Single-file plugins** are one `.cs` file (a .NET 10 file-based app) that NodeGraph compiles itself. The directives at the top are the plugin's manifest:

```csharp
#:package NodeGraph.Abstractions@0.1.0   // the SDK version it was written for (provided by NodeGraph)
#:package SSH.NET@2026.0.0             // NuGet packages, exact versions
#:tool ffmpeg@7.1 linux-x64 https://example.com/ffmpeg-7.1-linux64.tar.xz sha256:<64 hex digits> ffmpeg-7.1-linux64/bin/ffmpeg
#:property Title=SSH Command               // the name lists show; the file name stays the plugin's id
#:property Version=0.1.0
#:property Description=Runs shell commands on remote machines over SSH.

using NodeGraph.Abstractions;

[Node("ssh.command", "SSH Command", Category = "Network")]
public sealed partial class SshCommandNode : NodeBase { /* … */ }
```

- **Approval first.** Nothing is downloaded until you approve a plugin's `#:package` and `#:tool` lines with *Approve & build* on the **Plugins** page, because restoring a package or running a tool can run code. Approvals live in `data/plugin-approvals.json`; edit it to allow package patterns such as `{ "id": "SSH.NET", "version": "2026.*" }`.
- **Tools** are programs a plugin runs, such as yt-dlp or ffmpeg. Each `#:tool` line pins one download: `#:tool <name>@<version> <platform> <https URL> sha256:<hash> [path inside the archive]`.
  - **Platforms:** one line per platform it's available for: `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `linux-musl-x64`, `linux-musl-arm64`, `osx-x64`, `osx-arm64`, or `any`. The server uses the line for its own platform; a tool with no line for it is listed as unavailable, and the plugin has to do without it.
  - **Checked:** a download whose SHA-256 doesn't match is deleted and the plugin isn't loaded. Approval is for that exact URL and hash, so changing either needs approving again.
  - **Unpacked:** `.zip`, `.tar.gz` and `.tar` archives are unpacked by NodeGraph; `.tar.xz` uses the system's `tar`. Anything else is kept as a single file under its own name. On Linux and macOS the program is marked executable.
  - **Isolated:** tools go in `data/plugin-tools/<plugin>/<tool>/<version>-<hash>/`, never on the PATH. A node finds its tool with `ToolPath("ffmpeg")`, which is null when there's no download for this platform; other code in the plugin can use `PluginTools.Find(assembly, name)`.
  - **Removed with the plugin:** deleting the plugin deletes its tools, and changing a tool's version deletes the old download once the new one is in use. A tool that's still running when its plugin is deleted is removed the next time NodeGraph starts.
  - **CLI builds:** the `dotnet` CLI doesn't know `#:tool`, so `dotnet build plugin.cs` stops at that line. NodeGraph and the IDE project skip it.
- **Built against NodeGraph's own SDK.** Plugins compile against the app's own `NodeGraph.Abstractions` and code generator, so a plugin can't drift from NodeGraph's types. A plugin written for an incompatible SDK version (another major version, or another minor version while on 0.x) is refused with a clear message.
- **Isolated builds.** Each plugin builds in `data/plugin-builds/<name>/`:
  - It ignores the MSBuild and NuGet settings of folders above it, and your user-level NuGet feeds.
  - It restores only from nuget.org, or the feeds in `NodeGraph:Plugins:PackageSources`.
  - It never downloads the AOT compiler package.
- **Locked and cached.** NuGet's lock file (`packages.lock.json`) records every resolved package with its hash. Later builds restore exactly those packages until the plugin's `#:package` lines change; *Rebuild* re-resolves them. Builds are cached by the file's contents, so a restart doesn't recompile.
- **Errors point at your file**, for example `ssh.cs:12:26 CS1061 …`, on the Plugins page, with the build output when that helps.
- **Requirements:** the .NET SDK, not just the runtime. A plugin is a single file: `#:project` and other SDKs aren't supported.

**Folder plugins** are still supported: a sub-folder holding the build output of a project with `EnableDynamicLoading`. Use one for plugins that need more than one file. NodeGraph loads a copy (in `data/plugin-builds/_folders/`), so you can overwrite the folder's files while it runs.

### Plugin repository

Plugins are shared through GitHub repositories, by default [jerhemy/nodegraph-plugins](https://github.com/jerhemy/nodegraph-plugins). Each top-level folder there is one plugin: its `<name>.cs` file and a `README.md`. **Plugins → Browse** (web and desktop) lists them with their version, summary (the README's first paragraph), packages and tools:

- **Search** matches every word against the name, description and README.
- **Install** copies the `.cs` file into your plugins folder, where it builds, or waits for approval if it has `#:package` or `#:tool` lines, like any other plugin. You confirm first: a plugin is code that runs inside NodeGraph.
- **Update** appears when the repository's file differs from yours. It replaces your copy, including your own changes to it.
- **More repositories:** `NodeGraph:Plugins:Repositories` is a list of `owner/name`, `owner/name@branch` or `https://github.com/...` addresses (environment variables `NodeGraph__Plugins__Repositories__0`, `__1` and so on). It replaces the default, so list it too if you want to keep it.
- **GitHub limits:** NodeGraph reads each repository with two GitHub API calls and caches the result for 10 minutes; files come from `raw.githubusercontent.com`. Without a token GitHub allows 60 API calls an hour per address. `NodeGraph:Plugins:GitHubToken` (a token that can read the repository) raises that and reaches private repositories.

What each plugin does is in its README there: SSH Command, LLM Chat (OpenAI-compatible endpoints), Read File and Write File, and yt-dlp (video and audio downloads; its tools are yt-dlp, ffmpeg and Deno).

### Writing plugins

**In the app.** *New plugin* on the Plugins page (desktop and web) starts from a working template; *Edit* opens an existing single-file plugin. The editor checks the code as you type against this NodeGraph's own SDK and node generator, so it knows `NodeGraph.Abstractions`, the generated port properties and the `DN` diagnostics without a build:

- **Errors and warnings** are underlined, and listed under the editor with links to their lines. Problems only the build finds (package restore, for example) are listed there too.
- **Completion** as you type, after `.`, or with Ctrl+Space; **hover** shows a symbol's signature and documentation.
- **Packages:** the editor sees a plugin's NuGet packages once they've been downloaded, after you approve them and the plugin builds. Until then their `#:package` line says so.
- **Save & build** (Ctrl+S) saves the file and rebuilds the plugin straight away.

The language service is Roslyn, running inside the app (desktop) or the server (web: the browser sends the text and gets errors, completions and hover back).

**In an IDE.** The SDK isn't on NuGet yet, so an IDE can't resolve a lone plugin file by itself. Two ways around that:

- **The plugin repository:** clone [nodegraph-plugins](https://github.com/jerhemy/nodegraph-plugins) next to this repository and open its `NodeGraph.Plugins.slnx` in Rider or Visual Studio. Its project compiles every plugin against this repository's SDK project and node generator, and restores the packages their `#:package` lines ask for. It's only for the IDE: NodeGraph still builds each plugin on its own.
- **Any plugins folder** (VS Code, `dotnet build file.cs`): when NodeGraph starts it writes `Directory.Build.props`, `Directory.Build.targets` and `Directory.Packages.props` into the plugins folder, pointing at the running app's SDK. Remove the "Written by NodeGraph" line from one to keep your own version. Set `NodeGraph:Plugins:EditorSupport` to `false` to stop writing them (the tests do).

To start from an example, copy `ssh/ssh.cs` from the plugin repository: keep the directives at the top, and use `[Node]` classes as you would in NodeGraph itself. To share a plugin, add it to a plugin repository as `<name>/<name>.cs` with a `README.md`.

**Triggers** derive from `TriggerBase` and override `RunAsync(ITriggerContext, CancellationToken)`: connect, listen, and call `context.FireAsync(items)` to start a run, until the token is cancelled. Their parameters and credentials are bound before `RunAsync`, the same as an action node's. `FireAsync` throws `TriggerFireException` when a run can't start (the workflow has problems, or its concurrency policy skipped it); catch it and carry on. Give the trigger a *Test payload* parameter (`JsonNode`) so manual runs from the editor have an item. The Slack plugin (`slack/slack.cs`) is a complete example.

### Run listeners

A plugin can also be told of **every finished run**, whatever the workflow, so results can be passed on without a node in each workflow. Mark a class `[RunListener("slack.results", "Post results")]` and implement `IRunListener` (SDK 0.1.1, so the file says `#:package NodeGraph.Abstractions@0.1.1`):

```csharp
[RunListener("example.results", "Send results", Description = "Posts each workflow's result to a URL.")]
public sealed class ResultsListener(HttpClient http) : IRunListener
{
    public async ValueTask RunFinishedAsync(FinishedRun run, IRunListenerContext context, CancellationToken cancellationToken)
    {
        if (run.Status == FinishedRunStatus.Succeeded && run.Result is not null)
        {
            await http.PostAsJsonAsync(context.Parameters["url"], run.Result, cancellationToken);
        }
    }
}
```

- **What it's given:** the run's id, its workflow's id and name, how it ended (succeeded, failed or cancelled), what started it, when, its result (what its **Workflow Output** nodes received; null when there's none) and its error. Not the nodes' inputs and outputs.
- **Off until you switch it on**, in the server's settings, since a listener sees every workflow's result. Under `NodeGraph:Listeners:<id>`: `Enabled`, `TimeoutSeconds` (30), `Parameters:<name>` (text the listener reads from `context.Parameters`) and `Credentials:<slot>` (the id of a stored credential, read with `context.GetCredentialAsync<T>("<slot>")`). In the file `NODEGRAPH_SETTINGS` names:

  ```json
  { "NodeGraph": { "Listeners": { "example.results": { "Enabled": true, "Parameters": { "url": "http://there/results" } } } } }
  ```

- **It can't hold a run up or change it.** Finished runs wait in a queue (`NodeGraph:ListenerQueueSize`, 1000; when full the oldest is dropped) and a listener is told of them one at a time, in the order they finished. One that throws, or takes longer than its time limit, is logged and counted, and the next run goes on.
- **One instance per run**, made like a node (constructor parameters such as `HttpClient` are supplied), so keep nothing in fields: `context.State` carries values from run to run, until NodeGraph restarts.
- **`GET /api/run-listeners`** lists the listeners plugins provide and the ones the settings name: on or off, how many runs each was told of, how many calls failed, and the last error. A plugin's page data (`GET /api/plugins`) names its listeners.
- Updated and removed with the plugin, without a restart, like its nodes. A plugin may have only listeners and no node.

## Credentials

Logins and keys that nodes use. Each credential type comes from the nodes that use it, and plugins add their own. Built in:
- **SSH login:** username, plus a private key, a password, or both, and a key passphrase.
- **Username and password:** HTTP Request sends it as Basic auth.
- **Bearer token.**

Manage them on the **Credentials** page (in the toolbar):

- **Secrets stay hidden until you ask.** They're encrypted on this computer. When you edit a credential, each secret shows *Saved and encrypted* with *Show*, *Replace* and *Clear*, and the other fields stay editable. *Show* displays the saved value (in the browser editor, with *Copy*); the list never carries secret values. Over the API that is `GET /api/credentials/{id}/secrets`: like the rest of the API it has no login, so whoever can reach the server can read saved secrets.
- **Private keys:** paste them or use *Load from file…*. The form warns if you paste a public key, or text that isn't a private key, and asks for the passphrase when the key is encrypted.
- **Using a credential:** a node's *Credentials* section in the inspector has a picker of matching credentials and *+ New*, which opens the Credentials page with that type chosen; once you create it, the app goes back to the node and picks it. The list shows which workflows use each credential, and deleting one warns you if any do.

**Storage:** each credential is a file in `data/credentials/`. Secret fields are encrypted with ASP.NET Core Data Protection, using keys in `data/keys`, which are themselves protected with your Windows account (DPAPI) on Windows. **Back up `data/keys` together with `data/credentials`:** without the keys, saved secrets can't be decrypted and must be re-entered. A backup (*Backup* on the Workflows page) takes both. On Linux and macOS the key files aren't encrypted, so restrict that folder's permissions.

**Credentials file:** ids from `data/credentials.json` also resolve. String values there can use `env:NAME` or `file:path` (`~` is your home folder).

```json
{ "github": { "type": "http.bearer", "token": "env:GITHUB_TOKEN" } }
```

## Test

```powershell
dotnet test NodeGraph.slnx
```

`tests/NodeGraph.Runtime.Tests` exercises the shared runtime through `NodeGraphService`; `tests/NodeGraph.Server.Tests` covers the REST API. `tests/NodeGraph.Desktop.Tests` drives the app's screens on Avalonia's headless platform (no window appears), against a real NodeGraph in a temp folder.

A few tests load the real plugins (SSH, LLM Chat, Read File, Write File) from the plugin repository: clone [nodegraph-plugins](https://github.com/jerhemy/nodegraph-plugins) next to this repository, or point `NODEGRAPH_PLUGINS_REPO` at a checkout. Without one they're skipped. The release workflow checks it out.

## Release

Releases are built by GitHub Actions ([.github/workflows/release.yml](.github/workflows/release.yml)) when you push a version tag. The workflow runs the tests on Windows, Linux and macOS, then attaches the desktop app for each OS and CPU, and the web server, to a GitHub Release, with a `SHA256SUMS` file. Tags with a hyphen (`v0.3.0-beta.1`) become pre-releases.

```powershell
git tag v0.2.0; git push origin v0.2.0
```

| Download | For |
|---|---|
| `NodeGraph-<version>-win-x64.zip`, `-win-arm64.zip` | Windows |
| `NodeGraph-<version>-linux-x64.tar.gz`, `-linux-arm64.tar.gz` | Linux, including a Raspberry Pi with a desktop (64-bit OS) |
| `NodeGraph-<version>-osx-arm64.tar.gz`, `-osx-x64.tar.gz` | macOS (Apple silicon, Intel) |
| `NodeGraph.Server-<version>.zip`, `.tar.gz` | The web server, for any OS: run `dotnet NodeGraph.Server.dll` from its folder |

Unpack it anywhere and run `NodeGraph.exe` (Windows) or `./NodeGraph` (Linux, macOS). The machine needs the .NET 10 SDK. To update, unpack the new version over the old folder or next to it; your workflows, runs, credentials and plugins live in the per-user data folder, not in the app's folder.

## Not built yet

In the app: export and import of workflow files (the web editor and the REST API have them), a full run log view, undo/redo, copy/paste, box selection, and a macOS `.app` bundle. Also: generating SSH key pairs, publishing the SDK to NuGet, the Pi agents (the engine already runs every node through `INodeDispatcher`), retrying a failed run from the failed node, pinned data, and the *Route* error policy (it behaves like *Continue*).
