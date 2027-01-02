import { Archive, Clock, Copy, Download, FilePlus, FileUp, Hand, Play, Search, Trash2, Webhook, Workflow } from 'lucide-react';
import { useCallback, useEffect, useMemo, useState } from 'react';
import { api } from '../api';
import type { DashboardResponse, DashboardTrigger, DashboardWorkflow, RunSummary, WorkflowOrigin } from '../types';
import { BackupDialog } from './BackupDialog';
import { ImportDialog, originLabel } from './ImportDialog';
import { formatDuration, formatWhen } from './RunPanel';
import { useRunInputs, workflowInputs } from './RunInputs';
import { TopNav } from './TopNav';

type Filter = 'all' | 'active' | 'inactive' | 'failing';

const REFRESH_MS = 4000;

function formatUntil(iso: string) {
  const seconds = (new Date(iso).getTime() - Date.now()) / 1000;
  if (seconds < 60) return 'in under a minute';
  if (seconds < 3600) return `in ${Math.round(seconds / 60)} min`;
  if (seconds < 86_400) return `in ${Math.round(seconds / 3600)} h`;
  return new Date(iso).toLocaleString();
}

const runLabels: Record<string, string> = {
  queued: 'Queued', running: 'Running', succeeded: 'Succeeded', failed: 'Failed', cancelled: 'Cancelled',
};

function TriggerChip({ trigger }: { trigger: DashboardTrigger }) {
  const [icon, label] = trigger.type === 'core.schedule'
    ? [<Clock size={12} key="i" />, trigger.detail ?? 'Schedule']
    : trigger.type === 'core.webhook'
      ? [<Webhook size={12} key="i" />, trigger.detail?.split(' ')[0] + ' …/' + (trigger.detail?.split('/').pop() ?? '')]
      : trigger.type === 'core.manual-trigger'
        ? [<Hand size={12} key="i" />, 'Manual']
        : [<Workflow size={12} key="i" />, trigger.name];
  return (
    <span className={`trigger-chip${trigger.disabled ? ' disabled' : ''}`} title={`${trigger.name}${trigger.detail ? `: ${trigger.detail}` : ''}${trigger.disabled ? ' (disabled)' : ''}`}>
      {icon}<span className={trigger.type === 'core.schedule' ? 'mono' : undefined}>{label}</span>
    </span>
  );
}

/** Marks a workflow that wasn't made here: an import, or a draft a program handed over. */
function OriginChip({ origin }: { origin: WorkflowOrigin }) {
  const when = new Date(origin.at).toLocaleString();
  return (
    <span className={`trigger-chip ${origin.kind === 'draft' ? 'warn' : 'origin'}`}
      title={`${originLabel(origin)}, ${when}${origin.note ? `\n${origin.note}` : ''}${origin.kind === 'draft' ? '\nRead it through before you switch it on.' : ''}`}>
      {originLabel(origin)}
    </span>
  );
}

function RecentRuns({ runs }: { runs: RunSummary[] }) {
  if (runs.length === 0) return <span className="muted small">No runs</span>;
  // Oldest on the left, newest on the right.
  return (
    <span className="run-strip" aria-label={`Last ${runs.length} runs`}>
      {[...runs].reverse().map((r) => (
        <a key={r.id} className={`run-tick run-${r.status}`} href={`#/runs/${r.id}`}
          aria-label={`${runLabels[r.status]} run, ${formatWhen(r.startedAt)}: open its log`}
          title={`${runLabels[r.status]} · ${r.mode} · ${new Date(r.startedAt).toLocaleString()}${r.error ? `\n${r.error}` : ''}\nClick to open the run log`} />
      ))}
    </span>
  );
}

function StatTile({ label, value, detail, tone }: { label: string; value: number; detail?: string; tone?: 'ok' | 'danger' | 'accent' }) {
  return (
    <div className={`stat-tile${tone ? ` tone-${tone}` : ''}`}>
      <span className="stat-label">{label}</span>
      <span className="stat-value">{value}</span>
      {detail && <span className="stat-detail">{detail}</span>}
    </div>
  );
}

