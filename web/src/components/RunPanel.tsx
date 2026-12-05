import { ScrollText } from 'lucide-react';
import { useState } from 'react';
import type { NodeDescriptor, NodeRunRecord, RunItem, RunStatus, RunSummary } from '../types';

const MAX_SHOWN = 50;

export function formatDuration(ms?: number) {
  if (ms === undefined) return '';
  if (ms < 1000) return `${Math.round(ms)} ms`;
  if (ms < 60_000) return `${(ms / 1000).toFixed(1)} s`;
  return `${Math.floor(ms / 60_000)} min ${Math.round((ms % 60_000) / 1000)} s`;
}

export function formatWhen(iso: string) {
  const date = new Date(iso);
  const seconds = (Date.now() - date.getTime()) / 1000;
  if (seconds < 60) return 'just now';
  if (seconds < 3600) return `${Math.floor(seconds / 60)} min ago`;
  if (seconds < 86_400) return `${Math.floor(seconds / 3600)} h ago`;
  return date.toLocaleString();
}

const statusLabels: Record<string, string> = {
  queued: 'Queued',
  running: 'Running',
  succeeded: 'Succeeded',
  failed: 'Failed',
  cancelled: 'Cancelled',
  skipped: 'Skipped',
};

export function Items({ items, total }: { items: RunItem[]; total: number }) {
  const [view, setView] = useState<'json' | 'table'>('json');
  if (total === 0) return <p className="muted small">No items.</p>;

  const shown = items.slice(0, MAX_SHOWN);
  const objects = shown.every((i) => i.json !== null && typeof i.json === 'object' && !Array.isArray(i.json));
  const columns = objects ? [...new Set(shown.flatMap((i) => Object.keys(i.json as object)))].slice(0, 8) : [];

  return (
    <div className="items">
      {objects && columns.length > 0 && (
        <div className="segmented" role="group" aria-label="View">
          <button className={view === 'json' ? 'active' : ''} onClick={() => setView('json')}>JSON</button>
          <button className={view === 'table' ? 'active' : ''} onClick={() => setView('table')}>Table</button>
        </div>
      )}
      {view === 'table' && objects ? (
        <div className="item-table-wrap">
          <table className="item-table">
            <thead><tr><th>#</th>{columns.map((c) => <th key={c}>{c}</th>)}</tr></thead>
            <tbody>
              {shown.map((item, i) => (
                <tr key={i}>
                  <td className="muted">{i}</td>
                  {columns.map((c) => <td key={c}>{cell((item.json as Record<string, unknown>)[c])}</td>)}
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      ) : (
        shown.map((item, i) => (
          <pre className="item-json" key={i}><span className="item-index">{i}</span>{JSON.stringify(item.json, null, 2)}</pre>
        ))
      )}
      {total > shown.length && <p className="muted small">Showing {shown.length} of {total} items.</p>}
    </div>
  );
}

function cell(value: unknown) {
  if (value === null || value === undefined) return <span className="muted">—</span>;
  if (typeof value === 'object') return <code>{JSON.stringify(value)}</code>;
  return String(value);
}

interface NodeRunSectionProps {
  record: NodeRunRecord;
  descriptor?: NodeDescriptor;
  /** The run the record belongs to, for the link to the full run log. */
  runId?: string;
}

/** The selected node's result in the run shown on the canvas. */
export function NodeRunSection({ record, descriptor, runId }: NodeRunSectionProps) {
  const portName = (ports: NodeDescriptor['outputs'] | undefined, name: string) =>
    ports?.find((p) => p.name === name)?.displayName ?? name;

  const outputPorts = descriptor?.outputs.map((o) => o.name) ?? Object.keys(record.outputs ?? {});
  const inputs = Object.entries(record.inputs ?? {});

  return (
    <section className="run-section">
      <h4>Last run</h4>
      <p className={`run-status run-${record.status}`}>
        <span className="status-dot" />
        {statusLabels[record.status]}
        {record.durationMs !== undefined && record.status !== 'running' && <span className="muted"> · {formatDuration(record.durationMs)}</span>}
        {record.attempts > 1 && <span className="muted"> · {record.attempts} attempts</span>}
      </p>
      {record.skipReason && <p className="muted">{record.skipReason}.</p>}
      {record.error && (
        <div className="run-error" role="alert">
          {record.error.message}
          {record.error.itemIndex !== undefined && <span className="muted small"> (item {record.error.itemIndex})</span>}
        </div>
      )}

      {record.status === 'succeeded' && outputPorts.map((port) => (
        <details key={port} open={outputPorts.length === 1 || (record.outputCounts?.[port] ?? 0) > 0}>
          <summary>
            {portName(descriptor?.outputs, port)} <span className="count-chip">{record.outputCounts?.[port] ?? 0}</span>
          </summary>
          <Items items={record.outputs?.[port] ?? []} total={record.outputCounts?.[port] ?? 0} />
        </details>
      ))}

      {inputs.length > 0 && (
        <details>
          <summary>Input</summary>
          {inputs.map(([port, items]) => (
            <div key={port}>
              <p className="small"><strong>{portName(descriptor?.inputs, port)}</strong> <span className="count-chip">{items.length}</span></p>
              <Items items={items} total={items.length} />
            </div>
          ))}
        </details>
      )}

      {record.logs && record.logs.length > 0 && (
        <details>
          <summary>Logs <span className="count-chip">{record.logs.length}</span></summary>
          <ul className="log-list">
            {record.logs.map((l, i) => <li key={i} className={`log-${l.level}`}><span className="muted">{new Date(l.at).toLocaleTimeString()}</span> {l.message}</li>)}
          </ul>
        </details>
      )}

      {runId && (
        <a className="link-button small" href={`#/runs/${runId}/${encodeURIComponent(record.nodeId)}`} target="_blank" rel="noopener">
          <ScrollText size={13} /> Open full run log
        </a>
      )}
    </section>
  );
}

interface RunHistoryProps {
  runs: RunSummary[];
  currentRunId?: string;
  onOpen: (runId: string) => void;
}

export function RunHistory({ runs, currentRunId, onOpen }: RunHistoryProps) {
  if (runs.length === 0) return <p className="muted">No runs yet. Click Run to try the workflow.</p>;
  return (
    <ul className="run-history">
      {runs.map((r) => (
        <li key={r.id} className="run-history-item">
          <button className={`run-row${r.id === currentRunId ? ' current' : ''}`} onClick={() => onOpen(r.id)}
            title={`${r.error ? `${r.error}\n` : ''}Show this run on the canvas`}>
            <span className={`run-status run-${r.status}`}><span className="status-dot" />{statusLabels[r.status as RunStatus]}</span>
            <span className="muted small">{r.mode} · {formatWhen(r.startedAt)}{r.durationMs !== undefined ? ` · ${formatDuration(r.durationMs)}` : ''}</span>
          </button>
          <a className="icon-button run-log-link" href={`#/runs/${r.id}`} target="_blank" rel="noopener"
            title="Open the run log in a new tab" aria-label={`Open the log of the ${statusLabels[r.status as RunStatus].toLowerCase()} run from ${formatWhen(r.startedAt)}`}>
            <ScrollText size={14} />
          </a>
        </li>
      ))}
    </ul>
  );
}
