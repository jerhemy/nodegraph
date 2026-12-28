import { ChevronLeft, ChevronsDownUp, ChevronsUpDown, ClipboardCopy, Download, PencilRuler, Search } from 'lucide-react';
import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { api } from '../api';
import type { LogLevel, NodeDescriptor, NodeLogEntry, NodeRunRecord, RunRecord, RunSummary } from '../types';
import { formatDuration, formatWhen, Items } from './RunPanel';

type LevelFilter = 'all' | 'information' | 'warning' | 'error';
type View = 'nodes' | 'timeline';

const levelRank: Record<LogLevel, number> = { trace: 0, debug: 1, information: 2, warning: 3, error: 4, critical: 5 };
const levelLabel: Record<LogLevel, string> = { trace: 'trace', debug: 'debug', information: 'info', warning: 'warn', error: 'error', critical: 'crit' };
const minRank: Record<LevelFilter, number> = { all: 0, information: 2, warning: 3, error: 4 };
const statusLabel: Record<string, string> = {
  queued: 'Queued', running: 'Running', succeeded: 'Succeeded', failed: 'Failed', cancelled: 'Cancelled', skipped: 'Skipped',
};

/** Milliseconds from the run's start, as "+1.234 s" or "+56 ms". */
function offset(at: string, start: number) {
  const ms = Math.max(0, new Date(at).getTime() - start);
  return ms < 1000 ? `+${Math.round(ms)} ms` : `+${(ms / 1000).toFixed(3)} s`;
}

function nodeOrder(run: RunRecord) {
  return Object.values(run.nodes).sort((a, b) =>
    a.startedAt.localeCompare(b.startedAt) || (a.nodeId === run.triggerNodeId ? -1 : b.nodeId === run.triggerNodeId ? 1 : 0));
}

function allLines(run: RunRecord) {
  return nodeOrder(run).flatMap((n) => (n.logs ?? []).map((l) => ({ node: n, entry: l })))
    .sort((a, b) => a.entry.at.localeCompare(b.entry.at));
}

function asText(run: RunRecord) {
  const start = new Date(run.startedAt).getTime();
  const lines = [
    `Run ${run.id} of "${run.workflowName}" (${run.workflowId} r${run.workflowRevision})`,
    `${statusLabel[run.status]} · ${run.mode} · started ${new Date(run.startedAt).toISOString()} · ${formatDuration(run.durationMs)}`,
    ...(run.error ? [`Error: ${run.error.message}`] : []),
    '',
  ];
  for (const node of nodeOrder(run)) {
    lines.push(`== ${node.name} [${node.type}] ${statusLabel[node.status]}${node.durationMs !== undefined ? ` in ${formatDuration(node.durationMs)}` : ''}`);
    for (const l of node.logs ?? []) lines.push(`  ${offset(l.at, start).padEnd(11)} ${levelLabel[l.level].padEnd(5)} ${l.source.padEnd(6)} ${l.message}`);
    if (node.error?.details) lines.push('  ' + node.error.details.replaceAll('\n', '\n  '));
  }
  return lines.join('\n');
}

function LogLines({ entries, start, showNode, recorded }: {
  entries: { node?: NodeRunRecord; entry: NodeLogEntry }[];
  start: number;
  showNode?: boolean;
  /** How many lines exist before filtering, to tell "filtered out" from "nothing recorded". */
  recorded: number;
}) {
  if (entries.length === 0) {
    return (
      <p className="muted small log-empty">
        {recorded === 0 ? 'No log lines were recorded (runs from before engine logging have none).' : 'No log lines match the filters.'}
      </p>
    );
  }
  return (
    <div className="log-table" role="table" aria-label="Log lines">
      {entries.map(({ node, entry }, i) => (
        <div key={i} className={`log-line level-${entry.level}`} role="row">
          <span className="log-time" role="cell" title={new Date(entry.at).toLocaleString()}>{offset(entry.at, start)}</span>
          <span className={`log-level level-${entry.level}`} role="cell">{levelLabel[entry.level]}</span>
          <span className={`log-source source-${entry.source}`} role="cell" title={entry.source === 'engine' ? 'Written by the engine' : 'Logged by the node'}>{entry.source}</span>
          {showNode && <span className="log-node" role="cell">{node?.name}</span>}
          <span className="log-message" role="cell">{entry.message}</span>
        </div>
      ))}
    </div>
  );
}

