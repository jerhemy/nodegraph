import { CircleAlert, Download, ExternalLink, LoaderCircle, Package, RefreshCw, Search, Store, Wrench } from 'lucide-react';
import { useCallback, useEffect, useMemo, useState } from 'react';
import { api } from '../api';
import type { CatalogPlugin, PluginCatalog } from '../types';
import { Markdown } from './Markdown';
import { formatWhen } from './RunPanel';

// The same rule as the server's PluginCatalog.Matches: every word somewhere in the name, title, description or README.
function matches(plugin: CatalogPlugin, query: string) {
  const haystack = [plugin.name, plugin.title, plugin.description, plugin.readme, plugin.repository, ...plugin.packages, ...plugin.tools]
    .filter(Boolean).join('\n').toLowerCase();
  return query.toLowerCase().split(/\s+/).filter(Boolean).every((word) => haystack.includes(word));
}

// A repository on GitHub links there; a folder on the server is just shown.
const isWeb = (url: string) => /^https?:\/\//i.test(url);

function CatalogCard({ plugin, busy, onInstall }: { plugin: CatalogPlugin; busy: boolean; onInstall: () => void }) {
  const [open, setOpen] = useState(false);
  const unavailable = plugin.unavailableTools.length > 0;

  return (
    <section className="plugin-card catalog-card" aria-label={plugin.title ?? plugin.name}>
      <header className="plugin-head">
        <span className="cred-icon"><Store size={16} /></span>
        <div className="cred-main">
          <div className="plugin-title">
            <strong>{plugin.title ?? plugin.name}</strong>
            {plugin.title && <code className="muted small" title="Installed as this file name">{plugin.name}.cs</code>}
            {plugin.version && <span className="muted small">v{plugin.version}</span>}
            {plugin.installed && (
              <span className={`plugin-state ${plugin.updateAvailable ? 'state-needsApproval' : 'state-loaded'}`}>
                {plugin.updateAvailable
                  ? `Installed${plugin.installedVersion ? ` v${plugin.installedVersion}` : ''} · update available`
                  : 'Installed'}
              </span>
            )}
          </div>
          <p className="muted small plugin-sub">
            {plugin.summary ?? 'No description.'}
          </p>
          <p className="muted small plugin-sub">
            {isWeb(plugin.url)
              ? <a href={plugin.url} target="_blank" rel="noreferrer">{plugin.repository}/{plugin.name} <ExternalLink size={11} /></a>
              : <code title="A folder on the server">{plugin.url}</code>}
          </p>
        </div>
        <div className="plugin-actions">
          {plugin.readme && (
            <button className="button small" onClick={() => setOpen((v) => !v)} aria-expanded={open}>
              {open ? 'Hide README' : 'README'}
            </button>
          )}
          {(!plugin.installed || plugin.updateAvailable) && (
            <button className="button primary small" onClick={onInstall} disabled={busy}
              title={unavailable ? `Has no download for this server's platform: ${plugin.unavailableTools.join(', ')}` : undefined}>
              {busy ? <LoaderCircle size={14} className="spin" /> : <Download size={14} />} {plugin.installed ? 'Update' : 'Install'}
            </button>
          )}
        </div>
      </header>

      {(plugin.packages.length > 0 || plugin.tools.length > 0) && (
        <div className="wf-meta catalog-needs">
          {plugin.packages.map((p) => <span key={p} className="trigger-chip"><Package size={11} /> {p}</span>)}
          {plugin.tools.map((t) => <span key={t} className="trigger-chip tool"><Wrench size={11} /> {t}</span>)}
        </div>
      )}
      {unavailable && (
        <p className="plugin-message">No download for this server's platform: {plugin.unavailableTools.join(', ')}. It won't load here.</p>
      )}

      {open && plugin.readme && <div className="catalog-readme"><Markdown text={plugin.readme} /></div>}
    </section>
  );
}

