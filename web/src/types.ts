// Mirrors NodeGraph.Abstractions descriptors and NodeGraph.Workflows definitions (camelCase JSON).

export type PortKind =
  | 'any' | 'string' | 'integer' | 'number' | 'boolean' | 'dateTime' | 'duration'
  | 'json' | 'object' | 'list' | 'binary' | 'named';

export interface PortType {
  kind: PortKind;
  element?: PortType;
  schemaRef?: string;
  id?: string;
}

export type EditorKind =
  | 'auto' | 'text' | 'multiline' | 'number' | 'toggle' | 'select' | 'keyValue' | 'json' | 'code' | 'dateTime' | 'fields';

/** A value a workflow asks for when it runs, declared in its Manual Trigger's `inputs` parameter. */
export interface WorkflowInput {
  name: string;
  label?: string;
  type?: 'text' | 'multiline' | 'number' | 'boolean' | 'select';
  required?: boolean;
  default?: unknown;
  description?: string;
  options?: string[];
}

export interface EditorHint {
  kind: EditorKind;
  language?: string;
  options?: string[];
}

export interface ShowWhen {
  parameter: string;
  in: string[];
}

export type Cardinality = 'single' | 'many';

export interface PortDescriptor {
  name: string;
  displayName: string;
  type: PortType;
  cardinality: Cardinality;
  description?: string;
  required: boolean;
  primary: boolean;
  runOnEmpty: boolean;
  implicit: boolean;
  editor?: EditorHint;
  showWhen?: ShowWhen;
  /** On an output: the fields its items are known to have; absent when nothing is known. */
  fields?: { path: string; type: PortType }[];
}

export interface ParameterDescriptor {
  name: string;
  displayName: string;
  type: PortType;
  description?: string;
  required: boolean;
  default?: unknown;
  editor?: EditorHint;
  showWhen?: ShowWhen;
}

export interface CredentialDescriptor {
  slot: string;
  credentialType: string;
  required: boolean;
}

export interface NodeDescriptor {
  type: string;
  version: number;
  displayName: string;
  kind: 'action' | 'trigger';
  runsPer: 'item' | 'execution';
  inputs: PortDescriptor[];
  outputs: PortDescriptor[];
  parameters: ParameterDescriptor[];
  credentials: CredentialDescriptor[];
  category?: string;
  icon?: string;
  description?: string;
  idempotent: boolean;
  dynamicPorts: boolean;
}

export interface InputValue {
  value?: unknown;
  expression?: string;
}

export interface NodeSettings {
  executeOnce: boolean;
  alwaysOutputData: boolean;
}

export interface WorkflowNode {
  id: string;
  type: string;
  typeVersion: number;
  name: string;
  position: [number, number];
  parameters: Record<string, unknown>;
  inputs: Record<string, InputValue>;
  credentials: Record<string, string>;
  settings: NodeSettings;
  disabled?: boolean;
  notes?: string;
  policy?: unknown;
  placement?: unknown;
}

export interface PortRef {
  node: string;
  port: string;
}

export interface WorkflowConnection {
  id: string;
  from: PortRef;
  to: PortRef;
  /** The one field of each item to pass on, e.g. `body.host`; absent passes the whole item. */
  field?: string;
}

export interface WorkflowSettings {
  timezone?: string;
  [key: string]: unknown;
}

/** Where a workflow came from when it wasn't made in this editor. Set by the server; saves can't change it. */
export interface WorkflowOrigin {
  kind: 'import' | 'draft';
  /** Who handed it over, e.g. "Cortex"; absent for a file you imported. */
  by?: string;
  at: string;
  note?: string;
}

export interface WorkflowDefinition {
  id: string;
  name: string;
  revision: number;
  active: boolean;
  updatedAt?: string;
  origin?: WorkflowOrigin;
  settings?: WorkflowSettings;
  nodes: WorkflowNode[];
  connections: WorkflowConnection[];
}

export interface WorkflowSummary {
  id: string;
  name: string;
  revision: number;
  active: boolean;
  updatedAt?: string;
  nodeCount: number;
  origin?: WorkflowOrigin;
}

/** One workflow as a file for another NodeGraph: the graph and what it needs, no credential ids or secrets. */
export interface WorkflowFile {
  format: string;
  formatVersion: number;
  exportedAt?: string;
  workflow?: { name: string; settings?: WorkflowSettings; nodes: WorkflowNode[]; connections: WorkflowConnection[] };
  requires?: { type: string; typeVersion: number; plugin?: string; pluginVersion?: string }[];
  credentials?: { node: string; slot: string; type: string; label?: string }[];
  extensions?: Record<string, unknown>;
}

