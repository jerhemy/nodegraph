# NodeGraph — Contracts Design

Status: Draft · 2026-11-25

> **Update 2026-11-29:** NodeGraph is now a single desktop app. The REST API and the web editor described below were removed; the editor is native (`src/NodeGraph.Desktop`) and calls `NodeGraphService` in-process. Only webhooks listen on the network. The node, workflow, item and engine contracts are unchanged.

This document defines the contracts that everything else in NodeGraph builds on:

1. **Node SDK**: how a node declares its inputs, outputs, parameters and credentials.
2. **Node descriptor**: the JSON the server sends the editor so it can draw nodes and validate links.
3. **Workflow definition**: the saved JSON graph of node instances and connections.
4. **Triggers and execution**: scheduled, manual, webhook and event runs, and how data moves through the graph.
5. **Execution API**: what the editor calls to run workflows and watch them live.

## Guiding rules

- **One low-level contract, with an ergonomic layer on top.** Every node ultimately implements `INode`, which takes a dictionary of JSON values in and produces one out. The attribute-based authoring model is sugar, compiled by a source generator down to `INode`. Out-of-process nodes (Python, MCP, untrusted plugins) implement the same low-level contract over gRPC.
- **No runtime reflection on the hot path.** Reflection is used only to discover node types in a loaded plugin assembly. Descriptors and the input/output binding code are generated at compile time.
- **Ports carry item arrays (n8n-style).** What crosses a connection is always a list of **items**. Each item is a JSON value plus optional named binary attachments and a lineage pointer (section 5.4). By default a node's code runs **once per item**, so authors write single-value logic and the engine handles the iteration.
- **Everything at a node boundary is JSON-serializable.** Item JSON is a `JsonNode`, and binary data is a `BlobRef`. This keeps executions persistable and replayable, and makes the process boundary free.
- **Node types are versioned.** Saved workflows record `type` and `typeVersion`, so a node can change shape without breaking existing workflows.

---

## 1. Assemblies

| Assembly | Purpose | Depends on |
|---|---|---|
| `NodeGraph.Abstractions` | Node SDK: interfaces, attributes, port types, contexts. **Small and stable: this is the public plugin API.** Always loaded in the default `AssemblyLoadContext`. | — |
| `NodeGraph.Abstractions.Generators` | Roslyn source generator that turns attributed node classes into descriptor plus binder code. | Roslyn |
| `NodeGraph.Workflows` | Workflow definition model, JSON serialization, graph validation. | Abstractions |
| `NodeGraph.Engine` | Graph planner, executor, trigger host, run persistence interfaces. | Abstractions, Workflows |
| `NodeGraph.Server` | ASP.NET Core API, SignalR hub, scheduler, storage (SQLite/Postgres). | Engine |
| `NodeGraph.Agent` | Worker agent that runs on each cluster node (RPi). Connects to the server, advertises its capabilities, runs dispatched jobs. Native AOT, `linux-arm64`. See section 8. | Abstractions, Engine (execution core only) |
| `NodeGraph.Nodes.Core` | Built-in nodes: Manual Trigger, Schedule, Webhook, HTTP Request, If, Switch, Merge, Set, Code, Loop. | Abstractions |
| `web/` | React + React Flow editor. | (REST/SignalR) |

---

## 2. Node SDK

### 2.1 Concepts

A node has four kinds of declared members:

| Kind | Linkable in UI? | Purpose | Example |
|---|---|---|---|
| **Input port** | Yes (target handle) | Data that comes from an upstream node. If unconnected, it can take a literal or an expression in the side panel. | `Body`, `Prompt` |
| **Output port** | Yes (source handle) | Data produced for downstream nodes. Ports that are not emitted do not activate downstream nodes, which is how branching works. | `Response`, `True` / `False` |
| **Parameter** | No | Static configuration that may change the node's shape or behaviour. Edited in the side panel only. | `Method`, `CaseCount` |
| **Credential** | No | Reference to a stored secret of a given credential type. Resolved by the engine and never stored in workflow JSON. | `OpenAiApiKey` |

### 2.2 Authoring model (attributes + source generator)

