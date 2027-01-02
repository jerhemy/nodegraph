import type {
  CodeCompletions, CodeDiagnostic, CodeHover, CredentialSummary, CredentialTypeDescriptor, DashboardResponse, ImportCheck, ImportRequest, NodeDescriptor, PluginCatalog, PluginSource, PluginStatus, SaveCredentialRequest, RunRecord, RunSummary, SaveWorkflowResponse, StagedRestore, StartRunOptions, UnpackedWorkflowFile, ValidationIssue, WorkflowDefinition, WorkflowFile, WorkflowSummary,
} from './types';

export class ConflictError extends Error {
  constructor(message: string, readonly currentRevision: number) {
    super(message);
  }
}

/** The server refused to start a run (validation errors, or the concurrency policy). */
export class RunRefusedError extends Error {
  constructor(message: string, readonly issues: ValidationIssue[]) {
    super(message);
  }
}

async function request<T>(method: string, url: string, body?: unknown): Promise<T> {
  const response = await fetch(url, {
    method,
    headers: body === undefined ? undefined : { 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body),
  });

  // Refused runs and activations explain themselves with validation issues.
  const refusable = method === 'POST' && (url.startsWith('/api/runs') || /\/(runs|activate)$/.test(url));
  if (refusable && (response.status === 400 || response.status === 409)) {
    const refused = await response.json();
    if (refused.issues) throw new RunRefusedError(refused.error ?? 'The workflow can\'t run.', refused.issues);
  }

  if (response.status === 409) {
    const conflict = await response.json();
    throw new ConflictError(conflict.error, conflict.currentRevision);
  }

  if (!response.ok) {
    // Prefer the server's own explanation ({ error: "..." }) when it sends one.
    const detail = await response.json().then((b) => (typeof b?.error === 'string' ? b.error : undefined), () => undefined);
    throw new Error(detail ?? `${method} ${url} failed: ${response.status} ${response.statusText}`);
  }

  return response.status === 204 ? (undefined as T) : ((await response.json()) as T);
}

/** The plugin editor's language requests: cancellable, and "nothing here" (204) is undefined. */
async function code<T>(url: string, body: unknown, signal?: AbortSignal): Promise<T | undefined> {
  const response = await fetch(url, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body), signal });
  if (!response.ok) throw new Error(`POST ${url} failed: ${response.status} ${response.statusText}`);
  return response.status === 204 ? undefined : ((await response.json()) as T);
}