export interface MissingNodeType {
  type: string;
  typeVersion: number;
  plugin?: string;
  pluginVersion?: string;
  nodes: string[];
}

export interface ImportCredential {
  node: string;
  nodeName: string;
  slot: string;
  type: string;
  /** The name it had where the file was exported. */
  label?: string;
  required: boolean;
  /** A credential here with the same type and name. */
  suggested?: string;
}

/** What importing a file would do; nothing is saved by asking. */
export interface ImportCheck {
  name: string;
  nodeCount: number;
  canImport: boolean;
  error?: string;
  missing: MissingNodeType[];
  credentials: ImportCredential[];
  issues: ValidationIssue[];
}

export interface ImportRequest {
  file: WorkflowFile;
  /** Node id, then slot, then one of this server's credential ids. */
  credentials?: Record<string, Record<string, string>>;
  name?: string;
}

export interface UnpackedWorkflowFile {
  fileName: string;
  file?: WorkflowFile;
  error?: string;
}

export interface ValidationIssue {
  severity: 'error' | 'warning';
  code: string;
  message: string;
  nodeId?: string;
  connectionId?: string;
  port?: string;
}

export interface SaveWorkflowResponse {
  workflow: WorkflowDefinition;
  issues: ValidationIssue[];
}

export type RunStatus = 'queued' | 'running' | 'succeeded' | 'failed' | 'cancelled';
export type NodeRunStatus = 'running' | 'succeeded' | 'failed' | 'skipped';
export type RunMode = 'manual' | 'schedule' | 'webhook' | 'trigger';

export interface RunItem {
  json: unknown;
  binary?: Record<string, { id: string; mimeType: string; size: number; fileName?: string }>;
  pairedItem?: { inputPort: string; indexes: number[] };
}

export interface RunError {
  message: string;
  nodeId?: string;
  port?: string;
  itemIndex?: number;
  type?: string;
  /** Exception type and stack trace for unexpected failures. */
  details?: string;
}

export type LogLevel = 'trace' | 'debug' | 'information' | 'warning' | 'error' | 'critical';

export interface NodeLogEntry {
  at: string;
  level: LogLevel;
  message: string;
  /** "engine" for lines the engine wrote about the node, "node" for the node's own logging. */
  source: 'engine' | 'node';
}

export interface NodeRunRecord {
  nodeId: string;
  name: string;
  type: string;
  status: NodeRunStatus;
  startedAt: string;
  finishedAt?: string;
  durationMs?: number;
  attempts: number;
  skipReason?: string;
  error?: RunError;
  inputs?: Record<string, RunItem[]>;
  outputs?: Record<string, RunItem[]>;
  outputCounts?: Record<string, number>;
  logs?: NodeLogEntry[];
}

export interface RunRecord {
  id: string;
  workflowId: string;
  workflowName: string;
  workflowRevision: number;
  triggerNodeId?: string;
  mode: RunMode;
  status: RunStatus;
  startedAt: string;
  finishedAt?: string;
  durationMs?: number;
  error?: RunError;
  /** What the run's Workflow Output nodes returned; absent while it runs, when it failed, or when none ran. */
  result?: unknown;
  nodes: Record<string, NodeRunRecord>;
}

export interface RunSummary {
  id: string;
  workflowId: string;
  mode: RunMode;
  status: RunStatus;
  startedAt: string;
  finishedAt?: string;
  durationMs?: number;
  error?: string;
}

export interface StartRunOptions {
  triggerNodeId?: string;
  targetNodeId?: string;
  payload?: unknown;
}

export interface DashboardTrigger {
  nodeId: string;
  name: string;
  type: string;
  detail?: string;
  disabled: boolean;
}

export interface DashboardWorkflow {
  id: string;
  name: string;
  revision: number;
  active: boolean;
  updatedAt?: string;
  nodeCount: number;
  errorCount: number;
  triggers: DashboardTrigger[];
  lastRun?: RunSummary;
  recentRuns: RunSummary[];
  runningCount: number;
  runsLast24h: number;
  failedLast24h: number;
  nextRunAt?: string;
  origin?: WorkflowOrigin;
}

export interface DashboardTotals {
  workflows: number;
  active: number;
  running: number;
  failing: number;
  runsLast24h: number;
  failedLast24h: number;
}

export interface DashboardResponse {
  totals: DashboardTotals;
  workflows: DashboardWorkflow[];
}

export interface CredentialFieldDescriptor {
  name: string;
  displayName: string;
  description?: string;
  secret: boolean;
  multiline: boolean;
  required: boolean;
}