Port properties are `partial` (C# 13+). The generator implements them so it can track whether an input was provided and whether an output was emitted, without reflection.

**Single value or array, chosen per port.** On the wire, a connection always carries an item array, and a single value is simply an array of one item. That keeps the engine, persistence and the agent protocol uniform. Each **port** declares how the node sees it, and the generator infers this from the property type:

| Property type | Cardinality | As an input | As an output |
|---|---|---|---|
| `T` | **Single** | One item's value at a time | One item per execution |
| `Items<T>` | **Many** | The whole array of incoming items | Every element becomes an output item |
| `IReadOnlyList<T>` | Single (whose value is a list) | One item whose JSON is an array | One item containing an array |

`Items<T>` (the item stream) and `IReadOnlyList<T>` (one value that happens to be a list) are deliberately different types, so there's never any doubt whether 10 rows means 10 items or one item holding a 10-element array.

**How many times the node runs** follows from its **primary input**: the first declared input, or the one marked `[Input(Primary = true)]`.

| Primary input is | `ExecuteAsync` runs | Typical nodes |
|---|---|---|
| Single (`T`) | Once **per incoming item**, so 50 items means 50 calls | HTTP Request, Set, If, Send Email, most nodes |
| Many (`Items<T>`) | **Once**, with the whole array | Aggregate, Sort, Limit, bulk DB insert, Merge, a chart |
| No inputs (triggers, or a node fed only by literals) | Once | Manual Trigger, a Set node with constants |

A node can mix both kinds. For example, `[Input] partial Customer Customer` (primary, Single) together with `[Input] partial Items<Product> Catalog` runs once per customer and sees the whole catalog on every call.

Outputs work the same way. Assigning a `T` output emits one item paired to the current input item, and assigning nothing emits zero. Assigning an `Items<T>` output emits all its elements. To emit several items from a Single-primary node, call `Emit(port, value)` repeatedly, as a *Split Out* node does. A node with a Many primary must set lineage explicitly if it wants `$('Node').item` lookups to work downstream. The helpers `ctx.Pair(outputIndex, inputIndex)` and `PairAll()` are provided for this.

```csharp
[Node("http.request", "HTTP Request", Version = 1,
      Category = "Network", Icon = "globe",
      Description = "Sends an HTTP request and returns the response.")]
public sealed partial class HttpRequestNode(IHttpClientFactory http) : NodeBase
{
    // ---- Parameters (side panel only) ----
    [Parameter("Method")]
    public HttpMethodKind Method { get; set; } = HttpMethodKind.Get;

    // ---- Inputs (linkable, or literal/expression if unconnected) ----
    [Input("URL", Required = true)]
    public partial string Url { get; set; }

    [Input("Headers")]
    public partial IReadOnlyDictionary<string, string>? Headers { get; set; }

    [Input("Body"), ShowWhen(nameof(Method), HttpMethodKind.Post, HttpMethodKind.Put)]
    public partial JsonNode? Body { get; set; }

    // ---- Credentials ----
    [Credential("http.bearer", Required = false)]
    public BearerToken? Auth { get; set; }

    // ---- Outputs ----
    [Output("Response")]
    public partial HttpResponseData Response { get; set; }

    [Output("Error", Description = "Emitted on non-2xx when FailOnError is false")]
    public partial HttpErrorData Error { get; set; }

    public override async ValueTask ExecuteAsync(INodeContext ctx, CancellationToken ct)
    {
        var client = http.CreateClient();
        // ... build and send request using Url / Headers / Body / Auth ...
        Response = new HttpResponseData(status, headers, json);   // emits "Response"
    }
}
```

Because the HTTP node's primary input (`Url`) is Single, 50 incoming items produce 50 requests and 50 `Response` items. If `Url` is an expression such as `{{ $json.link }}`, it is evaluated separately for each item.

Branching example: each item goes to exactly one output, so a mixed batch splits across both branches. Downstream of each branch only the items routed there run.

```csharp
[Node("flow.if", "If", Category = "Flow")]
public sealed partial class IfNode : NodeBase
{
    [Input("Value")]     public partial JsonNode? Value { get; set; }
    [Input("Condition", Required = true)] public partial bool Condition { get; set; }

    [Output("True")]  public partial JsonNode? True  { get; set; }
    [Output("False")] public partial JsonNode? False { get; set; }

    public override ValueTask ExecuteAsync(INodeContext ctx, CancellationToken ct)
    {
        if (Condition) True = Value; else False = Value;
        return ValueTask.CompletedTask;
    }
}
```

Lifetime: a node instance is created **per execution** and resolved from DI, so constructor injection works. Nodes are not singletons and hold no state between runs. Durable state goes through `ctx.State`.

### 2.3 Low-level contract (what the generator emits, and what the process boundary speaks)

```csharp
namespace NodeGraph.Abstractions;

public interface INode
{
    ValueTask ExecuteAsync(INodeExecution execution, CancellationToken ct);
}

public interface INodeExecution
{
    INodeContext Context { get; }

    // Items that arrived on an input port. Empty if the upstream emitted nothing.
    // False if the port is not connected (inline values/expressions are resolved per item
    // via TryResolveInput instead).
    bool TryGetInput(string port, out IReadOnlyList<Item> items);

    // Evaluates an input for one item of the primary input: the connected value
    // (paired by the rules in section 5.4) or the inline literal/expression with $json = that item.
    // Returns false when the input has no value (distinguishes "absent" from JSON null).
    bool TryResolveInput(string port, int primaryItemIndex, out JsonNode? value);

    void Emit(string port, Item item);                     // appends one item to an output port
    IReadOnlyDictionary<string, JsonNode?> Parameters { get; }
    ValueTask<TCred?> GetCredentialAsync<TCred>(string slot, CancellationToken ct) where TCred : class;
}

public sealed record Item(
    JsonNode? Json,
    IReadOnlyDictionary<string, BlobRef>? Binary = null,
    ItemLineage? PairedItem = null);

// Which input item(s) this item was derived from. The engine fills it automatically
// when the node runs per item.
public sealed record ItemLineage(string InputPort, IReadOnlyList<int> Indexes);

public interface INodeContext
{
    string RunId { get; }
    string WorkflowId { get; }
    string NodeId { get; }
    ILogger Logger { get; }
    INodeState State { get; }            // key/value scoped to (workflow, node); survives runs
    IBlobStore Blobs { get; }            // binary payloads, passed between nodes as BlobRef
    IServiceProvider Services { get; }
}
```

The generator produces, for each attributed class:

- `static NodeDescriptor Descriptor { get; }`, the metadata described in section 3, built at compile time.
- An `INode` implementation. If the primary input is Single, it loops over the primary input's items, binds the Single properties through `TryResolveInput` and the `Items<T>` properties once, calls `ExecuteAsync`, and emits each assigned output paired to that item. If the primary is Many, it binds everything once and calls `ExecuteAsync` once.
- Per-item error handling. When `onError` is `continue` or `route`, one bad item doesn't fail the others: it is routed to the `error` output with its lineage.
- Diagnostics: duplicate port names, unsupported port types, a missing `[Node]` id, `Required` on a non-input, and so on.

### 2.4 Dynamic ports

Some nodes can't know their ports at compile time: a Switch with N cases, a Code node with user-defined inputs, or an MCP tool whose schema comes from the server. These implement:

```csharp
public interface IDynamicPorts
{
    // Called by the editor (via API) whenever parameters change, and by the engine at plan time.
    ValueTask<PortSet> ResolvePortsAsync(IReadOnlyDictionary<string, JsonNode?> parameters,
                                         CancellationToken ct);
}
```

Dynamic ports are read and written through `INodeExecution` by name. The resolved port set is cached in the saved workflow (`node.resolvedPorts`) so the editor can render it without calling back.

### 2.5 Triggers

A trigger is a node with no data inputs that starts runs.

```csharp
public interface ITriggerNode
{
    // Called when the workflow is activated. Long-lived: return only when ct is cancelled
    // (workflow deactivated or server shutting down).
    Task RunAsync(ITriggerContext ctx, CancellationToken ct);
}

public interface ITriggerContext
{
    IReadOnlyDictionary<string, JsonNode?> Parameters { get; }
    INodeState State { get; }   // e.g. polling cursor / last-seen id
    // Starts a new run. The items become the trigger's "fired" output
    // (e.g. a polling trigger that found 12 new rows fires once with 12 items).
    ValueTask<RunHandle> FireAsync(IReadOnlyList<Item> items, CancellationToken ct);
}
```

Built-in triggers. Schedule and Webhook are engine-hosted, so they don't need a long-lived task per workflow.

| Trigger | Fires when | Hosted by |
|---|---|---|
| **Manual** | The user clicks *Run* in the editor or calls the API. Outputs come from a test payload configured on the node. | Engine |
| **Schedule** | A cron expression or interval elapses (timezone-aware, with a misfire policy of skip or catch-up). | Engine scheduler (Cronos + hosted service; Quartz.NET if clustering is needed) |
| **Webhook** | An HTTP request arrives at `/hooks/{workflowId}/{path}`. It can respond immediately or wait for a *Respond* node. | ASP.NET Core |
| **Polling** | The node's own loop calls `FireAsync` when it finds new data. | `ITriggerNode`, run by `TriggerHost` |
| **Event** | Queue, file watcher, chat (Slack Socket Mode), MCP notification, and so on. | `ITriggerNode`, run by `TriggerHost` |

`TriggerHost` (in `NodeGraph.Engine.Scheduling`) runs one instance of every other trigger type per active workflow. It restarts an instance when the node's parameters, credentials or type registration (a plugin update) change, keeps it running across unrelated edits, and backs off when it fails. Its runs have mode `trigger`.

Every workflow can also be run manually, even if it has a schedule trigger. A manual run fires the chosen trigger node with its test payload, the same way n8n's *Execute workflow* does.

---

## 3. Port type system

The editor uses port types to colour handles and to accept or reject connections while dragging. The engine re-validates on save and at run time.

A port's type describes **each item's JSON**, not the array. A port of type `Object(Customer)` carries zero or more Customer items. `List(T)` means each item itself contains a list, which is usually produced by an Aggregate node.

A port also has a **cardinality**, `single` or `many` (section 2.2). Cardinality never blocks a connection, because any output can feed any input. It changes how the target node consumes the items:

| Output → Input | Result |
|---|---|
| any → Single (primary) | The target runs once per item |
| any → Many | The target gets the whole array at once |
| any → Single (secondary) | Paired to each primary item (section 5.4) |

The editor draws Single handles as circles and Many handles as stacked circles, and labels each edge with its item count after a run, so the fan-out is visible.

### 3.1 Types

```
PortType :=
    Any
  | String | Integer | Number | Boolean | DateTime | Duration
  | Json                      // any JSON value
  | Object(schemaRef)         // JSON object with a JSON Schema
  | List(PortType)
  | Binary                    // BlobRef { id, mimeType, size, fileName }
  | Named(id)                 // a registered custom type, e.g. "ai.chat-message"
```

CLR mapping, done by the generator:

| CLR type | PortType |
|---|---|
| `string` | String |
| `int`, `long` | Integer |
| `double`, `decimal`, `float` | Number |
| `bool` | Boolean |
| `DateTimeOffset`, `DateTime` | DateTime |
| `TimeSpan` | Duration |
| `JsonNode`, `JsonElement`, `object` | Json |
| `IReadOnlyList<T>`, `T[]` | List(T) |
| `BlobRef`, `Stream` | Binary |
| record or class | Object (schema generated from properties) |
| type marked `[PortType("id")]` | Named(id) |

### 3.2 Connection compatibility

| From → To | Allowed? |
|---|---|
| Anything → `Any` / `Json` | Yes |
| Same type | Yes |
| `Integer` → `Number` | Yes (widening) |
| Primitive → `String` | Yes (implicit `ToString`, shown with a small conversion badge) |
| `T` → `List(T)` | Yes (wraps each item's value as a one-element list) |
| `Object(a)` → `Object(b)` | Yes if `a` structurally satisfies `b`'s required properties; otherwise a warning, not an error |
| `Json` / `Any` → specific type | Yes with a runtime check (badge in the UI). Failing the check fails the node. |
| Anything else | No |

### 3.3 Connection rules

- One output can feed many inputs (fan-out).
- An input can take **several connections**. Their items are concatenated in connection order, as n8n does with its main input.
- A connection can carry **one field** of each item (`"field": "body.host"` beside `from` and `to`; the JSON nodes' path language without `*`). The input gets that field's value; expressions on the receiving node still see the whole item as `$json`, and lineage is unchanged. Compatibility is checked against the field's type when the host knows it (`fields` on the output port), otherwise at run time. On `trigger` a field has no effect.
- No cycles in the graph, except the explicit feedback edge of `flow.loop-batches` (section 5.4). Plain per-item iteration needs no loop at all, because nodes already run per item.

---

## 4. Node descriptor (server → editor)

`GET /api/node-types` returns every registered node type. This is what the palette and canvas render from.

```json
{
  "type": "http.request",
  "version": 1,
  "displayName": "HTTP Request",
  "category": "Network",
  "icon": "globe",
  "description": "Sends an HTTP request and returns the response.",
  "kind": "action",                         // "action" | "trigger"
  "runsPer": "item",                        // derived from the primary input: "item" | "execution"
  "package": { "id": "NodeGraph.Nodes.Core", "version": "0.1.0" },
  "isolation": "inProcess",                 // "inProcess" | "worker"
  "inputs": [
    { "name": "url", "displayName": "URL", "type": { "kind": "string" },
      "cardinality": "single", "primary": true,
      "required": true, "editor": { "kind": "text" } },
    { "name": "headers", "displayName": "Headers",
      "type": { "kind": "object", "schemaRef": "#/schemas/StringMap" },
      "required": false, "editor": { "kind": "keyValue" } },
    { "name": "body", "displayName": "Body", "type": { "kind": "json" },
      "showWhen": { "parameter": "method", "in": ["post", "put"] } }
  ],
  "outputs": [
    { "name": "response", "displayName": "Response",
      "type": { "kind": "object", "schemaRef": "#/schemas/HttpResponseData" } },
    { "name": "error", "displayName": "Error",
      "type": { "kind": "object", "schemaRef": "#/schemas/HttpErrorData" } }
  ],
  "parameters": [
    { "name": "method", "displayName": "Method", "type": { "kind": "string" },
      "default": "get", "editor": { "kind": "select",
        "options": ["get", "post", "put", "patch", "delete"] } }
  ],
  "credentials": [
    { "slot": "auth", "credentialType": "http.bearer", "required": false }
  ],
  "dynamicPorts": false,
  "schemas": { "HttpResponseData": { "type": "object", "properties": { } } }
}
```

Editor hints (`editor.kind`) are set with attributes such as `[Editor(EditorKind.Multiline)]` or `[Editor(EditorKind.Code, Language = "csharp")]`, and default to a kind inferred from the type.

---

## 5. Workflow definition

### 5.1 JSON

```json
{
  "id": "wf_01JD…",
  "name": "Hourly price check",
  "revision": 7,
  "active": true,
  "settings": {
    "timezone": "America/Chicago",
    "maxConcurrentRuns": 1,
    "onConcurrentRun": "queue",              // "queue" | "skip" | "allow"
    "errorWorkflowId": null,
    "saveExecutionData": "all"               // "all" | "errorsOnly" | "none"
  },
  "nodes": [
    {
      "id": "n_sched",
      "type": "core.schedule", "typeVersion": 1,
      "name": "Every hour",
      "position": [80, 200],
      "parameters": { "cron": "0 * * * *" }
    },
    {
      "id": "n_http",
      "type": "http.request", "typeVersion": 1,
      "name": "Get price",
      "position": [320, 200],
      "parameters": { "method": "get" },
      "inputs": {
        "url": { "value": "https://api.example.com/price" },
        "headers": { "expression": "{{ $vars.defaultHeaders }}" }
      },
      "settings": { "executeOnce": false, "alwaysOutputData": false },
      "credentials": { "auth": "cred_01JD…" },
      "policy": { "retry": { "max": 3, "backoff": "exponential", "delayMs": 1000 },
                  "timeoutMs": 30000, "onError": "fail" },
      "placement": { "strategy": "any", "require": { "arch": "arm64" } }
    }
  ],
  "connections": [
    { "id": "c1",
      "from": { "node": "n_sched", "port": "fired" },
      "to":   { "node": "n_http",  "port": "trigger" } }
  ]
}
```

Notes:

- An unconnected input can have a literal `value` or an `expression`. If it is connected, the connection wins and the editor hides the inline editor.
- Expressions use a small, sandboxed language, not C#, so they are cheap and safe to evaluate in-process. They are evaluated **per item**, with these variables available:
  - `$json`: the current item's JSON
  - `$binary`: the current item's binary attachments
  - `$('Node Name').item`: the item in that upstream node which the current item derives from, found by following lineage
  - `$('Node Name').all()`: all of that node's output items
  - `$itemIndex`, `$trigger`, `$vars`, `$run`

  Example: `{{ $('Get price').item.json.body.price * 1.1 }}`. The language choice (Jint for JS-like syntax, or a custom one) is open; see section 10.
- Node settings: `executeOnce` runs the node only for the first item, for example "send one summary email". `alwaysOutputData` emits one empty item when the node would emit none, so downstream still runs.
- `onError`: `fail` (the run fails), `continue` (the node outputs nothing and downstream is skipped), or `route`. With `route`, the engine adds an implicit `error` output port carrying `{ message, type, details }`.
- **Every node has an implicit `trigger` input of type `Any`.** It lets you chain nodes purely for ordering, just as you would wire a schedule trigger into an HTTP node that has no data dependency on it. Trigger nodes have an implicit `fired` output.

### 5.2 Validation (on save and before each run)

- Every node type and version is registered (otherwise: "missing node package X").
- Every connection references existing ports, and the port types are compatible (section 3.2).
- Every required input is connected or has a literal or expression.
- The graph has no cycles, other than `flow.loop-batches` feedback edges.
- Every referenced credential exists and matches its credential type.
- An active workflow has at least one trigger.

### 5.3 Execution semantics

A **run** is one firing of one trigger.

1. **Plan.** Start from the firing trigger and take the reachable subgraph. Nodes not reachable from that trigger are not part of the run.
2. **Activation.** A node becomes ready when every upstream node feeding its connected inputs has finished (succeeded or skipped). Each input then holds the concatenated items from its connections, possibly zero.
3. **Empty-input skip.** If the **primary input** has zero items, the node is **skipped**. The exception is a Many primary declared with `[Input(RunOnEmpty = true)]`, such as Merge or Aggregate, which runs with an empty array. A skipped node emits nothing, so the skip propagates downstream. This is how If/Switch branches prune the graph, per item: a branch that received no items doesn't run, and a branch that received some runs for just those.
4. **Merge.** `flow.merge` has two Many inputs, `a` and `b`. Its modes are `append`, `combineByPosition`, `combineByField` (a join on a key), `chooseBranch`, and `waitAll`, which is just a barrier. It is how branches rejoin.
5. **Concurrency.** Independent ready nodes run in parallel, up to `Engine:MaxDegreeOfParallelism`.
6. **Recording.** For every node the engine persists: status (`pending | running | succeeded | failed | skipped`), input and output items with their lineage, item counts per port, start and end time, attempts, logs, and per-item errors. Large item arrays are stored in the blob store, with the first N items kept inline for the editor's preview.
7. **Completion.** The run succeeds when no node is running or ready and none failed with `onError = fail`.

### 5.4 Items, pairing and lineage

**Decision:** connections always carry item arrays, as in n8n, and a single value is an array of one. Each port chooses whether the node sees it as a single value or as the whole array (section 2.2).

**Item shape on the wire:**

```json
{ "json": { "id": 42, "email": "a@b.c" },
  "binary": { "photo": { "id": "blob_…", "mimeType": "image/jpeg", "size": 183022 } },
  "pairedItem": { "input": "main", "indexes": [3] } }
```

**Pairing secondary inputs.** When a node runs per item (Single primary), each *Single* secondary input is paired to the current primary item as follows. Many secondary inputs always receive their whole array.

| Secondary input has | Pairing |
|---|---|
| 1 item | **Broadcast**: the same value for every primary item, e.g. a config object |
| Same count as primary | **Zip by index** |
| 0 items | Absent. A `Required` input fails that item; otherwise the value is null. |
| Any other count | Run-time error for that node: *"Inputs 'a' (5 items) and 'b' (3 items) can't be paired. Use Merge, or make 'b' an Items<T> input."* |

**Lineage.** Every output item records which input item(s) it came from. The engine follows that chain backwards so `$('Node').item` resolves correctly even after filters, branches and splits. Nodes that break the chain, such as Aggregate or a Code node with a Many primary, either set lineage explicitly or make `$('Node').item` unavailable downstream. In that case the editor shows a clear error instead of a wrong value.

**Item-shaping core nodes:**

| Node | Does |
|---|---|
| `items.split-out` | One item with an array field → one item per element |
| `items.aggregate` | Many items → one item with a list field (or grouped by key) |
| `items.filter` | Keep only the items that match a condition |
| `items.limit`, `items.sort`, `items.dedupe` | As named |
| `flow.loop-batches` | Emits the items in batches of N through a `loop` output; the loop body connects back to its `continue` input; `done` emits all collected results. This is the only allowed cycle, and it is used for rate-limited APIs or for paging. |

---

---

## 6. Execution API

### 6.1 REST

| Method | Path | Purpose |
|---|---|---|
| `GET` | `/api/node-types` | All node descriptors (section 4) |
| `POST` | `/api/node-types/{type}/{version}/ports` | Resolve dynamic ports for the given parameters |
| `GET/POST/PUT/DELETE` | `/api/workflows[/{id}]` | Workflow CRUD (PUT requires `revision`, for optimistic concurrency) |
| `POST` | `/api/workflows/{id}/activate` · `/deactivate` | Start or stop the triggers |
| `POST` | `/api/workflows/{id}/runs` | **Manual run.** Body: `{ triggerNodeId?, payload?, mode: "full" \| "toNode", targetNodeId?, pinned?: { nodeId: outputs } }`. Returns `{ runId }`. |
| `GET` | `/api/workflows/{id}/runs` | Run history (paged) |
| `GET` | `/api/runs/{runId}` | Run detail, with per-node records |
| `GET` | `/api/runs/{runId}/result?wait=N` | `{ runId, status, result, error }`: the items the run's Workflow Output nodes received. `wait` (seconds, at most 120) holds the request until the run finishes |
| `POST` | `/api/runs/{runId}/cancel` | Cancel a running run |
| `POST` | `/api/runs/{runId}/retry` | Re-run from the failed node, reusing recorded upstream outputs |
| `*` | `/hooks/{workflowId}/{path}` | Webhook triggers |

`mode: "toNode"` plus `pinned` supports the editor's development loop: run only up to the selected node, and reuse earlier outputs instead of calling the APIs again.

### 6.2 SignalR hub `/hubs/runs`

The client subscribes to a workflow or a run, then receives:

```
RunStarted      { runId, workflowId, triggerNodeId, startedAt }
NodeStarted     { runId, nodeId, attempt }
NodeCompleted   { runId, nodeId, emittedPorts, outputPreview, durationMs }
NodeSkipped     { runId, nodeId, reason }
NodeFailed      { runId, nodeId, error, willRetry }
NodeLog         { runId, nodeId, level, message }
RunCompleted    { runId, status, durationMs }
```

The editor uses these to animate edges, show status badges on nodes, and fill in the output inspector.

---

## 7. Plugin packaging and isolation (contract level only)

- A node package is a NuGet package that references `NodeGraph.Abstractions` and contains `[Node]` classes. It is loaded into its own collectible `AssemblyLoadContext`, reusing the RunCS isolation approach. `NodeGraph.Abstractions` and `System.Text.Json` are always shared from the default context.
- A package can declare `isolation: worker`, or an admin can force it. The node then runs in a worker process that hosts the same `INode` contract and talks to the engine over gRPC:
  `Describe() → NodeDescriptor[]`, `Execute(nodeType, inputs, parameters, credentials) → stream(Log | Emit | Done | Error)`.
- The Python worker and the MCP bridge implement that same gRPC service, so the engine doesn't care what language a node is written in.

**Status (2026-11-26), single-file plugins:** a plugin can be one `.cs` file, a .NET 10 file-based app. Its `#:package` and `#:property` directives are its manifest. The server builds it with `dotnet build` in an isolated work folder (`data/plugin-builds/<name>`):
- against the host's `NodeGraph.Abstractions` and source generator
- with AOT forced off
- restoring only from the configured feeds, and only after you approve its packages (`data/plugin-approvals.json`)
- writing NuGet's `packages.lock.json`, used in locked mode until the packages change.

A `#:package NodeGraph.Abstractions@x` line only declares SDK compatibility. Builds are cached by content hash, and the folder is watched so changed files rebuild in the background. `plugins/ssh.cs` replaced the earlier `NodeGraph.Nodes.Ssh` project. See `src/NodeGraph.Runtime/PluginHosting`.

**Status (2026-11-26), hot loading:** plugins are added, updated and removed while the server runs.
- `NodeTypeRegistry` keeps an immutable snapshot of node types, grouped by source. `ReplaceSource` swaps a plugin's node types in one step, and a plugin can't take over a type that another source provides.
- `PluginManager` watches the plugins folder and applies changes one at a time on a background queue. A failed build or load keeps the previous version serving.
- Folder plugins are loaded from shadow copies, so their originals stay replaceable.
- Runs pin the node implementations they were planned with (`NodeJob.Registration`, which isn't sent to remote agents).
- Old versions are freed. Plugins load into collectible `AssemblyLoadContext`s, and a replaced or removed version is unloaded. `PluginManager.CollectRetired` then tracks it through a weak reference, deletes its folder once the GC frees it, and logs any version still alive after a minute. Two things had to change for unloading to work:
  - **Per-plugin JSON metadata.** `NodeJson.For(type)` gives types from a collectible context their own options, held in a `ConditionalWeakTable` keyed by the context.
  - **System.Text.Json's static caches.** Its reflection-emit member-accessor cache is static and keyed by member, so it pins every serialized plugin type. It's cleared through its `MetadataUpdateHandler` (`JsonMetadataCaches`), right after unloading and every 10 s while a version is waiting. Probes confirmed that creating nodes through DI doesn't pin anything, while any JSON round-trip did until the cache was cleared. `PluginUnloadTests` proves the freeing with weak references.

**Status (2026-12-22), run listeners (SDK 0.1.1):** a plugin can hear of every finished run, so a result can be passed on without a node in each workflow.
- **Contract** (`NodeGraph.Abstractions/RunListeners.cs`): a class marked `[RunListener(id, name)]` that implements `IRunListener.RunFinishedAsync(FinishedRun, IRunListenerContext, CancellationToken)`. `FinishedRun` is the run's id, workflow, status, what started it, times, result (its Workflow Output) and error, with no per-node data. The context gives a logger, parameters, credentials by slot and state.
- **Discovery:** the generator lists listeners in the assembly's catalog (`INodeCatalog.Listeners`, a default member, so a catalog built against 0.1.0 still loads; diagnostics `DN0010`, `DN0011`). `NodeTypeRegistry.Listeners` (`RunListenerRegistry`) keeps them by source, swapped and removed with the plugin's node types.
- **Host** (`NodeGraph.Engine/Listening/RunListenerHost.cs`): subscribes to `RunService.RunCompleted` and only queues the run (bounded, the oldest dropped when full). One worker tells each switched-on listener in turn, with a time limit; a failure or a timeout is logged and counted and never touches a run. An instance is made per run and nothing of a plugin is held between runs, so an unloaded version is freed (`RunListenerPluginTests`).
- **Off by default.** `NodeGraph:Listeners:<id>` in the server's settings holds `Enabled`, `TimeoutSeconds`, `Parameters` and `Credentials` (slot → credential id). `GET /api/run-listeners` shows each listener's state and counts. Not built: switching one on from the Plugins page, and state that survives a restart (`INodeStateStore` is in memory).

**Status (2026-11-26), folder plugins:** built (`PluginLoader` in `NodeGraph.Workflows`). A plugin is the `dotnet build` output of a project with `EnableDynamicLoading`, placed in a sub-folder of the server's plugins folder. It loads at startup into its own non-collectible `AssemblyLoadContext`; `NodeGraph.Abstractions` and the `Microsoft.Extensions.*.Abstractions` contracts are shared. The first plugin is `plugins/NodeGraph.Nodes.Ssh`. Not built yet: installing from NuGet packages, unloading or reloading without a restart, and worker isolation.

A separate design doc will cover packaging, isolation and workers in detail. A **remote agent** (section 8) is the same worker contract carried over the network, so local workers and Pi agents share one code path.

---

## 8. Distributed agents (RPi cluster)

Target: one **control plane** (server + scheduler + storage) and N **agents**, one per Raspberry Pi. The control plane can itself run on a Pi, preferably one with an SSD rather than an SD card. The engine plans runs centrally and dispatches **jobs** to agents. Agents execute them and stream results back.

### 8.1 Topology

```
            ┌──────────────── Control plane (NodeGraph.Server) ────────────────┐
 Editor ───▶│ REST/SignalR · Workflow store · Run store · Scheduler · Blobs  │
            │ Dispatcher ── job queue ── lease tracker ── package feed       │
            └───────▲───────────────▲───────────────▲───────────────────────┘
                    │ gRPC bidi     │               │   (agents dial OUT;
             ┌──────┴─────┐  ┌──────┴─────┐  ┌──────┴─────┐  no inbound ports)
             │ Agent pi-1 │  │ Agent pi-2 │  │ Agent pi-3 │
             │ gpio,camera│  │ ssd        │  │ (none)     │
             └────────────┘  └────────────┘  └────────────┘
```

- Agents **connect outbound** to the server over a long-lived gRPC bidirectional stream. Pis can sit behind NAT, and adding a Pi only means installing the agent and giving it the server URL plus a join token.
- The server can also run an **in-process local agent**, so a single-machine install needs no extra setup.

### 8.2 Agent contract

```protobuf
service AgentHub {
  // One stream per agent for its whole lifetime.
  rpc Connect(stream AgentMessage) returns (stream ServerMessage);
}

// Agent → Server
message AgentMessage {
  oneof msg {
    Register     register   = 1;  // agentId, name, version, capabilities, maxConcurrentJobs
    Heartbeat    heartbeat  = 2;  // cpu, memMb, tempC, runningJobs, diskFreeMb
    JobAccepted  accepted   = 3;
    JobLog       log        = 4;
    JobEmit      emit       = 5;  // port, value (JSON) or blobRef
    JobCompleted completed  = 6;
    JobFailed    failed     = 7;  // error, retryable
    PackageNeeded pkg       = 8;  // id + version + hash it doesn't have cached
  }
}

// Server → Agent
message ServerMessage {
  oneof msg {
    Registered   registered = 1;  // assigned id, heartbeat interval, lease duration
    JobOffer     offer      = 2;  // see below
    JobCancel    cancel     = 3;
    LeaseRenewed lease      = 4;
    PackageChunk package    = 5;  // or a URL to the package feed
  }
}

message JobOffer {
  string jobId = 1; string runId = 2; string workflowId = 3;
  JobKind kind = 4;              // NODE | SUBGRAPH | PARTITION (a chunk of items under "spread")
  bytes  graphFragment = 5;      // the node(s) to run, from the workflow definition
  map<string, ItemBatch> inputs = 6; // per input port: items inline, or a BlobRef to a stored item array
  repeated PackageRef packages = 7;
  repeated CredentialGrant credentials = 8; // short-lived, scoped to this job, encrypted to the agent's key
  int32  leaseSeconds = 9;
  int32  attempt = 10;
}
```

**Capabilities**, sent in `Register` and used for placement:

```json
{
  "os": "linux", "arch": "arm64", "dotnet": "10.0",
  "cpuCores": 4, "memoryMb": 8192, "model": "Raspberry Pi 5",
  "labels": { "gpio": "true", "camera": "csi", "zone": "garage" },
  "runtimes": ["dotnet", "python3.12"],
  "cachedPackages": ["NodeGraph.Nodes.Core@0.1.0#sha256…"]
}
```

Labels come from agent config, and some are auto-detected (GPIO present, camera, an attached NPU such as the Hailo AI HAT).

### 8.3 Placement (per node, in the workflow JSON)

```json
"placement": {
  "strategy": "any",            // "local" | "any" | "leastLoaded" | "pinned" | "spread"
  "agent": null,                // agent name when strategy = "pinned"
  "require": { "gpio": "true" },// label selector, all must match
  "prefer":  { "zone": "garage" }
}
```

- The default is `local`, meaning the control plane's in-process agent, so workflows behave the same with or without a cluster.
- Node types can declare **default requirements**. For example, a GPIO node declares `require: { gpio: "true" }`, and a Python node requires `runtimes contains python3.x`. The workflow can narrow these further.
- `spread` **partitions the items.** Item arrays make this natural. When a node or fused sub-graph with a Single primary receives 400 items under `spread`, the dispatcher splits them into chunks (`"chunkSize": 50` by default, or one chunk per matching agent). Each chunk goes to a different Pi as its own job. The output items are gathered back **in original order** with lineage intact, so downstream nodes can't tell the difference. This is the "break off jobs and report back" case. A node whose primary is Many (`Items<T>`) can't be partitioned, because it needs all its items at once, so it runs as a single job.
- If no agent matches, the node waits in `queued` state, with a configurable timeout, and the editor shows *"waiting for agent with gpio=true"*.

### 8.4 Job granularity

Shipping data to a Pi and back for every node is wasteful. The planner groups nodes into **jobs**:

- Consecutive nodes with **compatible placement** (same resolved agent selector, no fan-in from other placements) are fused into one `SUBGRAPH` job. Intermediate values stay on the agent, and only the fragment's outputs are sent back.
- Each node inside a job still reports `NodeStarted` / `NodeCompleted` events, so the editor's live view is the same whether a node ran locally or remotely.

### 8.5 Reliability

- **Leases.** A job is leased to an agent for `leaseSeconds` and renewed by heartbeats. If the lease expires (the Pi lost power or Wi-Fi), the job is re-queued with `attempt + 1`, following the node's retry policy.
- **Idempotency.** Nodes can declare `[Node(Idempotent = false)]`, for example "send email". Such a node is **not** auto-retried after a lost lease. The run is marked `failed: lost-agent` so a human can decide.
- **Fencing.** Every result carries `(jobId, attempt)`. Results from a stale attempt, such as an agent that reconnects late, are ignored.
- **Backpressure.** Each agent advertises `maxConcurrentJobs`, which defaults to its core count. The dispatcher never over-offers.
- **Health.** Heartbeats include CPU temperature, so throttling Pis can be de-prioritized by `leastLoaded`.

### 8.6 Data movement

- Small values (≤ 256 KB) travel inline as JSON in `JobOffer` and `JobEmit`.
- Larger values and binary data go through the blob store as `BlobRef`. The server exposes `/api/blobs/{id}` with job-scoped tokens. A shared store such as MinIO or SeaweedFS on the cluster's SSD Pi can be configured later.
- Agents write as little to the SD card as possible: package cache and temp blobs only, with logs streamed to the server.

### 8.7 Packages on agents

- The control plane hosts a NuGet feed (`/api/packages/v3/…`) containing every installed node package.
- A `JobOffer` lists the required packages by id, version and hash. The agent pulls any it lacks, verifies the hash, caches them, and loads them with the same `AssemblyLoadContext` isolation used on the server.
- Packages must target `net10.0` with no native dependencies, or ship `linux-arm64` native assets. The agent rejects a job with `unsupported-platform` otherwise, and the dispatcher excludes that agent for that package.

### 8.8 Security

- An agent joins with a one-time **join token**. It then gets a per-agent identity (mTLS client certificate or signed JWT) that an admin can revoke.
- Credentials are never stored on agents. They are sent per job, scoped and short-lived, and wiped when the job ends.
- An agent runs as an unprivileged `nodegraph` user under systemd. The GPIO and camera groups are added only on Pis labelled for them.

### 8.9 Cluster API additions

| Method | Path | Purpose |
|---|---|---|
| `GET` | `/api/agents` | List agents: status, capabilities, load, current jobs |
| `POST` | `/api/agents/join-tokens` | Create a join token for a new Pi |
| `POST` | `/api/agents/{id}/drain` | Stop offering new jobs (for maintenance or reboot) |
| `DELETE` | `/api/agents/{id}` | Revoke the agent's identity |

SignalR adds `AgentConnected`, `AgentDisconnected` and `AgentHeartbeat`, plus an `agentId` on `NodeStarted` so the editor can show which Pi ran each node.

---

## 9. AI agents (LLM)

These are separate from cluster agents and need no new contract, only node types and one port type:

- `Named("ai.chat-message")` and `Named("ai.tool-call")` port types.
- An `ai.agent` node with inputs `prompt`, `history` and `tools: List(Named("ai.tool"))`, a `model` credential, and outputs `reply`, `messages` and `toolCalls`. It is built on `Microsoft.Extensions.AI`, so it can use Anthropic, OpenAI or a local model (for example llama.cpp or Ollama on a Pi 5 or a GPU box).
- **Tools come from the graph.** An `ai.tool` node wraps a sub-workflow, any node, or an MCP server's tools as a tool definition. When the model calls a tool, that sub-graph runs as a normal job, so it can be placed on any agent.

---

## 10. Open questions

1. ~~**Item model.**~~ **Decided:** connections carry item arrays, and each port is Single (`T`) or Many (`Items<T>`). See sections 2.2 and 5.4.
2. ~~**Expression language.**~~ **Decided (for now):** a small built-in interpreter for an n8n-compatible subset of JavaScript (`NodeGraph.Engine.Expressions`): `$json`, `$('Node').item`, operators, ternaries, arrow functions for array methods, and string, `Math`, `JSON` and `Object` helpers. It has no assignment, loops or .NET access, so it is sandboxed by construction, and it needs no extra runtime on the Pis. Jint stays an option if users need full JavaScript. Full C# belongs in the Code node.
3. **Multi-user.** Is this single-user or self-hosted only to start, or are users, roles and per-user credentials needed from day one? The answer affects the credential and storage contracts.
4. **Target framework.** .NET 10 LTS is assumed, and partial properties require C# 13+.
5. **Sub-workflows.** Should a workflow be callable as a node (`flow.execute-workflow`) with typed inputs and outputs that come from its trigger and a *Return* node? This is likely yes, and the contract would fit naturally.
6. **Control-plane high availability.** A single control plane is assumed, so if that Pi dies, scheduling stops but agents survive and reconnect. Is that acceptable, or should storage be Postgres with a standby?
7. **Agent transport.** gRPC (proposed: typed, streaming, and works with Native AOT) or SignalR (already used for the editor)? gRPC on ASP.NET Core runs fine on `linux-arm64`.

---

## 11. Suggested build order

1. `Abstractions` + generator + unit tests on the generated descriptors and binders.
2. `Workflows` model and validator, plus `Engine` with manual runs, tested with a handful of core nodes (Manual, Set, If, Merge, HTTP).
3. `Server`: REST API, SignalR, SQLite persistence, the Schedule and Webhook triggers.
4. `web/` editor: palette from descriptors, React Flow canvas with typed handles, side panel, run inspector.
5. Plugin packages through RunCS-style isolation.
6. gRPC worker protocol (section 8.2), first with the control plane's in-process local agent, then `NodeGraph.Agent` on the Pis: placement, leases, `spread` item partitioning.
7. Python runtime on agents, the MCP bridge, and the `ai.agent` node.

**Status (2026-11-26):** steps 1 and 4 are done. Step 2 is done: `NodeGraph.Engine` has the executor, expressions, run service and the in-process `LocalNodeDispatcher`. Step 3 is partly done: the REST API, the Schedule and Webhook triggers, and JSON file storage for workflows and runs are built. SignalR and SQLite are not; the editor polls `GET /api/runs/{id}`.

**How the engine dispatches.** The executor resolves everything a node needs into a self-contained `NodeJob`: input items, paired Single values, evaluated expressions, parameters and credential ids. It then hands the job to `INodeDispatcher`. A job needs nothing else from the run, so an agent can execute one as-is.

Build the engine against the **dispatcher interface from step 2 onward**, even when everything runs locally. Retrofitting distribution onto an engine that assumes in-process execution is the expensive mistake to avoid.
