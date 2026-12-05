import { ArrowDown, ArrowUp, Play, Plus, X } from 'lucide-react';
import { useCallback, useEffect, useRef, useState } from 'react';
import type { WorkflowDefinition, WorkflowInput } from '../types';
import { humanize } from './Field';

const types: NonNullable<WorkflowInput['type']>[] = ['text', 'multiline', 'number', 'boolean', 'select'];
const namePattern = /^[A-Za-z_][A-Za-z0-9_]*$/;

/** The fields a run asks for: those of every enabled Input Form node, in order, the first of each name. */
export function workflowInputs(workflow: WorkflowDefinition): WorkflowInput[] {
  const found: WorkflowInput[] = [];
  for (const node of workflow.nodes) {
    const inputs = node.type === 'core.input-form' && !node.disabled ? node.parameters?.inputs : undefined;
    if (!Array.isArray(inputs)) continue;
    for (const input of inputs as WorkflowInput[]) {
      if (input && typeof input.name === 'string' && namePattern.test(input.name)
        && !found.some((f) => f.name.toLowerCase() === input.name.toLowerCase())) {
        found.push(input);
      }
    }
  }
  return found;
}

const label = (input: WorkflowInput) => input.label?.trim() || humanize(input.name);
const storageKey = (workflowId: string) => `nodecraft.inputs.${workflowId || 'unsaved'}`;

/** The editor for an Input Form's `inputs` parameter: one row per field. */
export function InputsField({ value, onChange }: { value: unknown; onChange: (v: unknown) => void }) {
  const inputs = Array.isArray(value) ? (value as WorkflowInput[]) : [];
  const commit = (next: WorkflowInput[]) => onChange(next.length ? next : undefined);
  const update = (i: number, patch: Partial<WorkflowInput>) =>
    commit(inputs.map((input, j) => {
      if (j !== i) return input;
      const next: WorkflowInput = { ...input, ...patch };
      for (const key of Object.keys(next) as (keyof WorkflowInput)[]) {
        if (next[key] === undefined || next[key] === '' || next[key] === false) delete next[key];
      }
      return next;
    }));
  const move = (i: number, by: number) => {
    const next = [...inputs];
    [next[i], next[i + by]] = [next[i + by], next[i]];
    commit(next);
  };
  const names = inputs.map((i) => i.name);

  return (
    <div className="inputs-editor">
      {inputs.map((input, i) => {
        const type = input.type ?? 'text';
        const nameError = !namePattern.test(input.name ?? '')
          ? 'Letters, digits and _ only'
          : names.indexOf(input.name) !== i ? 'Used twice' : undefined;
        return (
          <div className="input-def" key={i}>
            <div className="input-def-row">
              <input
                aria-label="Name" className="mono" value={input.name ?? ''} placeholder="name"
                aria-invalid={!!nameError} title={nameError ?? `Use it as {{ $inputs.${input.name} }}`}
                onChange={(e) => update(i, { name: e.target.value.replace(/\s+/g, '_') })}
              />
              <button className="icon-button" aria-label="Move up" disabled={i === 0} onClick={() => move(i, -1)}><ArrowUp size={13} /></button>
              <button className="icon-button" aria-label="Move down" disabled={i === inputs.length - 1} onClick={() => move(i, 1)}><ArrowDown size={13} /></button>
              <button className="icon-button" aria-label="Remove input" onClick={() => commit(inputs.filter((_, j) => j !== i))}><X size={14} /></button>
            </div>
            {nameError && <p className="field-error">{nameError}</p>}
            <div className="input-def-row">
              <select aria-label="Type" value={type} onChange={(e) => update(i, { type: e.target.value as WorkflowInput['type'], default: undefined })}>
                {types.map((t) => <option key={t} value={t}>{t === 'boolean' ? 'Yes / no' : t === 'select' ? 'Choice' : humanize(t)}</option>)}
              </select>
              <input aria-label="Label" value={input.label ?? ''} placeholder={`Label (${humanize(input.name || 'name')})`} onChange={(e) => update(i, { label: e.target.value })} />
            </div>
            {type === 'select' && (
              <input
                aria-label="Choices" value={(input.options ?? []).join(', ')} placeholder="Choices, comma-separated"
                onChange={(e) => update(i, { options: e.target.value.split(',').map((o) => o.trim()).filter(Boolean) })}
              />
            )}
            <div className="input-def-row">
              <InputControl
                input={{ ...input, label: 'Default' }} id={`default-${i}`} value={input.default}
                placeholder="Default (optional)" onChange={(v) => update(i, { default: v })}
              />
              <label className="toggle small" title="The run can't start without it">
                <input type="checkbox" checked={input.required === true} onChange={(e) => update(i, { required: e.target.checked })} />
                <span>Required</span>
              </label>
            </div>
            <input aria-label="Help text" value={input.description ?? ''} placeholder="Help text (optional)" onChange={(e) => update(i, { description: e.target.value })} />
          </div>
        );
      })}
      <button
        className="link-button"
        onClick={() => {
          let n = inputs.length + 1;
          while (names.includes(`input${n}`)) n++;
          commit([...inputs, { name: inputs.length === 0 ? 'url' : `input${n}`, type: 'text' }]);
        }}
      >
        <Plus size={14} /> Add input
      </button>
    </div>
  );
}