export interface CredentialTypeDescriptor {
  type: string;
  displayName: string;
  description?: string;
  fields: CredentialFieldDescriptor[];
}

export interface CredentialSummary {
  id: string;
  name: string;
  type: string;
  /** "store" (managed in the editor, encrypted) or "file" (data/credentials.json, read-only here). */
  source: 'store' | 'file';
  createdAt?: string;
  updatedAt?: string;
  /** Non-secret field values. Secret values aren't here: api.credentialSecrets fetches them. */
  fields: Record<string, string>;
  /** Secret fields that have a saved value. */
  secretsSet: string[];
  usedBy: string[];
}

/** Secret fields: leave out to keep, "" to clear, a value to replace. */
export interface SaveCredentialRequest {
  name: string;
  type: string;
  fields: Record<string, string | null>;
}

export type PluginState = 'loaded' | 'needsApproval' | 'building' | 'built' | 'failed' | 'removed';

export interface PluginDiagnostic {
  message: string;
  line?: number;
  column?: number;
  code?: string;
  severity: 'error' | 'warning';
}

export interface PluginTool {
  name: string;
  version: string;
  platform: string;
  url: string;
  sha256: string;
  approved: boolean;
  downloaded: boolean;
}

export interface PluginStatus {
  name: string;
  /** A readable name (`#:property Title=`), shown instead of the file name when set. */
  title?: string;
  /** "file": a single .cs file the server builds; "folder": build output placed in the plugins folder. */
  kind: 'file' | 'folder';
  path: string;
  state: PluginState;
  restartRequired: boolean;
  message?: string;
  version?: string;
  /** The version serving nodes now, when a different one is on disk (building, failed or awaiting approval). */
  loadedVersion?: string;
  loadedAt?: string;
  description?: string;
  sdkVersion?: string;
  nodeTypes: string[];
  packages: { id: string; version: string; approved: boolean }[];
  /** Programs it downloads (its #:tool lines for the server's platform), pinned to a URL and SHA-256. */
  tools: PluginTool[];
  /** Tools it declares with no download for the server's platform. */
  unavailableTools: string[];
  resolved: { id: string; version: string; kind: 'direct' | 'dependency' | 'host' }[];
  diagnostics: PluginDiagnostic[];
  logTail?: string;
  builtAt?: string;
  buildMs?: number;
  /** Replaced versions still in memory: a run that started on them is still going, or they're being freed. */
  retiring: { name: string; kind: string; version?: string; since: string }[];
}

/** A single-file plugin's source; `exists` is false for a new plugin's template. */
export interface PluginSource {
  name: string;
  text: string;
  path: string;
  exists: boolean;
}

/** A compiler error or warning found as you type: offsets are UTF-16, lines and columns 1-based. */
export interface CodeDiagnostic {
  severity: 'error' | 'warning';
  code?: string;
  message: string;
  start: number;
  length: number;
  line: number;
  column: number;
  endLine: number;
  endColumn: number;
}

export interface CodeCompletionItem {
  label: string;
  kind: string;
  detail?: string;
  filterText: string;
  sortText: string;
  insertText: string;
}

/** Completions at a position: each replaces `length` characters from `start`. */
export interface CodeCompletions {
  start: number;
  length: number;
  items: CodeCompletionItem[];
}

export interface CodeHover {
  text: string;
  start: number;
  length: number;
}

export const descriptorKey = (type: string, version: number) => `${type}@${version}`;

/** A plugin offered by a plugin repository (a folder with a .cs file and a README), and whether it's installed here. */
export interface CatalogPlugin {
  repository: string;
  name: string;
  title?: string;
  version?: string;
  description?: string;
  summary?: string;
  readme?: string;
  packages: string[];
  tools: string[];
  unavailableTools: string[];
  url: string;
  installedVersion?: string;
  installed: boolean;
  updateAvailable: boolean;
}

export interface CatalogRepository {
  name: string;
  url: string;
  commit?: string;
  error?: string;
}

export interface PluginCatalog {
  repositories: CatalogRepository[];
  plugins: CatalogPlugin[];
  fetchedAt: string;
}

/** How many of each thing an install or a backup holds. */
export interface BackupContents {
  workflows: number;
  credentials: number;
  runs: number;
  plugins: number;
}

/** A backup that was uploaded and waits to replace what is here when NodeGraph restarts. */
export interface StagedRestore {
  backup: {
    createdAt: string;
    version?: string;
    runs: boolean;
    files: boolean;
    contents: BackupContents;
  };
  /** What is here now, and would be replaced. */
  current: BackupContents;
  warnings: string[];
  /** Confirmed: the next start applies it. */
  applying: boolean;
}
