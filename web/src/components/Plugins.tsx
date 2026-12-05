import { CircleAlert, FileCode2, FolderOpen, LoaderCircle, Package, Pencil, Plus, RotateCw, ShieldCheck, Store, Wrench } from 'lucide-react';
import { useCallback, useEffect, useState } from 'react';
import { api } from '../api';
import type { PluginState, PluginStatus } from '../types';
import { PluginBrowser } from './PluginBrowser';
import { formatDuration, formatWhen } from './RunPanel';
import { TopNav } from './TopNav';

const stateLabels: Record<PluginState, string> = {
  loaded: 'Loaded',
  needsApproval: 'Needs approval',
  building: 'Building…',
  built: 'Built',
  failed: 'Failed',
  removed: 'Removed',
};

function PluginCard({ plugin, busy, onApprove, onRebuild }: {
  plugin: PluginStatus;
  busy: boolean;
  onApprove: () => void;
  onRebuild: () => void;
}) {
  const [showAll, setShowAll] = useState(false);
  const errors = plugin.diagnostics.filter((d) => d.severity === 'error');
  const warnings = plugin.diagnostics.filter((d) => d.severity === 'warning');
  const dependencies = plugin.resolved.filter((r) => r.kind === 'dependency');
  const file = plugin.path.split(/[\\/]/).pop();

  return (
    <section className={`plugin-card state-${plugin.state}`} aria-label={plugin.title ?? plugin.name}>
      <header className="plugin-head">
        <span className="cred-icon">{plugin.kind === 'file' ? <FileCode2 size={16} /> : <FolderOpen size={16} />}</span>
        <div className="cred-main">
          <div className="plugin-title">
            <strong>{plugin.title ?? plugin.name}</strong>
            {plugin.version && <span className="muted small">v{plugin.version}</span>}
            <span className={`plugin-state state-${plugin.state}`}>
              {plugin.state === 'building' && <LoaderCircle size={12} className="spin" />}
              {stateLabels[plugin.state]}
            </span>
          </div>
          <p className="muted small plugin-sub">
            {plugin.description ?? (plugin.kind === 'file' ? 'Single-file plugin' : 'Folder plugin (build output)')}
            {' · '}<code title={plugin.path}>{plugin.kind === 'file' ? file : `${plugin.name}/`}</code>
            {plugin.sdkVersion && <> · SDK {plugin.sdkVersion}</>}
            {plugin.builtAt && plugin.kind === 'file' && <> · built {formatWhen(plugin.builtAt)}{plugin.buildMs ? ` in ${formatDuration(plugin.buildMs)}` : ''}</>}
            {plugin.loadedAt && <> · loaded {formatWhen(plugin.loadedAt)}</>}
            {plugin.loadedVersion && <> · <strong>running v{plugin.loadedVersion}</strong></>}
            {plugin.retiring.length > 0 && (
              <span title="Unloaded, and freed from memory as soon as nothing uses it (e.g. when a run that started on it finishes)">
                {' · '}freeing {plugin.retiring.map((r) => `v${r.version ?? '?'}`).join(', ')}
              </span>
            )}
          </p>
        </div>
        {plugin.kind === 'file' && (
          <div className="plugin-actions">
            {plugin.state !== 'removed' && (
              <a className="button small" href={`#/plugins/edit/${encodeURIComponent(plugin.name)}`} title="Edit the plugin's code">
                <Pencil size={14} /> Edit
              </a>
            )}
            {plugin.state === 'needsApproval' && (
              <button className="button primary small" onClick={onApprove} disabled={busy}>
                <ShieldCheck size={14} /> Approve &amp; build
              </button>
            )}
            {plugin.state !== 'needsApproval' && plugin.state !== 'removed' && (
              <button className="button small" onClick={onRebuild} disabled={busy || plugin.state === 'building'}
                title="Rebuild from scratch and re-resolve packages (refreshes the lock file)">
                <RotateCw size={14} /> Rebuild
              </button>
            )}
          </div>
        )}
      </header>

      {plugin.message && plugin.state !== 'loaded' && (
        <p className={`plugin-message${plugin.state === 'failed' ? ' error' : ''}`}>{plugin.message}</p>
      )}

      {errors.length > 0 && (
        <ul className="plugin-diagnostics">
          {errors.map((d, i) => (
            <li key={i}>
              <CircleAlert size={13} />
              <span>
                {d.line !== undefined && <code>{file}:{d.line}{d.column !== undefined ? `:${d.column}` : ''}</code>}{' '}
                {d.code && <span className="muted">{d.code} </span>}{d.message}
              </span>
            </li>
          ))}
        </ul>
      )}

      {plugin.state === 'failed' && plugin.logTail && (
        <details className="plugin-log">
          <summary>Build output</summary>
          <pre className="stack">{plugin.logTail}</pre>
        </details>
      )}

      <div className="plugin-grid">
        {plugin.nodeTypes.length > 0 && (
          <div>
            <h4>Nodes</h4>
            <div className="wf-meta">{plugin.nodeTypes.map((t) => <span key={t} className="trigger-chip mono">{t}</span>)}</div>
          </div>
        )}
        {plugin.kind === 'file' && (
          <div>
            <h4>Packages</h4>
            {plugin.packages.length === 0 ? (
              <p className="muted small">None besides the Nodecraft SDK.</p>
            ) : (
              <div className="wf-meta">
                {plugin.packages.map((p) => (
                  <span key={p.id} className={`trigger-chip${p.approved ? ' secret' : ' warn'}`} title={p.approved ? 'Approved' : 'Not approved yet'}>
                    <Package size={11} /> {p.id} {p.version}
                  </span>
                ))}
              </div>
            )}
            {dependencies.length > 0 && (
              <p className="small muted plugin-deps">
                Also brings in {dependencies.length} package{dependencies.length === 1 ? '' : 's'}
                {' '}<button className="link-button" onClick={() => setShowAll((v) => !v)}>{showAll ? 'hide' : 'show'}</button>
                {showAll && (
                  <span className="wf-meta">{dependencies.map((d) => <span key={d.id} className="trigger-chip">{d.id} {d.version}</span>)}</span>
                )}
              </p>
            )}
          </div>
        )}
        {(plugin.tools.length > 0 || plugin.unavailableTools.length > 0) && (
          <div>
            <h4>Tools</h4>
            <div className="wf-meta">
              {plugin.tools.map((t) => (
                <span
                  key={t.name}
                  className={`trigger-chip tool${t.approved ? ' secret' : ' warn'}`}
                  title={`${t.url}\nsha256 ${t.sha256}\n${t.downloaded ? 'Downloaded to the plugin\'s own folder' : t.approved ? 'Approved, not downloaded yet' : 'Not approved yet'}`}
                >
                  <Wrench size={11} /> {t.name} {t.version}
                  <span className="muted">· {new URL(t.url).host}{t.downloaded ? ' · downloaded' : ''}</span>
                </span>
              ))}
            </div>
            {plugin.unavailableTools.length > 0 && (
              <p className="small muted plugin-deps">
                No download for this server's platform: {plugin.unavailableTools.join(', ')}.
              </p>
            )}
          </div>
        )}
      </div>

      {warnings.length > 0 && (
        <details className="plugin-log">
          <summary>{warnings.length} compiler warning{warnings.length === 1 ? '' : 's'}</summary>
          <ul className="plugin-diagnostics warnings">
            {warnings.map((d, i) => <li key={i}><span>{d.line !== undefined && <code>{file}:{d.line}</code>} {d.code} {d.message}</span></li>)}
          </ul>
        </details>
      )}
    </section>
  );
}