/** The control that asks for one input's value. */
function InputControl({ input, id, value, placeholder, onChange }: {
  input: WorkflowInput; id: string; value: unknown; placeholder?: string; onChange: (v: unknown) => void;
}) {
  switch (input.type ?? 'text') {
    case 'boolean':
      return (
        <label className="toggle">
          <input id={id} type="checkbox" checked={value === true} onChange={(e) => onChange(e.target.checked)} />
          <span>{value === true ? 'Yes' : 'No'}</span>
        </label>
      );
    case 'number':
      return (
        <input id={id} type="number" step="any" value={typeof value === 'number' ? value : ''} placeholder={placeholder}
          onChange={(e) => onChange(e.target.value === '' ? undefined : Number(e.target.value))} />
      );
    case 'select':
      return (
        <select id={id} value={value === undefined || value === null ? '' : String(value)} onChange={(e) => onChange(e.target.value || undefined)}>
          <option value="">{placeholder ?? 'Choose…'}</option>
          {(input.options ?? []).map((o) => <option key={o} value={o}>{o}</option>)}
        </select>
      );
    case 'multiline':
      return <textarea id={id} rows={3} value={typeof value === 'string' ? value : ''} placeholder={placeholder} onChange={(e) => onChange(e.target.value || undefined)} />;
    default:
      return <input id={id} type="text" value={value === undefined || value === null ? '' : String(value)} placeholder={placeholder} onChange={(e) => onChange(e.target.value || undefined)} />;
  }
}

interface Prompt {
  workflowId: string;
  title: string;
  inputs: WorkflowInput[];
  resolve: (values: Record<string, unknown> | undefined) => void;
}

/**
 * Asks for a workflow's inputs before a run. `ask` resolves to the values, or undefined when cancelled;
 * render `dialog` somewhere on the page. Values are remembered per workflow for the next run.
 */
export function useRunInputs() {
  const [prompt, setPrompt] = useState<Prompt>();

  const ask = useCallback((workflowId: string, title: string, inputs: WorkflowInput[]) =>
    new Promise<Record<string, unknown> | undefined>((resolve) => setPrompt({ workflowId, title, inputs, resolve })), []);

  const close = (values: Record<string, unknown> | undefined) => {
    prompt?.resolve(values);
    setPrompt(undefined);
  };

  const dialog = prompt ? <RunInputsDialog key={prompt.workflowId} prompt={prompt} onClose={close} /> : null;
  return { ask, dialog };
}

function RunInputsDialog({ prompt, onClose }: { prompt: Prompt; onClose: (values: Record<string, unknown> | undefined) => void }) {
  const ref = useRef<HTMLDialogElement>(null);
  const [values, setValues] = useState<Record<string, unknown>>(() => {
    let remembered: Record<string, unknown> = {};
    try {
      remembered = JSON.parse(localStorage.getItem(storageKey(prompt.workflowId)) ?? '{}') as Record<string, unknown>;
    } catch {
      // ignore unreadable saved values
    }
    return Object.fromEntries(prompt.inputs.map((i) => [i.name, remembered[i.name] ?? i.default]));
  });
  const [tried, setTried] = useState(false);

  useEffect(() => {
    const dialog = ref.current;
    dialog?.showModal();
    const first = dialog?.querySelector<HTMLElement>('input, textarea, select');
    first?.focus();
    if (first instanceof HTMLInputElement && first.type === 'text') first.select();
    return () => dialog?.close();
  }, []);

  const missing = prompt.inputs.filter((i) => i.required && (values[i.name] === undefined || values[i.name] === null || values[i.name] === ''));

  const submit = () => {
    setTried(true);
    if (missing.length > 0) return;
    try {
      localStorage.setItem(storageKey(prompt.workflowId), JSON.stringify(values));
    } catch {
      // storage full or disabled: just don't remember
    }
    onClose(Object.fromEntries(Object.entries(values).filter(([, v]) => v !== undefined)));
  };

  return (
    <dialog ref={ref} className="run-dialog" aria-labelledby="run-dialog-title" onCancel={(e) => { e.preventDefault(); onClose(undefined); }}>
      <form method="dialog" onSubmit={(e) => { e.preventDefault(); submit(); }}>
        <h2 id="run-dialog-title">Run {prompt.title}</h2>
        {prompt.inputs.map((input) => {
          const id = `run-input-${input.name}`;
          const invalid = tried && missing.includes(input);
          return (
            <div className={`field${invalid ? ' invalid' : ''}`} key={input.name}>
              <label htmlFor={id}>{label(input)}{input.required && <span className="required" aria-label="required"> *</span>}</label>
              <InputControl input={input} id={id} value={values[input.name]} onChange={(v) => setValues((old) => ({ ...old, [input.name]: v }))} />
              {input.description && <p className="muted small">{input.description}</p>}
              {invalid && <p className="field-error">Fill this in to run.</p>}
            </div>
          );
        })}
        <div className="run-dialog-actions">
          <button type="button" className="button" onClick={() => onClose(undefined)}>Cancel</button>
          <button type="submit" className="button primary"><Play size={14} /> Run</button>
        </div>
      </form>
    </dialog>
  );
}
