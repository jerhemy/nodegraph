import { autocompletion, type Completion, type CompletionContext, type CompletionResult } from '@codemirror/autocomplete';
import { indentUnit, HighlightStyle, StreamLanguage, syntaxHighlighting, syntaxTree } from '@codemirror/language';
import { csharp } from '@codemirror/legacy-modes/mode/clike';
import { linter, lintGutter, type Diagnostic } from '@codemirror/lint';
import { EditorSelection, EditorState } from '@codemirror/state';
import { EditorView, hoverTooltip, keymap } from '@codemirror/view';
import { tags } from '@lezer/highlight';
import { basicSetup } from 'codemirror';
import { ArrowLeft, CircleAlert, FolderOpen, LoaderCircle, Save, ShieldCheck, Trash2, TriangleAlert } from 'lucide-react';
import { useCallback, useEffect, useRef, useState } from 'react';
import { api } from '../api';
import type { CodeDiagnostic, PluginState, PluginStatus } from '../types';
import { TopNav } from './TopNav';

const stateLabels: Record<PluginState, string> = {
  loaded: 'Loaded',
  needsApproval: 'Needs approval',
  building: 'Building…',
  built: 'Built',
  failed: 'Failed',
  removed: 'Removed',
};

const validName = /^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$/;

// Roslyn's completion kinds → CodeMirror's icons.
const completionTypes: Record<string, string> = {
  class: 'class', struct: 'class', interface: 'interface', enum: 'enum', enumMember: 'enum', delegate: 'type',
  method: 'method', property: 'property', field: 'variable', event: 'property', constant: 'constant',
  variable: 'variable', namespace: 'namespace', typeParameter: 'type', keyword: 'keyword', snippet: 'text',
};

// Colours come from CSS variables, so they follow the light and dark themes.
const highlight = HighlightStyle.define([
  { tag: [tags.keyword, tags.modifier, tags.operatorKeyword, tags.controlKeyword], color: 'var(--code-keyword)' },
  { tag: [tags.typeName, tags.className, tags.namespace], color: 'var(--code-type)' },
  { tag: [tags.string, tags.special(tags.string), tags.character], color: 'var(--code-string)' },
  { tag: [tags.number, tags.bool, tags.null, tags.atom], color: 'var(--code-number)' },
  { tag: [tags.comment, tags.lineComment, tags.blockComment], color: 'var(--code-comment)', fontStyle: 'italic' },
  { tag: [tags.meta, tags.processingInstruction], color: 'var(--code-meta)' },
  { tag: [tags.function(tags.variableName), tags.function(tags.propertyName)], color: 'var(--code-function)' },
]);

const theme = EditorView.theme({
  '&': { height: '100%', fontSize: '12.5px', backgroundColor: 'var(--panel)', color: 'var(--text)' },
  '.cm-scroller': { fontFamily: 'ui-monospace, "Cascadia Code", Consolas, Menlo, monospace', lineHeight: '1.55' },
  '.cm-gutters': { backgroundColor: 'var(--panel-2)', color: 'var(--muted)', borderRight: '1px solid var(--border)' },
  '.cm-activeLine': { backgroundColor: 'color-mix(in srgb, var(--panel-2) 70%, transparent)' },
  '.cm-activeLineGutter': { backgroundColor: 'var(--panel-2)', color: 'var(--text)' },
  '&.cm-focused .cm-selectionBackground, .cm-selectionBackground, ::selection': { backgroundColor: 'var(--accent-soft) !important' },
  '.cm-cursor': { borderLeftColor: 'var(--text)' },
  '.cm-tooltip': { backgroundColor: 'var(--panel)', border: '1px solid var(--border)', borderRadius: '6px', boxShadow: 'var(--shadow)' },
  '.cm-tooltip-autocomplete > ul > li[aria-selected]': { backgroundColor: 'var(--accent-soft)', color: 'var(--text)' },
  '.cm-completionDetail': { color: 'var(--muted)', fontStyle: 'normal', marginLeft: '12px' },
  '.cm-panels': { backgroundColor: 'var(--panel-2)', color: 'var(--text)' },
});

/** Inside a comment, string or `#:` directive: no completion while typing there. */
function inCommentOrString(context: CompletionContext) {
  const line = context.state.doc.lineAt(context.pos);
  if (line.text.trimStart().startsWith('#:')) return true;
  const node = syntaxTree(context.state).resolveInner(context.pos, -1);
  return /comment|string/i.test(node.name);
}