export function Dashboard() {
  const [data, setData] = useState<DashboardResponse>();
  const [error, setError] = useState<string>();
  const [query, setQuery] = useState('');
  const [filter, setFilter] = useState<Filter>('all');
  const [notice, setNotice] = useState<{ text: string; tone: 'ok' | 'error' }>();
  const [busy, setBusy] = useState<string>();
  const [importing, setImporting] = useState(false);
  const [backingUp, setBackingUp] = useState(false);
  const { ask: askInputs, dialog: inputsDialog } = useRunInputs();

  const refresh = useCallback(async () => {
    try {
      setData(await api.dashboard());
      setError(undefined);
    } catch (e) {
      setError(`Couldn't reach the NodeGraph server (${(e as Error).message}). Is NodeGraph.Server running on :5180?`);
    }
  }, []);

  useEffect(() => {
    void refresh();
    const timer = setInterval(() => { if (!document.hidden) void refresh(); }, REFRESH_MS);
    return () => clearInterval(timer);
  }, [refresh]);

  const act = async (id: string, work: () => Promise<string | void>) => {
    setBusy(id);
    try {
      const message = await work();
      if (message) setNotice({ text: message, tone: 'ok' });
      await refresh();
    } catch (e) {
      const issues = (e as { issues?: { message: string }[] }).issues;
      setNotice({ text: issues?.length ? `${(e as Error).message} ${issues.map((i) => i.message).join(' ')}` : (e as Error).message, tone: 'error' });
    } finally {
      setBusy(undefined);
    }
  };

  const toggleActive = (w: DashboardWorkflow) => act(w.id, async () => {
    await api.setActive(w.id, !w.active);
    return `${w.name} is now ${w.active ? 'inactive' : 'active'}.`;
  });

  const runNow = (w: DashboardWorkflow) => act(w.id, async () => {
    const inputs = workflowInputs(await api.getWorkflow(w.id));
    const payload = inputs.length > 0 ? await askInputs(w.id, w.name, inputs) : undefined;
    if (inputs.length > 0 && payload === undefined) return;
    await api.runSaved(w.id, payload);
    return `Started a run of ${w.name}.`;
  });

  const duplicate = (w: DashboardWorkflow) => act(w.id, async () => {
    const source = await api.getWorkflow(w.id);
    const copy = await api.createWorkflow({ ...source, id: '', revision: 0, active: false, name: `${source.name} (copy)` });
    return `Created ${copy.workflow.name}.`;
  });

  const remove = (w: DashboardWorkflow) => {
    if (!confirm(`Delete "${w.name}" and its run history? This can't be undone.`)) return;
    void act(w.id, async () => {
      await api.deleteWorkflow(w.id);
      return `Deleted ${w.name}.`;
    });
  };

  const shown = useMemo(() => {
    const q = query.trim().toLowerCase();
    return (data?.workflows ?? [])
      .filter((w) => !q || w.name.toLowerCase().includes(q) || w.triggers.some((t) => t.detail?.toLowerCase().includes(q)))
      .filter((w) => filter === 'all'
        || (filter === 'active' && w.active)
        || (filter === 'inactive' && !w.active)
        || (filter === 'failing' && w.lastRun?.status === 'failed'))
      .sort((a, b) => Number(b.active) - Number(a.active) || a.name.localeCompare(b.name));
  }, [data, filter, query]);

  const totals = data?.totals;

  return (
    <div className="dashboard">
      {inputsDialog}
      {importing && (
        <ImportDialog onClose={(count) => {
          setImporting(false);
          if (count > 0) {
            setNotice({ text: `Imported ${count} workflow${count === 1 ? '' : 's'}, inactive.`, tone: 'ok' });
            void refresh();
          }
        }} />
      )}
      {backingUp && <BackupDialog onClose={() => setBackingUp(false)} />}
      <TopNav current="workflows">
        <button className="button" onClick={() => setBackingUp(true)} aria-label="Back up or restore" title="Back up this whole NodeGraph to a file, or restore it from one">
          <Archive size={15} /> <span className="hide-narrow">Backup</span>
        </button>
        <button className="button" onClick={() => setImporting(true)} aria-label="Import workflows" title="Import workflow files, or a zip of them">
          <FileUp size={15} /> <span className="hide-narrow">Import</span>
        </button>
        <a className="button primary" href="#/workflows/new" aria-label="New workflow"><FilePlus size={15} /> <span className="hide-narrow">New workflow</span></a>
      </TopNav>

      <main className="dash-main">
        <div className="dash-head">
          <h1>Workflows</h1>
          {notice && (
            <p className={`notice notice-${notice.tone}`} role="status">
              {notice.text}
              <button className="link-button" onClick={() => setNotice(undefined)} aria-label="Dismiss">Dismiss</button>
            </p>
          )}
        </div>

        {error && <div className="run-error" role="alert">{error}</div>}

        {totals && (
          <div className="stat-row">
            <StatTile label="Workflows" value={totals.workflows} />
            <StatTile label="Active" value={totals.active} tone={totals.active > 0 ? 'ok' : undefined}
              detail={totals.workflows > 0 ? `${totals.workflows - totals.active} inactive` : undefined} />
            <StatTile label="Running now" value={totals.running} tone={totals.running > 0 ? 'accent' : undefined} />
            <StatTile label="Runs, last 24 h" value={totals.runsLast24h}
              detail={totals.failedLast24h > 0 ? `${totals.failedLast24h} failed` : 'none failed'}
              tone={totals.failedLast24h > 0 ? 'danger' : undefined} />
            <StatTile label="Last run failed" value={totals.failing} tone={totals.failing > 0 ? 'danger' : undefined}
              detail={totals.failing > 0 ? 'needs attention' : 'all clear'} />
          </div>
        )}

        {data && data.workflows.length === 0 ? (
          <div className="dash-empty">
            <Workflow size={28} />
            <strong>No workflows yet</strong>
            <span className="muted">Create one, add a trigger, and connect some nodes. Or import one from a file.</span>
            <a className="button primary" href="#/workflows/new"><FilePlus size={15} /> New workflow</a>
          </div>
        ) : data && (
          <>
            <div className="dash-controls">
              <label className="search">
                <Search size={14} />
                <input placeholder="Search workflows" value={query} onChange={(e) => setQuery(e.target.value)} aria-label="Search workflows" />
              </label>
              <div className="segmented" role="group" aria-label="Filter">
                {(['all', 'active', 'inactive', 'failing'] as Filter[]).map((f) => (
                  <button key={f} className={filter === f ? 'active' : ''} onClick={() => setFilter(f)}>
                    {f[0].toUpperCase() + f.slice(1)}
                  </button>
                ))}
              </div>
              {shown.length > 0 && (
                <a className="button" href={api.exportZipUrl(shown.map((w) => w.id))} download
                  title="Download the workflows listed below as a zip of workflow files. Credentials are left out.">
                  <Download size={15} /> Export {shown.length === data.workflows.length ? 'all' : `these ${shown.length}`}
                </a>
              )}
            </div>

            <div className="wf-list" role="table" aria-label="Workflows">
              <div className="wf-row wf-header" role="row">
                <span role="columnheader">Workflow</span>
                <span role="columnheader">Active</span>
                <span role="columnheader">Last run</span>
                <span role="columnheader">Recent runs</span>
                <span role="columnheader">Next run</span>
                <span role="columnheader"><span className="visually-hidden">Actions</span></span>
              </div>

              {shown.length === 0 && <p className="muted pad">No workflows match.</p>}

              {shown.map((w) => (
                <div className={`wf-row${w.active ? ' is-active' : ''}`} role="row" key={w.id}>
                  <div className="wf-name" role="cell">
                    <a href={`#/workflows/${w.id}`}>{w.name}</a>
                    <div className="wf-meta">
                      {w.triggers.length === 0
                        ? <span className="trigger-chip warn">No trigger</span>
                        : w.triggers.map((t) => <TriggerChip key={t.nodeId} trigger={t} />)}
                      {w.origin && <OriginChip origin={w.origin} />}
                      <span className="muted small">{w.nodeCount} node{w.nodeCount === 1 ? '' : 's'}</span>
                      {w.errorCount > 0 && <span className="trigger-chip danger">{w.errorCount} problem{w.errorCount === 1 ? '' : 's'}</span>}
                    </div>
                  </div>

                  <div role="cell">
                    <button
                      className={`switch${w.active ? ' on' : ''}`}
                      role="switch"
                      aria-checked={w.active}
                      aria-label={`${w.active ? 'Deactivate' : 'Activate'} ${w.name}`}
                      title={w.active ? 'Active: schedules and webhooks fire' : w.errorCount > 0 ? 'Fix the problems to activate' : 'Inactive: only manual runs'}
                      disabled={busy === w.id}
                      onClick={() => void toggleActive(w)}
                    >
                      <span className="switch-knob" />
                    </button>
                  </div>

                  <div className="wf-last" role="cell">
                    {w.runningCount > 0 ? (
                      <a className="run-status run-running run-link" href={w.recentRuns[0] ? `#/runs/${w.recentRuns[0].id}` : undefined} title="Watch the run log">
                        <span className="status-dot" />Running{w.runningCount > 1 ? ` (${w.runningCount})` : ''}
                      </a>
                    ) : w.lastRun ? (
                      <>
                        <a className={`run-status run-${w.lastRun.status} run-link`} href={`#/runs/${w.lastRun.id}`}
                          title={`${w.lastRun.error ? `${w.lastRun.error}\n` : ''}Open the run log`}>
                          <span className="status-dot" />{runLabels[w.lastRun.status]}
                        </a>
                        <span className="muted small">
                          {w.lastRun.mode} · {formatWhen(w.lastRun.startedAt)}
                          {w.lastRun.durationMs !== undefined ? ` · ${formatDuration(w.lastRun.durationMs)}` : ''}
                        </span>
                      </>
                    ) : (
                      <span className="muted small">Never run</span>
                    )}
                  </div>

                  <div role="cell"><RecentRuns runs={w.recentRuns} /></div>

                  <div role="cell" className="small">
                    {w.nextRunAt
                      ? <span title={new Date(w.nextRunAt).toLocaleString()}>{formatUntil(w.nextRunAt)}</span>
                      : <span className="muted">{w.triggers.some((t) => t.type === 'core.schedule') ? 'Inactive' : '—'}</span>}
                  </div>

                  <div className="wf-actions" role="cell">
                    <button className="icon-button" onClick={() => void runNow(w)} disabled={busy === w.id || w.errorCount > 0}
                      title={w.errorCount > 0 ? 'Fix the problems to run' : 'Run now (saved version)'} aria-label={`Run ${w.name}`}>
                      <Play size={15} />
                    </button>
                    <button className="icon-button" onClick={() => void duplicate(w)} disabled={busy === w.id} title="Duplicate" aria-label={`Duplicate ${w.name}`}>
                      <Copy size={15} />
                    </button>
                    <a className="icon-button" href={api.exportUrl(w.id)} download
                      title="Export as a file (saved version, credentials left out)" aria-label={`Export ${w.name}`}>
                      <Download size={15} />
                    </a>
                    <button className="icon-button danger" onClick={() => remove(w)} disabled={busy === w.id} title="Delete" aria-label={`Delete ${w.name}`}>
                      <Trash2 size={15} />
                    </button>
                  </div>
                </div>
              ))}
            </div>
          </>
        )}
      </main>
    </div>
  );
}
