import { CircleAlert, CircleCheck, FileUp, TriangleAlert } from 'lucide-react';
import { useEffect, useRef, useState } from 'react';
import { api } from '../api';
import type { CredentialSummary, ImportCheck, WorkflowFile, WorkflowOrigin } from '../types';

/** A file chosen for import, from reading it to the workflow it became. */
interface Item {
  key: string;
  fileName: string;
  file?: WorkflowFile;
  check?: ImportCheck;
  /** "node/slot" to the credential picked here; '' leaves the slot empty. */
  picks: Record<string, string>;
  error?: string;
  imported?: { id: string; name: string; problems: number };
}

const pickKey = (node: string, slot: string) => `${node}/${slot}`;

/** How an imported or drafted workflow is described, here and on the Workflows page. */
export function originLabel(origin: WorkflowOrigin) {
  if (origin.kind === 'draft') return origin.by ? `Draft by ${origin.by}` : 'Draft';
  return origin.by ? `Imported by ${origin.by}` : 'Imported';
}

async function read(chosen: File): Promise<Omit<Item, 'key' | 'picks'>[]> {
  if (chosen.name.toLowerCase().endsWith('.zip')) {
    try {
      const found = await api.unpackWorkflows(chosen);
      return found.length === 0
        ? [{ fileName: chosen.name, error: 'The zip holds no workflow files.' }]
        : found.map((f) => ({ fileName: `${chosen.name} / ${f.fileName}`, file: f.file, error: f.error }));
    } catch (e) {
      return [{ fileName: chosen.name, error: (e as Error).message }];
    }
  }

  try {
    return [{ fileName: chosen.name, file: JSON.parse(await chosen.text()) as WorkflowFile }];
  } catch {
    return [{ fileName: chosen.name, error: 'The file isn\'t readable JSON.' }];
  }
}

/**
 * Imports workflow files (or a zip of them). Each is checked first: what it needs that isn't installed, and which
 * credentials to pick. An imported workflow is new and inactive.
 */
