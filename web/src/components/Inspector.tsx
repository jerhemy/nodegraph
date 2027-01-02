import { Braces, ChevronDown, Play, Trash2 } from 'lucide-react';
import { NodeIcon } from '../icons';
import { describeType } from '../portTypes';
import type {
  CredentialSummary, CredentialTypeDescriptor, InputValue, NodeDescriptor, NodeRunRecord, RunSummary, ValidationIssue, WorkflowDefinition, WorkflowNode,
} from '../types';
import { isShown, parameterValue } from '../workflow';
import { Field } from './Field';
import { originLabel } from './ImportDialog';
import { NodeRunSection, RunHistory } from './RunPanel';

export interface IncomingConnection {
  id: string;
  port: string;
  fromNode: string;
  fromPort: string;
  /** The field it passes on; undefined for the whole item. */
  field?: string;
  /** Whether its items can have fields to choose from. */
  canPickField: boolean;
}

interface NodeInspectorProps {
  config: WorkflowNode;
  descriptor?: NodeDescriptor;
  incoming: IncomingConnection[];
  issues: ValidationIssue[];
  onChange: (update: (config: WorkflowNode) => WorkflowNode) => void;
  onDelete: () => void;
  /** Asks which field a connection passes on, opening at the given element. */
  onPickField: (connectionId: string, anchor: Element) => void;
  runRecord?: NodeRunRecord;
  runId?: string;
  running: boolean;
  onRunToHere: () => void;
  credentials: CredentialSummary[];
  credentialTypes: CredentialTypeDescriptor[];
}