export const api = {
  nodeTypes: () => request<NodeDescriptor[]>('GET', '/api/node-types'),
  nodeTypesVersion: () => request<{ version: number }>('GET', '/api/node-types/version'),
  listWorkflows: () => request<WorkflowSummary[]>('GET', '/api/workflows'),
  getWorkflow: (id: string) => request<WorkflowDefinition>('GET', `/api/workflows/${encodeURIComponent(id)}`),
  createWorkflow: (workflow: WorkflowDefinition) => request<SaveWorkflowResponse>('POST', '/api/workflows', workflow),
  updateWorkflow: (workflow: WorkflowDefinition) =>
    request<SaveWorkflowResponse>('PUT', `/api/workflows/${encodeURIComponent(workflow.id)}`, workflow),
  deleteWorkflow: (id: string) => request<void>('DELETE', `/api/workflows/${encodeURIComponent(id)}`),
  validate: (workflow: WorkflowDefinition) => request<ValidationIssue[]>('POST', '/api/workflows/validate', workflow),

  /** A link that downloads the saved workflow as a file (no credentials in it). */
  exportUrl: (id: string) => `/api/workflows/${encodeURIComponent(id)}/export?download=true`,
  /** A link that downloads several workflows as a zip of such files. */
  exportZipUrl: (ids: string[]) => `/api/workflows/export?ids=${ids.map(encodeURIComponent).join(',')}`,
  /** What importing the file would do; saves nothing. */
  checkImport: (file: WorkflowFile) => request<ImportCheck>('POST', '/api/workflows/import/check', file),
  /** Saves the file as a new, inactive workflow. */
  importWorkflow: (body: ImportRequest) => request<SaveWorkflowResponse>('POST', '/api/workflows/import', body),
  /** The workflow files inside a zip; saves nothing. */
  unpackWorkflows: async (zip: Blob) => {
    const response = await fetch('/api/workflows/import/unpack', { method: 'POST', headers: { 'Content-Type': 'application/zip' }, body: zip });
    const body = await response.json().catch(() => undefined);
    if (!response.ok) throw new Error(typeof body?.error === 'string' ? body.error : `The zip couldn't be read (${response.status}).`);
    return body as UnpackedWorkflowFile[];
  },

  /** A link that downloads a backup of the whole install. It holds the credentials and the keys that decrypt them. */
  backupUrl: (runs: boolean, files: boolean) => `/api/backup?runs=${runs}&files=${files}`,
  /** Uploads a backup and unpacks it beside the live data; nothing is replaced yet. */
  stageRestore: async (zip: Blob) => {
    const response = await fetch('/api/backup/restore', { method: 'POST', headers: { 'Content-Type': 'application/zip' }, body: zip });
    const body = await response.json().catch(() => undefined);
    if (!response.ok) throw new Error(typeof body?.error === 'string' ? body.error : `The backup couldn't be read (${response.status}).`);
    return body as StagedRestore;
  },
  /** The uploaded backup that is waiting, if there is one. */
  stagedRestore: () => request<StagedRestore | undefined>('GET', '/api/backup/restore'),
  cancelRestore: () => request<void>('DELETE', '/api/backup/restore'),
  /** Confirms the uploaded backup and restarts NodeGraph, which replaces its data with it as it starts. */
  applyRestore: (inactive: boolean) =>
    request<{ restore: StagedRestore; restarting: boolean }>('POST', '/api/backup/restore/apply', { inactive, restart: true }),
  health: () => request<{ status: string }>('GET', '/api/health'),

  /** Runs the workflow as given (the editor's current state, saved or not). */
  startRun: (workflow: WorkflowDefinition, options: StartRunOptions = {}) =>
    request<{ runId: string; issues: ValidationIssue[] }>('POST', '/api/runs', { workflow, ...options }),
  getRun: (runId: string) => request<RunRecord>('GET', `/api/runs/${encodeURIComponent(runId)}`),
  listRuns: (workflowId: string, limit = 20) =>
    request<RunSummary[]>('GET', `/api/workflows/${encodeURIComponent(workflowId)}/runs?limit=${limit}`),
  cancelRun: (runId: string) => request<void>('POST', `/api/runs/${encodeURIComponent(runId)}/cancel`),
  /** Runs the saved version of a workflow. */
  runSaved: (workflowId: string, payload?: unknown) =>
    request<{ runId: string; issues: ValidationIssue[] }>('POST', `/api/workflows/${encodeURIComponent(workflowId)}/runs`, payload === undefined ? {} : { payload }),

  dashboard: () => request<DashboardResponse>('GET', '/api/dashboard'),

  plugins: () => request<PluginStatus[]>('GET', '/api/plugins'),
  approvePlugin: (name: string) => request<PluginStatus>('POST', `/api/plugins/${encodeURIComponent(name)}/approve`),
  rebuildPlugin: (name: string) => request<PluginStatus>('POST', `/api/plugins/${encodeURIComponent(name)}/rebuild`),
  plugin: (name: string) => request<PluginStatus>('GET', `/api/plugins/${encodeURIComponent(name)}`),
  /** A new plugin's starting point: an unused name (or the one given) and the template for it. */
  pluginTemplate: (name?: string) =>
    request<PluginSource>('GET', `/api/plugin-template${name ? `?name=${encodeURIComponent(name)}` : ''}`),
  pluginSource: (name: string) => request<PluginSource>('GET', `/api/plugins/${encodeURIComponent(name)}/source`),
  /** Saves the source and rebuilds the plugin straight away. `create` refuses to overwrite an existing plugin. */
  savePluginSource: (name: string, text: string, create = false) =>
    request<PluginStatus>('PUT', `/api/plugins/${encodeURIComponent(name)}/source`, { text, create }),
  deletePluginSource: (name: string) => request<void>('DELETE', `/api/plugins/${encodeURIComponent(name)}/source`),
  pluginCatalog: (refresh = false) => request<PluginCatalog>('GET', `/api/plugin-catalog${refresh ? '?refresh=true' : ''}`),
  installPlugin: (repository: string, name: string, replace = false) =>
    request<PluginStatus>('POST', '/api/plugin-catalog/install', { repository, name, replace }),
  pluginDiagnostics: (name: string, text: string, signal?: AbortSignal) =>
    code<CodeDiagnostic[]>(`/api/plugins/${encodeURIComponent(name)}/diagnostics`, { text }, signal).then((d) => d ?? []),
  pluginCompletions: (name: string, text: string, position: number, signal?: AbortSignal) =>
    code<CodeCompletions>(`/api/plugins/${encodeURIComponent(name)}/completions`, { text, position }, signal),
  pluginHover: (name: string, text: string, position: number, signal?: AbortSignal) =>
    code<CodeHover>(`/api/plugins/${encodeURIComponent(name)}/hover`, { text, position }, signal),

  credentialTypes: () => request<CredentialTypeDescriptor[]>('GET', '/api/credential-types'),
  credentials: () => request<CredentialSummary[]>('GET', '/api/credentials'),
  createCredential: (body: SaveCredentialRequest) => request<CredentialSummary>('POST', '/api/credentials', body),
  updateCredential: (id: string, body: SaveCredentialRequest) =>
    request<CredentialSummary>('PUT', `/api/credentials/${encodeURIComponent(id)}`, body),
  /** The saved secret values of one credential, by field name. */
  credentialSecrets: (id: string) => request<Record<string, string>>('GET', `/api/credentials/${encodeURIComponent(id)}/secrets`),
  deleteCredential: (id: string) => request<void>('DELETE', `/api/credentials/${encodeURIComponent(id)}`),
  setActive: (workflowId: string, active: boolean) =>
    request<SaveWorkflowResponse>('POST', `/api/workflows/${encodeURIComponent(workflowId)}/${active ? 'activate' : 'deactivate'}`),
};