/** Plugins from the configured repositories, to search and install. */
export function PluginBrowser({ onInstalled }: { onInstalled: (name: string) => void }) {
  const [catalog, setCatalog] = useState<PluginCatalog>();
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string>();
  const [query, setQuery] = useState('');
  const [busy, setBusy] = useState<string>();

  const load = useCallback(async (refresh: boolean) => {
    setLoading(true);
    try {
      setCatalog(await api.pluginCatalog(refresh));
      setError(undefined);
    } catch (e) {
      setError(`Couldn't read the plugin repositories: ${(e as Error).message}`);
    } finally {
      setLoading(false);
    }
  }, []);

  useEffect(() => { void load(false); }, [load]);

  const shown = useMemo(() => catalog?.plugins.filter((p) => matches(p, query)) ?? [], [catalog, query]);

  const install = async (plugin: CatalogPlugin) => {
    const needs = [
      ...plugin.packages.map((p) => `• NuGet package ${p}`),
      ...plugin.tools.map((t) => `• program ${t}`),
    ];
    const message = `${plugin.installed ? 'Update' : 'Install'} ${plugin.title ?? plugin.name} from ${plugin.repository}?\n\n`
      + 'A plugin is C# code that runs inside NodeGraph with its permissions. Only install plugins you trust.'
      + (plugin.installed ? '\n\nThis replaces your copy of the plugin, including any changes you made to it.' : '')
      + (needs.length > 0 ? `\n\nIt also needs these, which you approve on the Plugins page before anything is downloaded:\n${needs.join('\n')}` : '');
    if (!window.confirm(message)) return;

    setBusy(`${plugin.repository}/${plugin.name}`);
    try {
      await api.installPlugin(plugin.repository, plugin.name, plugin.installed);
      onInstalled(plugin.name);
    } catch (e) {
      setError((e as Error).message);
    } finally {
      setBusy(undefined);
    }
  };

  return (
    <div className="catalog">
      <div className="catalog-toolbar">
        <label className="search">
          <Search size={14} />
          <input type="search" placeholder="Search plugins" value={query} onChange={(e) => setQuery(e.target.value)} aria-label="Search plugins" autoFocus />
        </label>
        <button className="button small" onClick={() => void load(true)} disabled={loading} title="Read the repositories again">
          <RefreshCw size={14} className={loading ? 'spin' : undefined} /> Refresh
        </button>
        {catalog && (
          <span className="muted small">
            From {catalog.repositories.map((r, i) => (
              <span key={r.name}>{i > 0 && ', '}{isWeb(r.url) ? <a href={r.url} target="_blank" rel="noreferrer">{r.name}</a> : <code>{r.name}</code>}</span>
            ))} · checked {formatWhen(catalog.fetchedAt)}
          </span>
        )}
      </div>

      {error && <div className="run-error" role="alert">{error}</div>}
      {catalog?.repositories.filter((r) => r.error).map((r) => (
        <p key={r.name} className="plugin-message error"><CircleAlert size={13} /> {r.name}: {r.error}</p>
      ))}

      {!catalog && loading && <p className="muted small"><LoaderCircle size={14} className="spin" /> Reading the plugin repositories…</p>}

      {catalog && catalog.plugins.length === 0 && !catalog.repositories.some((r) => r.error) && (
        <div className="dash-empty">
          <Store size={28} />
          <strong>No plugins yet</strong>
          <span className="muted">
            {catalog.repositories.length === 0
              ? <>No plugin repositories are set up (<code>NodeGraph:Plugins:Repositories</code>).</>
              : <>Add a folder to the repository with the plugin's <code>name.cs</code> file and a <code>README.md</code>.</>}
          </span>
        </div>
      )}

      {catalog && catalog.plugins.length > 0 && shown.length === 0 && (
        <p className="muted small">No plugins match “{query}”.</p>
      )}

      <div className="plugin-list">
        {shown.map((p) => (
          <CatalogCard key={`${p.repository}/${p.name}`} plugin={p} busy={busy === `${p.repository}/${p.name}`} onInstall={() => void install(p)} />
        ))}
      </div>
    </div>
  );
}