export function Plugins({ browse = false }: { browse?: boolean }) {
  const [plugins, setPlugins] = useState<PluginStatus[]>();
  const [error, setError] = useState<string>();
  const [busy, setBusy] = useState<string>();

  const refresh = useCallback(async () => {
    try {
      setPlugins(await api.plugins());
      setError(undefined);
    } catch (e) {
      setError(`Couldn't load plugins: ${(e as Error).message}`);
    }
  }, []);

  // Poll faster while something is building.
  const building = plugins?.some((p) => p.state === 'building');
  useEffect(() => {
    if (browse) return;
    void refresh();
    const timer = setInterval(() => { if (!document.hidden) void refresh(); }, building ? 1500 : 5000);
    return () => clearInterval(timer);
  }, [refresh, building, browse]);

  const act = async (name: string, action: (n: string) => Promise<PluginStatus>) => {
    setBusy(name);
    try {
      await action(name);
      await refresh();
    } catch (e) {
      setError((e as Error).message);
    } finally {
      setBusy(undefined);
    }
  };

  return (
    <div className="dashboard">
      <TopNav current="plugins" />
      <main className="dash-main">
        <div className="dash-head">
          <div>
            <h1>Plugins</h1>
            <p className="muted small">
              Nodes from the plugins folder: single <code>.cs</code> files the server builds itself, or folders of build output.
              A file's <code>#:package</code> lines are its NuGet packages and its <code>#:tool</code> lines the programs it runs;
              they need your approval before anything is downloaded. Tools go in the plugin's own folder and are deleted with it.
              Adding, saving or deleting a plugin takes effect straight away, no restart needed.
            </p>
          </div>
          <a className="button primary" href="#/plugins/new"><Plus size={14} /> New plugin</a>
        </div>

        <nav className="plugin-tabs" aria-label="Plugins">
          <a href="#/plugins" className={browse ? undefined : 'active'} aria-current={browse ? undefined : 'page'}>
            <FileCode2 size={14} /> Installed{plugins ? ` (${plugins.length})` : ''}
          </a>
          <a href="#/plugins/browse" className={browse ? 'active' : undefined} aria-current={browse ? 'page' : undefined}>
            <Store size={14} /> Browse
          </a>
        </nav>

        {browse && <PluginBrowser onInstalled={() => { location.hash = '#/plugins'; }} />}

        {!browse && error && <div className="run-error" role="alert">{error}</div>}

        {!browse && plugins && plugins.length === 0 && (
          <div className="dash-empty">
            <FileCode2 size={28} />
            <strong>No plugins</strong>
            <span className="muted">Install one from <a href="#/plugins/browse">Browse</a>, write one with <a href="#/plugins/new">New plugin</a>, or put a <code>.cs</code> file with <code>[Node]</code> classes in the server's plugins folder.</span>
          </div>
        )}

        <div className="plugin-list">
          {!browse && plugins?.map((p) => (
            <PluginCard
              key={`${p.kind}:${p.name}`}
              plugin={p}
              busy={busy === p.name}
              onApprove={() => {
                const tools = p.tools.filter((t) => !t.approved);
                if (tools.length > 0 && !window.confirm(
                  `Approve ${p.title ?? p.name}? Nodecraft will download and run these programs:\n\n`
                  + tools.map((t) => `• ${t.name} ${t.version}\n  ${t.url}`).join('\n')
                  + '\n\nEach download is checked against the SHA-256 the plugin pinned. Only approve tools from sources you trust.',
                )) {
                  return;
                }
                void act(p.name, api.approvePlugin);
              }}
              onRebuild={() => void act(p.name, api.rebuildPlugin)}
            />
          ))}
        </div>
      </main>
    </div>
  );
}