function TimelineBar({ node, start, total }: { node: NodeRunRecord; start: number; total: number }) {
  const from = new Date(node.startedAt).getTime() - start;
  const length = node.durationMs ?? (Date.now() - new Date(node.startedAt).getTime());
  const left = total > 0 ? Math.min(100, (from / total) * 100) : 0;
  const width = total > 0 ? Math.max(0.8, Math.min(100 - left, (length / total) * 100)) : 100;
  return (
    <span className="timeline-track" aria-hidden="true">
      <span className={`timeline-bar run-${node.status}`} style={{ left: `${left}%`, width: `${width}%` }} />
    </span>
  );
}

interface RunLogProps {
  runId: string;
  focusNodeId?: string;
}

export function RunLog({ runId, focusNodeId }: RunLogProps) {
  const [run, setRun] = useState<RunRecord>();
  const [history, setHistory] = useState<RunSummary[]>([]);
  const [descriptors, setDescriptors] = useState<NodeDescriptor[]>([]);
  const [error, setError] = useState<string>();
  const [level, setLevel] = useState<LevelFilter>('all');
  const [query, setQuery] = useState('');
  const [failedOnly, setFailedOnly] = useState(false);
  const [showEngine, setShowEngine] = useState(true);
  const [view, setView] = useState<View>('nodes');
  const [open, setOpen] = useState<Set<string>>();
  const [copied, setCopied] = useState(false);
  const focused = useRef(false);

  const load = useCallback(async () => {
    try {
      const record = await api.getRun(runId);
      setRun(record);
      setError(undefined);
      return record;
    } catch (e) {
      setError(`Couldn't load run ${runId}: ${(e as Error).message}`);
      return undefined;
    }
  }, [runId]);

  // Load the run, then keep polling while it's in progress.
  useEffect(() => {
    let cancelled = false;
    let timer: ReturnType<typeof setTimeout>;
    const tick = async () => {
      const record = await load();
      if (!cancelled && record && (record.status === 'running' || record.status === 'queued')) timer = setTimeout(tick, 1000);
    };
    void tick();
    api.nodeTypes().then(setDescriptors).catch(() => { /* display names are optional */ });
    return () => { cancelled = true; clearTimeout(timer); };
  }, [load]);

  useEffect(() => {
    if (run?.workflowId) api.listRuns(run.workflowId, 50).then(setHistory).catch(() => { /* sidebar is optional */ });
  }, [run?.workflowId, run?.status]);

  // Initially expand failed nodes and the focused one (or everything for small runs).
  useEffect(() => {
    if (!run || open) return;
    const nodes = Object.values(run.nodes);
    setOpen(new Set(nodes.filter((n) => nodes.length <= 6 || n.status === 'failed' || n.nodeId === focusNodeId).map((n) => n.nodeId)));
  }, [run, open, focusNodeId]);

  useEffect(() => {
    if (!run || !focusNodeId || focused.current) return;
    focused.current = true;
    requestAnimationFrame(() => document.getElementById(`node-${focusNodeId}`)?.scrollIntoView({ block: 'start' }));
  }, [run, focusNodeId]);

  const start = run ? new Date(run.startedAt).getTime() : 0;
  const total = run ? (run.durationMs ?? Date.now() - start) : 0;

  const matches = useCallback((entry: NodeLogEntry) =>
    levelRank[entry.level] >= minRank[level]
    && (showEngine || entry.source !== 'engine')
    && (!query || entry.message.toLowerCase().includes(query.toLowerCase())), [level, query, showEngine]);

  const nodes = useMemo(() => (run ? nodeOrder(run) : []).filter((n) => !failedOnly || n.status === 'failed'), [run, failedOnly]);
  const descriptorFor = (type: string) => descriptors.find((d) => d.type === type);

  const toggle = (id: string) => setOpen((current) => {
    const next = new Set(current);
    if (next.has(id)) next.delete(id); else next.add(id);
    return next;
  });

  const download = () => {
    if (!run) return;
    const url = URL.createObjectURL(new Blob([JSON.stringify(run, null, 2)], { type: 'application/json' }));
    const a = Object.assign(document.createElement('a'), { href: url, download: `${run.id}.json` });
    a.click();
    URL.revokeObjectURL(url);
  };

  const copy = async () => {
    if (!run) return;
    try {
      await navigator.clipboard.writeText(asText(run));
      setCopied(true);
      setTimeout(() => setCopied(false), 1500);
    } catch {
      setError('Copying needs clipboard permission. Use Download instead.');
    }
  };

  return (
    <div className="runlog">
      <header className="toolbar">
        <a className="brand" href="#/">
          <img src="/favicon.svg" alt="" width={22} height={22} />
          <span>NodeGraph</span>
        </a>
        <a className="button back" href="#/"><ChevronLeft size={15} /> Workflows</a>
        <span className="toolbar-title">Run log</span>
        <div className="toolbar-spacer" />
        {run && (
          <a className="button" href={`#/workflows/${run.workflowId}`} title="Open the workflow in the editor" aria-label="Open workflow">
            <PencilRuler size={15} /> <span className="button-label">Open workflow</span>
          </a>
        )}
        <button className="button" onClick={() => void copy()} disabled={!run} title="Copy the whole log as text" aria-label={copied ? 'Copied' : 'Copy log as text'}>
          <ClipboardCopy size={15} /> <span className="button-label">{copied ? 'Copied' : 'Copy'}</span>
        </button>
        <button className="button" onClick={download} disabled={!run} title="Download the run record as JSON" aria-label="Download JSON">
          <Download size={15} /> <span className="button-label">JSON</span>
        </button>
      </header>

      <div className="runlog-body">
        <aside className="runlog-history" aria-label="Other runs of this workflow">
          <h4>{run?.workflowName ?? 'Runs'}</h4>
          <ul>
            {history.map((r) => (
              <li key={r.id}>
                <a className={`run-row${r.id === runId ? ' current' : ''}`} href={`#/runs/${r.id}`} title={r.error ?? r.id}>
                  <span className={`run-status run-${r.status}`}><span className="status-dot" />{statusLabel[r.status]}</span>
                  <span className="muted small">{r.mode} · {formatWhen(r.startedAt)}{r.durationMs !== undefined ? ` · ${formatDuration(r.durationMs)}` : ''}</span>
                </a>
              </li>
            ))}
          </ul>
        </aside>

        <main className="runlog-main">
          {error && <div className="run-error" role="alert">{error}</div>}
          {!run && !error && <p className="muted">Loading…</p>}

          {run && (
            <>
              <section className="runlog-summary">
                <div>
                  <h1>{run.workflowName || run.workflowId}</h1>
                  <p className="muted small mono">{run.id} · revision {run.workflowRevision}</p>
                </div>
                <dl className="run-facts">
                  <div><dt>Status</dt><dd><span className={`run-status run-${run.status}`}><span className="status-dot" />{statusLabel[run.status]}</span></dd></div>
                  <div><dt>Started</dt><dd title={new Date(run.startedAt).toLocaleString()}>{formatWhen(run.startedAt)} ({run.mode})</dd></div>
                  <div><dt>Duration</dt><dd>{run.durationMs !== undefined ? formatDuration(run.durationMs) : 'running…'}</dd></div>
                  <div><dt>Nodes</dt><dd>{Object.keys(run.nodes).length}</dd></div>
                </dl>
                {run.error && (
                  <div className="run-error" role="alert">
                    {run.error.message}
                    {run.error.nodeId && run.nodes[run.error.nodeId] && (
                      <> · <a href={`#/runs/${run.id}/${run.error.nodeId}`} onClick={(e) => {
                        e.preventDefault();
                        setOpen((s) => new Set([...(s ?? []), run.error!.nodeId!]));
                        document.getElementById(`node-${run.error!.nodeId}`)?.scrollIntoView({ behavior: 'smooth', block: 'start' });
                      }}>at {run.nodes[run.error.nodeId].name}</a></>
                    )}
                  </div>
                )}
              </section>

              <div className="runlog-controls">
                <label className="search">
                  <Search size={14} />
                  <input placeholder="Search log messages" value={query} onChange={(e) => setQuery(e.target.value)} aria-label="Search log messages" />
                </label>
                <select value={level} onChange={(e) => setLevel(e.target.value as LevelFilter)} aria-label="Minimum level">
                  <option value="all">All levels</option>
                  <option value="information">Info and above</option>
                  <option value="warning">Warnings and errors</option>
                  <option value="error">Errors only</option>
                </select>
                <label className="check"><input type="checkbox" checked={showEngine} onChange={(e) => setShowEngine(e.target.checked)} /> Engine lines</label>
                <label className="check"><input type="checkbox" checked={failedOnly} onChange={(e) => setFailedOnly(e.target.checked)} /> Failed nodes only</label>
                <div className="toolbar-spacer" />
                <div className="segmented" role="group" aria-label="View">
                  <button className={view === 'nodes' ? 'active' : ''} onClick={() => setView('nodes')}>By node</button>
                  <button className={view === 'timeline' ? 'active' : ''} onClick={() => setView('timeline')}>Chronological</button>
                </div>
                {view === 'nodes' && (
                  <>
                    <button className="icon-button" title="Expand all" aria-label="Expand all" onClick={() => setOpen(new Set(nodes.map((n) => n.nodeId)))}><ChevronsUpDown size={15} /></button>
                    <button className="icon-button" title="Collapse all" aria-label="Collapse all" onClick={() => setOpen(new Set())}><ChevronsDownUp size={15} /></button>
                  </>
                )}
              </div>

              {view === 'timeline' ? (
                <div className="runlog-card">
                  <LogLines
                    entries={allLines(run).filter(({ node, entry }) => (!failedOnly || node.status === 'failed') && matches(entry))}
                    start={start}
                    showNode
                    recorded={allLines(run).length}
                  />
                </div>
              ) : nodes.length === 0 ? (
                <p className="muted">No nodes match.</p>
              ) : nodes.map((node) => {
                const isOpen = open?.has(node.nodeId) ?? false;
                const lines = (node.logs ?? []).filter(matches);
                const descriptor = descriptorFor(node.type);
                const warnings = (node.logs ?? []).filter((l) => l.level === 'warning').length;
                const errors = (node.logs ?? []).filter((l) => levelRank[l.level] >= levelRank.error).length;
                return (
                  <section key={node.nodeId} id={`node-${node.nodeId}`} className={`runlog-card node-${node.status}${node.nodeId === focusNodeId ? ' focused' : ''}`}>
                    <button className="runlog-node-head" onClick={() => toggle(node.nodeId)} aria-expanded={isOpen}>
                      <span className={`run-status run-${node.status}`}><span className="status-dot" /></span>
                      <span className="runlog-node-name">
                        <strong>{node.name}</strong>
                        <span className="muted small">{descriptor?.displayName ?? node.type}</span>
                      </span>
                      <span className="runlog-node-facts small">
                        <span className={`status-text run-${node.status}`}>{statusLabel[node.status]}</span>
                        {node.durationMs !== undefined && <span className="muted">{formatDuration(node.durationMs)}</span>}
                        {node.attempts > 1 && <span className="muted">{node.attempts} attempts</span>}
                        {errors > 0 && <span className="count-chip error-chip">{errors} error{errors === 1 ? '' : 's'}</span>}
                        {warnings > 0 && <span className="count-chip warn-chip">{warnings} warning{warnings === 1 ? '' : 's'}</span>}
                        <span className="muted">{node.logs?.length ?? 0} line{node.logs?.length === 1 ? '' : 's'}</span>
                      </span>
                      <TimelineBar node={node} start={start} total={total} />
                    </button>

                    {isOpen && (
                      <div className="runlog-node-body">
                        {node.skipReason && <p className="muted small">Skipped: {node.skipReason}.</p>}
                        {node.error && (
                          <div className="run-error">
                            <strong>{node.error.message}</strong>
                            <span className="small muted">
                              {[node.error.type, node.error.port && `input ${node.error.port}`, node.error.itemIndex !== undefined && `item ${node.error.itemIndex}`].filter(Boolean).join(' · ')}
                            </span>
                            {node.error.details && (
                              <details>
                                <summary>Stack trace</summary>
                                <pre className="stack">{node.error.details}</pre>
                              </details>
                            )}
                          </div>
                        )}

                        <LogLines entries={lines.map((entry) => ({ entry }))} start={start} recorded={node.logs?.length ?? 0} />

                        {node.inputs && Object.keys(node.inputs).length > 0 && (
                          <details className="runlog-data">
                            <summary>Input</summary>
                            {Object.entries(node.inputs).map(([port, items]) => (
                              <div key={port}>
                                <p className="small"><strong>{descriptor?.inputs.find((p) => p.name === port)?.displayName ?? port}</strong> <span className="count-chip">{items.length}</span></p>
                                <Items items={items} total={items.length} />
                              </div>
                            ))}
                          </details>
                        )}
                        {node.outputs && Object.keys(node.outputs).length > 0 && (
                          <details className="runlog-data">
                            <summary>Output</summary>
                            {Object.entries(node.outputs).map(([port, items]) => (
                              <div key={port}>
                                <p className="small"><strong>{descriptor?.outputs.find((p) => p.name === port)?.displayName ?? port}</strong> <span className="count-chip">{node.outputCounts?.[port] ?? items.length}</span></p>
                                <Items items={items} total={node.outputCounts?.[port] ?? items.length} />
                              </div>
                            ))}
                          </details>
                        )}
                      </div>
                    )}
                  </section>
                );
              })}
            </>
          )}
        </main>
      </div>
    </div>
  );
}