export function ImportDialog({ onClose }: { onClose: (imported: number) => void }) {
  const ref = useRef<HTMLDialogElement>(null);
  const [items, setItems] = useState<Item[]>([]);
  const [credentials, setCredentials] = useState<CredentialSummary[]>([]);
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    const dialog = ref.current;
    dialog?.showModal();
    api.credentials().then(setCredentials).catch(() => { /* the pickers stay empty */ });
    return () => dialog?.close();
  }, []);

  const choose = async (chosen: FileList | null) => {
    if (!chosen || chosen.length === 0) return;
    setBusy(true);
    try {
      const next: Item[] = [];
      for (const one of Array.from(chosen)) {
        for (const found of await read(one)) {
          const item: Item = { ...found, key: `${found.fileName}#${next.length}`, picks: {} };
          if (item.file) {
            try {
              item.check = await api.checkImport(item.file);
              for (const c of item.check.credentials) item.picks[pickKey(c.node, c.slot)] = c.suggested ?? '';
            } catch (e) {
              item.error = (e as Error).message;
            }
          }
          next.push(item);
        }
      }
      setItems(next);
    } finally {
      setBusy(false);
    }
  };

  const ready = items.filter((i) => i.file && i.check?.canImport && !i.imported);
  const done = items.filter((i) => i.imported).length;

  const importAll = async () => {
    setBusy(true);
    try {
      for (const item of ready) {
        const picked: Record<string, Record<string, string>> = {};
        for (const c of item.check!.credentials) {
          const id = item.picks[pickKey(c.node, c.slot)];
          if (id) (picked[c.node] ??= {})[c.slot] = id;
        }

        try {
          const saved = await api.importWorkflow({ file: item.file!, credentials: picked });
          const problems = saved.issues.filter((i) => i.severity === 'error').length;
          setItems((old) => old.map((o) => (o.key === item.key
            ? { ...o, error: undefined, imported: { id: saved.workflow.id, name: saved.workflow.name, problems } }
            : o)));
        } catch (e) {
          setItems((old) => old.map((o) => (o.key === item.key ? { ...o, error: (e as Error).message } : o)));
        }
      }
    } finally {
      setBusy(false);
    }
  };

  const pick = (key: string, slot: string, value: string) =>
    setItems((old) => old.map((o) => (o.key === key ? { ...o, picks: { ...o.picks, [slot]: value } } : o)));

  return (
    <dialog ref={ref} className="run-dialog import-dialog" aria-labelledby="import-dialog-title" onCancel={(e) => { e.preventDefault(); onClose(done); }}>
      <h2 id="import-dialog-title">Import workflows</h2>

      <div className="field">
        <label htmlFor="import-files">Workflow files</label>
        <input id="import-files" type="file" accept=".json,.zip,application/json,application/zip" multiple disabled={busy}
          onChange={(e) => void choose(e.target.files)} />
        <p className="hint">
          Files exported from NodeGraph (<code>.workflow.json</code>), or a zip of them. Each arrives as a new, inactive
          workflow: nothing runs until you switch it on. Credentials never travel in a file, so you pick yours here.
        </p>
      </div>

      {items.map((item) => (
        <section className="import-item" key={item.key}>
          <header>
            <strong>{item.imported?.name ?? item.check?.name ?? item.fileName}</strong>
            <span className="muted small">
              {item.check ? `${item.check.nodeCount} node${item.check.nodeCount === 1 ? '' : 's'} · ` : ''}{item.fileName}
            </span>
          </header>

          {item.imported ? (
            <p className="import-line ok">
              <CircleCheck size={14} />
              <span>
                Imported, inactive. <a href={`#/workflows/${item.imported.id}`} onClick={() => onClose(done)}>Open it</a>
                {item.imported.problems > 0 && ` to fix ${item.imported.problems} problem${item.imported.problems === 1 ? '' : 's'} before it can run.`}
              </span>
            </p>
          ) : (
            <>
              {/* What is missing is said line by line below, so the summary is only for other refusals. */}
              {(item.error ?? (item.check?.missing.length ? undefined : item.check?.error)) && (
                <p className="import-line danger"><CircleAlert size={14} /><span>{item.error ?? item.check?.error}</span></p>
              )}
              {!item.error && !!item.check?.missing.length && (
                <p className="import-line danger"><CircleAlert size={14} /><span>Install what it needs first, then import it again:</span></p>
              )}

              {item.check?.missing.map((m) => (
                <p className="import-line danger small" key={`${m.type}@${m.typeVersion}`}>
                  <span>
                    <code>{m.type}</code> v{m.typeVersion}
                    {m.plugin ? <> comes from the plugin <a href="#/plugins">{m.plugin}</a>{m.pluginVersion ? ` (${m.pluginVersion})` : ''}</> : ' isn\'t a node type this NodeGraph has'}
                    ; used by {m.nodes.join(', ')}.
                  </span>
                </p>
              ))}

              {item.check?.canImport && item.check.credentials.map((c) => {
                const key = pickKey(c.node, c.slot);
                const fitting = credentials.filter((have) => have.type === c.type || (have.source === 'file' && !have.type));
                return (
                  <div className="field" key={key}>
                    <label htmlFor={`${item.key}-${key}`}>
                      {c.nodeName}: {c.slot} <span className="muted small">({c.type}{c.label ? `, was "${c.label}"` : ''})</span>
                    </label>
                    <select id={`${item.key}-${key}`} value={item.picks[key] ?? ''} onChange={(e) => pick(item.key, key, e.target.value)}>
                      <option value="">{c.required ? 'Pick later, in the editor' : 'None'}</option>
                      {fitting.map((have) => <option key={have.id} value={have.id}>{have.name}</option>)}
                    </select>
                    {fitting.length === 0 && (
                      <p className="hint">You have no {c.type} credential yet. Import now and pick one after <a href="#/credentials">adding it</a>.</p>
                    )}
                  </div>
                );
              })}

              {item.check?.canImport && item.check.issues.filter((i) => i.code !== 'required-credential').slice(0, 4).map((i, n) => (
                <p className={`import-line small ${i.severity === 'error' ? 'danger' : 'warn'}`} key={n}>
                  <TriangleAlert size={13} /><span>{i.message}</span>
                </p>
              ))}
            </>
          )}
        </section>
      ))}

      <div className="run-dialog-actions">
        <button type="button" className="button" onClick={() => onClose(done)}>{done > 0 && ready.length === 0 ? 'Done' : 'Cancel'}</button>
        <button type="button" className="button primary" disabled={busy || ready.length === 0} onClick={() => void importAll()}>
          <FileUp size={14} /> {busy ? 'Working…' : ready.length > 1 ? `Import ${ready.length} workflows` : 'Import'}
        </button>
      </div>
    </dialog>
  );
}