function hoverDom(text: string) {
  const dom = document.createElement('div');
  dom.className = 'code-hover';
  const [signature, ...rest] = text.split('\n\n');
  const code = document.createElement('pre');
  code.textContent = signature;
  dom.appendChild(code);
  if (rest.length > 0) {
    const docs = document.createElement('p');
    docs.textContent = rest.join('\n\n');
    dom.appendChild(docs);
  }
  return dom;
}

/** Edits a single-file plugin: errors as you type, completion and hover come from the server's C# language service. */
export function PluginEditor({ name: initialName, onDirtyChange }: { name?: string; onDirtyChange?: (dirty: boolean) => void }) {
  const host = useRef<HTMLDivElement>(null);
  const view = useRef<EditorView>(null);
  const [isNew, setIsNew] = useState(initialName === undefined);
  const [name, setName] = useState(initialName ?? '');
  const nameRef = useRef(name);
  nameRef.current = name;
  const [path, setPath] = useState<string>();
  const [template, setTemplate] = useState<{ name: string; text: string }>();
  const [dirty, setDirty] = useState(false);
  const [status, setStatus] = useState<PluginStatus>();
  const [live, setLive] = useState<CodeDiagnostic[]>();
  const [error, setError] = useState<string>();
  const [busy, setBusy] = useState(false);

  useEffect(() => onDirtyChange?.(dirty), [dirty, onDirtyChange]);

  // The text as the server should save it (with the file's own line endings), and as the language service sees it.
  const savedRef = useRef<string | undefined>(undefined);
  const textToSave = () => view.current?.state.sliceDoc() ?? '';
  const isDirty = useCallback((state: EditorState) => savedRef.current === undefined || state.sliceDoc() !== savedRef.current, []);

  // Load the source (or a template), then create the editor once.
  useEffect(() => {
    let cancelled = false;
    (async () => {
      try {
        const source = initialName ? await api.pluginSource(initialName) : await api.pluginTemplate();
        if (cancelled || !host.current) return;
        setPath(source.path);
        if (source.exists) {
          savedRef.current = source.text;
        } else {
          setName(source.name);
          setTemplate({ name: source.name, text: source.text });
        }

        const analyzedName = () => (validName.test(nameRef.current) ? nameRef.current : 'new-plugin');
        const completions = async (context: CompletionContext): Promise<CompletionResult | null> => {
          const word = context.matchBefore(/[\w@]*/);
          const dot = context.state.sliceDoc(Math.max(0, (word?.from ?? context.pos) - 1), word?.from ?? context.pos) === '.';
          if (!context.explicit && !dot && (!word || word.from === word.to)) return null;
          if (!context.explicit && inCommentOrString(context)) return null;
          const abort = new AbortController();
          context.addEventListener('abort', () => abort.abort());
          try {
            const result = await api.pluginCompletions(analyzedName(), context.state.doc.toString(), context.pos, abort.signal);
            if (!result || result.items.length === 0) return null;
            const options: Completion[] = result.items.map((item, index) => ({
              label: item.label,
              apply: item.insertText,
              type: completionTypes[item.kind] ?? 'text',
              detail: item.detail,
              boost: index < 99 ? -index / 100 : -1, // keep Roslyn's order among equally good matches
            }));
            return { from: result.start, options, validFor: /^[\w@]*$/ };
          } catch {
            return null;
          }
        };

        const state = EditorState.create({
          doc: source.text,
          extensions: [
            basicSetup,
            EditorState.lineSeparator.of(source.text.includes('\r\n') ? '\r\n' : '\n'),
            indentUnit.of('    '),
            StreamLanguage.define(csharp),
            syntaxHighlighting(highlight),
            theme,
            autocompletion({ override: [completions], activateOnTyping: true, maxRenderedOptions: 200 }),
            lintGutter(),
            linter(async (v): Promise<Diagnostic[]> => {
              const text = v.state.doc.toString();
              try {
                const found = await api.pluginDiagnostics(analyzedName(), text);
                if (v.state.doc.toString() === text) setLive(found);
                return found.map((d) => ({
                  from: Math.min(d.start, text.length),
                  to: Math.min(d.start + d.length, text.length),
                  severity: d.severity,
                  source: d.code,
                  message: d.message,
                }));
              } catch (e) {
                setError(`Couldn't check the code as you type: ${(e as Error).message}`);
                return [];
              }
            }, { delay: 350 }),
            hoverTooltip(async (v, pos) => {
              try {
                const hover = await api.pluginHover(analyzedName(), v.state.doc.toString(), pos);
                return hover ? { pos: hover.start, end: hover.start + hover.length, above: true, create: () => ({ dom: hoverDom(hover.text) }) } : null;
              } catch {
                return null;
              }
            }, { hoverTime: 400 }),
            keymap.of([{ key: 'Mod-s', preventDefault: true, run: () => { void saveRef.current(); return true; } }]),
            EditorView.updateListener.of((update) => {
              if (update.docChanged) setDirty(isDirty(update.state));
            }),
          ],
        });
        view.current = new EditorView({ state, parent: host.current });
        setDirty(isDirty(state));
        view.current.focus();
      } catch (e) {
        if (!cancelled) setError((e as Error).message);
      }
    })();
    return () => {
      cancelled = true;
      view.current?.destroy();
      view.current = null;
    };
  }, [initialName, isDirty]);

  // A new plugin's untouched template follows its name (its node type ids start with it).
  useEffect(() => {
    if (!isNew || !template || !validName.test(name) || name === template.name) return;
    const editor = view.current;
    if (!editor || editor.state.doc.toString() !== template.text.replace(/\r\n/g, '\n')) return;
    let cancelled = false;
    const timer = setTimeout(async () => {
      const next = await api.pluginTemplate(name).catch(() => undefined);
      if (cancelled || !next || editor.state.doc.toString() !== template.text.replace(/\r\n/g, '\n')) return;
      editor.dispatch({ changes: { from: 0, to: editor.state.doc.length, insert: next.text } });
      setTemplate({ name, text: next.text });
      setPath(next.path);
    }, 300);
    return () => { cancelled = true; clearTimeout(timer); };
  }, [name, isNew, template]);

  // The build's state, polled (faster while building).
  const refreshStatus = useCallback(async () => {
    if (isNew) return;
    setStatus(await api.plugin(name).catch(() => undefined));
  }, [isNew, name]);
  const building = status?.state === 'building';
  useEffect(() => {
    void refreshStatus();
    const timer = setInterval(() => { if (!document.hidden) void refreshStatus(); }, building ? 1000 : 3000);
    return () => clearInterval(timer);
  }, [refreshStatus, building]);

  const save = async () => {
    const target = name.trim();
    if (!validName.test(target)) {
      setError("Give the plugin a name of letters, digits, '-', '_' or '.', starting with a letter or digit.");
      return;
    }

    setBusy(true);
    try {
      const text = textToSave();
      const result = await api.savePluginSource(target, text, isNew);
      savedRef.current = text;
      setStatus(result);
      setError(undefined);
      setDirty(false);
      if (isNew) {
        setIsNew(false);
        setName(target);
        history.replaceState(null, '', `#/plugins/edit/${encodeURIComponent(target)}`);
        onDirtyChange?.(false); // also records the new address as the place to come back to
      }
    } catch (e) {
      setError(`Couldn't save: ${(e as Error).message}`);
    } finally {
      setBusy(false);
    }
  };
  const saveRef = useRef(save);
  saveRef.current = save;

  const remove = async () => {
    if (!confirm(`Delete ${name}.cs? Its nodes stop working in any workflow that uses them. This can't be undone.`)) return;
    try {
      await api.deletePluginSource(name);
      onDirtyChange?.(false);
      location.hash = '#/plugins';
    } catch (e) {
      setError(`Couldn't delete: ${(e as Error).message}`);
    }
  };

  const approve = async () => {
    const unapproved = status?.packages.filter((p) => !p.approved).map((p) => `${p.id} ${p.version}`) ?? [];
    if (!confirm(`Download and use ${unapproved.join(', ')} from NuGet for ${name}?`)) return;
    try {
      setStatus(await api.approvePlugin(name));
    } catch (e) {
      setError((e as Error).message);
    }
  };

  const goTo = (line: number, column = 1) => {
    const editor = view.current;
    if (!editor) return;
    const target = editor.state.doc.line(Math.min(Math.max(line, 1), editor.state.doc.lines));
    const pos = Math.min(target.from + column - 1, target.to);
    editor.dispatch({ selection: EditorSelection.cursor(pos), scrollIntoView: true });
    editor.focus();
  };

  // Compiler errors from the build are also found as you type; list the build's others (restore errors and the like).
  const liveKeys = new Set((live ?? []).map((d) => `${d.line}:${d.code}`));
  const buildOnly = (status?.diagnostics ?? []).filter((d) => d.line === undefined || !liveKeys.has(`${d.line}:${d.code}`));
  const errors = live?.filter((d) => d.severity === 'error').length ?? 0;
  const warnings = (live?.length ?? 0) - errors;
  const file = `${name || 'plugin'}.cs`;

  return (
    <div className="dashboard">
      <TopNav current="plugins" />
      <main className="plugin-editor">
        <header className="plugin-editor-head">
          <a className="button back" href="#/plugins"><ArrowLeft size={14} /> Plugins</a>
          <div className="plugin-editor-title">
            {isNew ? (
              <input
                className="plugin-name-input" aria-label="Plugin name" placeholder="plugin-name" value={name}
                onChange={(e) => setName(e.target.value.trim())} spellCheck={false}
              />
            ) : (
              <strong>{name}</strong>
            )}
            <span className="muted small" title={path}>{file}{isNew ? ' · not saved yet' : ''}</span>
            {isNew ? <span className="plugin-state state-building">New</span> : status && (
              <span className={`plugin-state state-${status.state}`}>
                {status.state === 'building' && <LoaderCircle size={12} className="spin" />}
                {stateLabels[status.state]}
              </span>
            )}
          </div>
          <div className="plugin-actions">
            {path && (
              <span className="muted small plugin-path" title="Edit it in your IDE too: the plugins folder has the files IDEs need to find the NodeGraph SDK">
                <FolderOpen size={13} /> {path}
              </span>
            )}
            {!isNew && (
              <button className="icon-button danger" onClick={() => void remove()} title="Delete plugin" aria-label="Delete plugin">
                <Trash2 size={15} />
              </button>
            )}
            <button className={`button primary${dirty ? ' dirty' : ''}`} onClick={() => void save()} disabled={busy} title="Save and rebuild (Ctrl+S)">
              <Save size={14} /> Save &amp; build
            </button>
          </div>
        </header>

        <div className="plugin-code" ref={host} />

        <section className="plugin-problems" aria-label="Problems">
          {error && <p className="plugin-message error">{error}</p>}
          {isNew && <p className="muted small">Name the plugin and save: the server builds it and its nodes appear in the palette.</p>}
          {status?.state === 'loaded' && (
            <p className="muted small">
              {status.nodeTypes.length === 0 ? 'Built and loaded, but it has no [Node] classes.' : `Built and loaded: ${status.nodeTypes.join(', ')}.`}
            </p>
          )}
          {status?.state === 'building' && <p className="muted small">Building… the first build of a plugin can take a little while.</p>}
          {status?.state === 'needsApproval' && (
            <div className="plugin-approval">
              <span className="muted small">
                Its NuGet packages need your approval before anything is downloaded: {status.packages.filter((p) => !p.approved).map((p) => `${p.id} ${p.version}`).join(', ')}.
              </span>
              <button className="button primary small" onClick={() => void approve()}><ShieldCheck size={14} /> Approve &amp; build</button>
            </div>
          )}
          {status?.message && status.state !== 'loaded' && status.state !== 'building' && (
            <p className={`plugin-message${status.state === 'failed' ? ' error' : ''}`}>{status.message}</p>
          )}
          {buildOnly.length > 0 && (
            <>
              {live && live.length > 0 && <p className="muted small">From the last build:</p>}
              <ul className="plugin-diagnostics">{buildOnly.map((d, i) => (
                <Problem key={`b${i}`} severity={d.severity} line={d.line} column={d.column} code={d.code} message={d.message} onGo={goTo} />
              ))}</ul>
            </>
          )}
          {live && (
            <>
              <p className="muted small">
                {errors + warnings === 0 ? 'No problems found as you type.'
                  : `As you type: ${errors} error${errors === 1 ? '' : 's'}${warnings > 0 ? `, ${warnings} warning${warnings === 1 ? '' : 's'}` : ''}.`}
              </p>
              <ul className="plugin-diagnostics">{live.slice(0, 200).map((d, i) => (
                <Problem key={`l${i}`} severity={d.severity} line={d.line} column={d.column} code={d.code} message={d.message} onGo={goTo} />
              ))}</ul>
            </>
          )}
        </section>
      </main>
    </div>
  );
}

function Problem({ severity, line, column, code, message, onGo }: {
  severity: 'error' | 'warning'; line?: number; column?: number; code?: string; message: string; onGo: (line: number, column?: number) => void;
}) {
  const icon = severity === 'error' ? <CircleAlert size={13} /> : <TriangleAlert size={13} />;
  const text = <>{code && <span className="muted">{code} </span>}{message}</>;
  return (
    <li className={severity === 'warning' ? 'warning' : undefined}>
      {icon}
      {line === undefined ? <span>{text}</span> : (
        <button className="link-button problem-link" onClick={() => onGo(line, column)} title="Go to the line">
          <code>Line {line}{column !== undefined ? `, col ${column}` : ''}</code> {text}
        </button>
      )}
    </li>
  );
}
