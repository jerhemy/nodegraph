import { ReactFlowProvider } from '@xyflow/react';
import '@xyflow/react/dist/style.css';
import { lazy, StrictMode, Suspense, useCallback, useEffect, useRef, useState } from 'react';
import { createRoot } from 'react-dom/client';
import { App } from './App';
import { Credentials } from './components/Credentials';
import { Dashboard } from './components/Dashboard';
import { Plugins } from './components/Plugins';
import { RunLog } from './components/RunLog';
import './styles.css';

// What the editor remembered in this browser under its old name (pane widths, run inputs) carries over.
for (const key of Object.keys(localStorage)) {
  const renamed = key.replace(/^nodecraft\./, 'nodegraph.');
  if (renamed !== key && localStorage.getItem(renamed) === null) localStorage.setItem(renamed, localStorage.getItem(key)!);
}

// The plugin editor brings a code editor along: loaded only when it's opened.
const PluginEditor = lazy(() => import('./components/PluginEditor').then((m) => ({ default: m.PluginEditor })));

type Route =
  | { page: 'dashboard' }
  | { page: 'editor'; id?: string }
  | { page: 'run'; runId: string; nodeId?: string }
  | { page: 'credentials'; selected?: string; newType?: string }
  | { page: 'plugins'; browse?: boolean }
  | { page: 'plugin'; name?: string };

// #/ → dashboard, #/workflows/new → new workflow, #/workflows/{id} → editor, #/runs/{runId}[/{nodeId}] → run log.
// Old #/{id} links still open the editor.
function parse(hash: string): Route {
  const path = hash.replace(/^#\/?/, '');
  if (path === 'workflows/new') return { page: 'editor' };
  if (path === 'plugins' || path === 'plugins/browse') return { page: 'plugins', browse: path === 'plugins/browse' };
  // #/plugins/new → a new plugin, #/plugins/edit/{name} → edit a single-file plugin.
  if (path === 'plugins/new') return { page: 'plugin' };
  const plugin = /^plugins\/edit\/([A-Za-z0-9][A-Za-z0-9._-]*)$/.exec(path);
  if (plugin) return { page: 'plugin', name: plugin[1] };
  const credentials = /^credentials(?:\/(new|cred_[A-Za-z0-9]+))?(?:\?type=([\w.-]+))?$/.exec(path);
  if (credentials) return { page: 'credentials', selected: credentials[1], newType: credentials[2] };
  const run = /^runs\/(run_[A-Za-z0-9]+)(?:\/([^/]+))?$/.exec(path);
  if (run) return { page: 'run', runId: run[1], nodeId: run[2] ? decodeURIComponent(run[2]) : undefined };
  const match = /^(?:workflows\/)?(wf_[A-Za-z0-9]+)$/.exec(path);
  return match ? { page: 'editor', id: match[1] } : { page: 'dashboard' };
}

const routeKey = (route: Route) =>
  route.page === 'dashboard' || route.page === 'credentials' || route.page === 'plugins' ? route.page
    : route.page === 'run' ? route.runId : route.page === 'plugin' ? `plugin:${route.name ?? 'new'}` : route.id ?? 'new';

function Root() {
  const [route, setRoute] = useState<Route>(() => parse(location.hash));
  // Bumped on every user navigation so "New" from a new workflow still starts fresh.
  const [visit, setVisit] = useState(0);
  const dirty = useRef(false);
  const lastHash = useRef(location.hash);

  useEffect(() => {
    const onHashChange = () => {
      if (dirty.current && !confirm('Discard unsaved changes?')) {
        history.replaceState(null, '', lastHash.current);
        return;
      }

      dirty.current = false;
      lastHash.current = location.hash;
      setRoute(parse(location.hash));
      setVisit((v) => v + 1);
    };
    window.addEventListener('hashchange', onHashChange);
    return () => window.removeEventListener('hashchange', onHashChange);
  }, []);

  // The editor rewrites the hash itself (e.g. after the first save); keep the restore point current.
  const onDirtyChange = useCallback((value: boolean) => {
    dirty.current = value;
    lastHash.current = location.hash;
  }, []);

  if (route.page === 'dashboard') return <Dashboard key={visit} />;
  if (route.page === 'plugins') return <Plugins key={visit} browse={route.browse} />;
  if (route.page === 'plugin') return <Suspense fallback={null}><PluginEditor key={`${route.name ?? 'new'}-${visit}`} name={route.name} onDirtyChange={onDirtyChange} /></Suspense>;
  // One instance across #/credentials sub-routes, so the list and messages survive opening and closing the form.
  if (route.page === 'credentials') {
    return <Credentials key="credentials" selected={route.selected} newType={route.newType} onDirtyChange={onDirtyChange} />;
  }
  if (route.page === 'run') return <RunLog key={`${routeKey(route)}-${visit}`} runId={route.runId} focusNodeId={route.nodeId} />;

  return (
    <ReactFlowProvider key={`${routeKey(route)}-${visit}`}>
      <App workflowId={route.id} onDirtyChange={onDirtyChange} />
    </ReactFlowProvider>
  );
}

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <Root />
  </StrictMode>,
);