export function NodeInspector({
  config, descriptor, incoming, issues, onChange, onDelete, onPickField, runRecord, runId, running, onRunToHere, credentials, credentialTypes,
}: NodeInspectorProps) {
  const setParameter = (name: string, value: unknown) =>
    onChange((c) => {
      const parameters = { ...c.parameters };
      if (value === undefined) delete parameters[name];
      else parameters[name] = value;
      return { ...c, parameters };
    });

  const setInput = (name: string, value: InputValue | undefined) =>
    onChange((c) => {
      const inputs = { ...c.inputs };
      if (!value || (value.value === undefined && value.expression === undefined)) delete inputs[name];
      else inputs[name] = value;
      return { ...c, inputs };
    });

  return (
    <aside className="inspector" aria-label="Node settings">
      <header className="inspector-header">
        <span className="node-icon"><NodeIcon name={descriptor?.icon} /></span>
        <div className="inspector-titles">
          <input
            className="title-input"
            aria-label="Node name"
            value={config.name}
            onChange={(e) => onChange((c) => ({ ...c, name: e.target.value }))}
          />
          <span className="muted small">{descriptor ? `${descriptor.displayName} · ${descriptor.type} v${descriptor.version}` : `${config.type} (not installed)`}</span>
        </div>
        <button className="icon-button" onClick={onRunToHere} disabled={running} aria-label="Run to here" title="Run up to this node">
          <Play size={16} />
        </button>
        <button className="icon-button danger" onClick={onDelete} aria-label="Delete node" title="Delete node (Del)">
          <Trash2 size={16} />
        </button>
      </header>

      <div className="inspector-body">
        {descriptor?.description && <p className="muted">{descriptor.description}</p>}

        {runRecord && <NodeRunSection record={runRecord} descriptor={descriptor} runId={runId} />}

        {issues.length > 0 && (
          <ul className="issue-list compact">
            {issues.map((i, n) => <li key={n} className={`issue issue-${i.severity}`}>{i.message}</li>)}
          </ul>
        )}

        {descriptor && descriptor.parameters.length > 0 && (
          <section>
            <h4>Parameters</h4>
            {descriptor.parameters.filter((p) => isShown(p.showWhen, config, descriptor)).map((p) => (
              <div className="field" key={p.name}>
                <label htmlFor={`p-${p.name}`}>
                  {p.displayName}{p.required && <span className="port-required">*</span>}
                </label>
                <Field
                  id={`p-${p.name}`}
                  type={p.type}
                  editor={p.editor}
                  value={parameterValue(config, p.name, p.default)}
                  onChange={(v) => setParameter(p.name, v)}
                />
                {p.description && <p className="hint">{p.description}</p>}
              </div>
            ))}
          </section>
        )}

        {descriptor && (
          <section>
            <h4>Inputs</h4>
            {descriptor.inputs.filter((p) => !p.implicit && isShown(p.showWhen, config, descriptor)).map((p) => {
              const sources = incoming.filter((c) => c.port === p.name);
              const inline = config.inputs[p.name];
              const isExpression = inline?.expression !== undefined;
              return (
                <div className="field" key={p.name}>
                  <div className="field-label-row">
                    <label htmlFor={`i-${p.name}`}>
                      {p.displayName}{p.required && <span className="port-required">*</span>}
                    </label>
                    <span className="type-chip" title={p.cardinality === 'many' ? 'Receives all items at once' : 'One item at a time'}>
                      {describeType(p.type)}{p.cardinality === 'many' ? ' · all items' : ''}
                    </span>
                  </div>
                  {sources.length > 0 ? (
                    sources.map((s) => (
                      <p className="connected" key={s.id}>
                        Connected from {s.fromNode} › {s.fromPort}
                        {s.canPickField && (
                          <button className="field-choice" title="Choose what this connection passes on"
                            aria-label={`${p.displayName} gets ${s.field ?? 'the whole item'} from ${s.fromNode}. Change`}
                            onClick={(e) => onPickField(s.id, e.currentTarget)}>
                            {s.field ? <span className="mono">{s.field}</span> : 'Whole item'} <ChevronDown size={12} />
                          </button>
                        )}
                      </p>
                    ))
                  ) : p.cardinality === 'many' ? (
                    <p className="hint">Connect a node to supply items.</p>
                  ) : (
                    <div className="inline-input">
                      {isExpression ? (
                        <input
                          id={`i-${p.name}`}
                          className="mono expression"
                          value={inline?.expression ?? ''}
                          placeholder="{{ $json.field }}"
                          onChange={(e) => setInput(p.name, { expression: e.target.value })}
                        />
                      ) : (
                        <Field
                          id={`i-${p.name}`}
                          type={p.type}
                          editor={p.editor}
                          value={inline?.value}
                          placeholder="Value, or connect a node"
                          onChange={(v) => setInput(p.name, v === undefined ? undefined : { value: v })}
                        />
                      )}
                      <button
                        className={`icon-button${isExpression ? ' active' : ''}`}
                        aria-pressed={isExpression}
                        title={isExpression ? 'Switch to a fixed value' : 'Use an expression'}
                        onClick={() => setInput(p.name, isExpression ? undefined : { expression: '{{ $json }}' })}
                      >
                        <Braces size={14} />
                      </button>
                    </div>
                  )}
                  {p.description && <p className="hint">{p.description}</p>}
                </div>
              );
            })}
            {descriptor.inputs.every((p) => p.implicit) && <p className="hint">This node has no inputs.</p>}
          </section>
        )}

        {descriptor && descriptor.credentials.length > 0 && (
          <section>
            <h4>Credentials</h4>
            {descriptor.credentials.map((c) => {
              const typeName = credentialTypes.find((t) => t.type === c.credentialType)?.displayName ?? c.credentialType;
              const options = credentials.filter((cred) => cred.type === c.credentialType);
              const current = config.credentials[c.slot];
              const missing = current && !credentials.some((cred) => cred.id === current);
              return (
                <div className="field" key={c.slot}>
                  <div className="field-label-row">
                    <label htmlFor={`c-${c.slot}`}>{typeName}{c.required && <span className="port-required">*</span>}</label>
                    <a className="small" href={`#/credentials/new?type=${encodeURIComponent(c.credentialType)}`} target="_blank" rel="noreferrer">+ New</a>
                  </div>
                  <select
                    id={`c-${c.slot}`}
                    value={current ?? ''}
                    onChange={(e) => onChange((cfg) => {
                      const next = { ...cfg.credentials };
                      if (e.target.value) next[c.slot] = e.target.value;
                      else delete next[c.slot];
                      return { ...cfg, credentials: next };
                    })}
                  >
                    <option value="">{c.required ? 'Choose a credential…' : 'None'}</option>
                    {options.map((cred) => (
                      <option key={cred.id} value={cred.id}>
                        {cred.name}{cred.fields.username ? ` (${cred.fields.username})` : ''}{cred.source === 'file' ? ' · credentials.json' : ''}
                      </option>
                    ))}
                    {missing && <option value={current}>{current} (missing)</option>}
                  </select>
                  {missing && <p className="field-warning">This credential doesn't exist any more. Pick another one.</p>}
                  {options.length === 0 && (
                    <p className="hint">No {typeName} credentials yet. Use <em>+ New</em>; this list refreshes when you come back.</p>
                  )}
                </div>
              );
            })}
          </section>
        )}

        <section>
          <h4>Settings</h4>
          <label className="check">
            <input type="checkbox" checked={config.settings.executeOnce}
              onChange={(e) => onChange((c) => ({ ...c, settings: { ...c.settings, executeOnce: e.target.checked } }))} />
            Execute once (first item only)
          </label>
          <label className="check">
            <input type="checkbox" checked={config.settings.alwaysOutputData}
              onChange={(e) => onChange((c) => ({ ...c, settings: { ...c.settings, alwaysOutputData: e.target.checked } }))} />
            Always output data
          </label>
          <label className="check">
            <input type="checkbox" checked={!!config.disabled}
              onChange={(e) => onChange((c) => ({ ...c, disabled: e.target.checked || undefined }))} />
            Disabled
          </label>
          <div className="field">
            <label htmlFor="notes">Notes</label>
            <textarea id="notes" rows={3} value={config.notes ?? ''} onChange={(e) => onChange((c) => ({ ...c, notes: e.target.value || undefined }))} />
          </div>
        </section>
      </div>
    </aside>
  );
}

interface WorkflowInspectorProps {
  workflow: WorkflowDefinition;
  issues: ValidationIssue[];
  onChange: (update: (w: WorkflowDefinition) => WorkflowDefinition) => void;
  onSelectNode: (id: string) => void;
  runs: RunSummary[];
  currentRunId?: string;
  onOpenRun: (runId: string) => void;
}

export function WorkflowInspector({ workflow, issues, onChange, onSelectNode, runs, currentRunId, onOpenRun }: WorkflowInspectorProps) {
  return (
    <aside className="inspector" aria-label="Workflow settings">
      <header className="inspector-header">
        <div className="inspector-titles">
          <strong>Workflow</strong>
          <span className="muted small">{workflow.id ? `${workflow.id} · revision ${workflow.revision}` : 'Not saved yet'}</span>
        </div>
      </header>
      <div className="inspector-body">
        {workflow.origin && (
          <section className={`origin-note${workflow.origin.kind === 'draft' ? ' draft' : ''}`}>
            <strong>{originLabel(workflow.origin)}</strong>
            <span className="muted small"> · {new Date(workflow.origin.at).toLocaleString()}</span>
            {workflow.origin.note && <p>{workflow.origin.note}</p>}
            <p className="hint">
              {workflow.origin.kind === 'draft'
                ? 'This workflow was written by a program, not by you. Read every node before you switch it on, above all the ones that send, fetch or run something.'
                : 'This workflow came from a file. Check what its nodes do, and that each has the credential you mean, before you switch it on.'}
            </p>
          </section>
        )}
        <section>
          <div className="field">
            <label htmlFor="wf-tz">Timezone</label>
            <input id="wf-tz" placeholder="e.g. America/Chicago" value={workflow.settings?.timezone ?? ''}
              onChange={(e) => onChange((w) => ({ ...w, settings: { ...w.settings, timezone: e.target.value || undefined } }))} />
            <p className="hint">Used by Schedule triggers that don't set their own.</p>
          </div>
          <label className="check">
            <input type="checkbox" checked={workflow.active} onChange={(e) => onChange((w) => ({ ...w, active: e.target.checked }))} />
            Active
          </label>
          <p className="hint">When active and saved, Schedule triggers fire on their cron and Webhook triggers answer at <code>/hooks/{workflow.id || '<id>'}/&lt;path&gt;</code>.</p>
        </section>
        <section>
          <h4>Problems</h4>
          {issues.length === 0 ? (
            <p className="muted">No problems found.</p>
          ) : (
            <ul className="issue-list">
              {issues.map((i, n) => (
                <li key={n} className={`issue issue-${i.severity}`}>
                  {i.nodeId ? <button className="link-button" onClick={() => onSelectNode(i.nodeId!)}>{i.message}</button> : i.message}
                </li>
              ))}
            </ul>
          )}
        </section>
        {workflow.id && (
          <section>
            <h4>Runs</h4>
            <RunHistory runs={runs} currentRunId={currentRunId} onOpen={onOpenRun} />
          </section>
        )}
        <section>
          <h4>Tips</h4>
          <ul className="tips">
            <li>Drag nodes from the left, or click one to add it.</li>
            <li>Drag from an output dot to an input dot to connect. Links between types that don't fit are refused.</li>
            <li>Square handles receive all items at once; round ones get one item at a time.</li>
            <li>Run executes the editor's current state, saved or not. Select a node to see its output.</li>
            <li>Expressions: <code>{'{{ $json.field }}'}</code>, <code>{"{{ $('Node').item.json.x }}"}</code>.</li>
            <li>Ctrl+S saves, Ctrl+Enter runs. Delete removes the selection.</li>
          </ul>
        </section>
      </div>
    </aside>
  );
}
