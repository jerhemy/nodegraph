import { Plus, X } from 'lucide-react';
import { useEffect, useState } from 'react';
import type { EditorHint, EditorKind, PortType } from '../types';
import { InputsField } from './RunInputs';

function inferKind(type: PortType): EditorKind {
  switch (type.kind) {
    case 'boolean': return 'toggle';
    case 'integer':
    case 'number': return 'number';
    case 'dateTime': return 'dateTime';
    case 'string':
    case 'duration': return 'text';
    default: return 'json';
  }
}

interface FieldProps {
  id: string;
  type: PortType;
  editor?: EditorHint;
  value: unknown;
  placeholder?: string;
  onChange: (value: unknown) => void;
}

/** One value editor, chosen from the descriptor's editor hint (or inferred from the port type). */
export function Field({ id, type, editor, value, placeholder, onChange }: FieldProps) {
  const kind = editor && editor.kind !== 'auto' ? editor.kind : inferKind(type);

  switch (kind) {
    case 'toggle':
      return (
        <label className="toggle">
          <input id={id} type="checkbox" checked={value === true} onChange={(e) => onChange(e.target.checked)} />
          <span>{value === true ? 'On' : 'Off'}</span>
        </label>
      );
    case 'select':
      return (
        <select id={id} value={value === undefined ? '' : String(value)} onChange={(e) => onChange(e.target.value)}>
          {value === undefined && <option value="">Choose…</option>}
          {(editor?.options ?? []).map((o) => <option key={o} value={o}>{humanize(o)}</option>)}
        </select>
      );
    case 'number':
      return (
        <input
          id={id}
          type="number"
          step={type.kind === 'integer' ? 1 : 'any'}
          value={typeof value === 'number' ? value : ''}
          placeholder={placeholder}
          onChange={(e) => onChange(e.target.value === '' ? undefined : Number(e.target.value))}
        />
      );
    case 'dateTime':
      return <input id={id} type="datetime-local" value={typeof value === 'string' ? value : ''} onChange={(e) => onChange(e.target.value || undefined)} />;
    case 'multiline':
      return <textarea id={id} rows={4} value={typeof value === 'string' ? value : ''} placeholder={placeholder} onChange={(e) => onChange(e.target.value)} />;
    case 'code':
      return (
        <textarea
          id={id}
          className="mono"
          rows={8}
          spellCheck={false}
          value={typeof value === 'string' ? value : ''}
          placeholder={editor?.language ? `${editor.language} code` : undefined}
          onChange={(e) => onChange(e.target.value)}
        />
      );
    case 'keyValue':
      return <KeyValueField value={value} onChange={onChange} />;
    case 'fields':
      return <InputsField value={value} onChange={onChange} />;
    case 'json':
      return <JsonField id={id} value={value} onChange={onChange} />;
    default:
      return <input id={id} type="text" value={value === undefined || value === null ? '' : String(value)} placeholder={placeholder} onChange={(e) => onChange(e.target.value)} />;
  }
}

function JsonField({ id, value, onChange }: { id: string; value: unknown; onChange: (v: unknown) => void }) {
  const serialize = (v: unknown) => (v === undefined ? '' : JSON.stringify(v, null, 2));
  const [text, setText] = useState(serialize(value));
  const [error, setError] = useState<string>();

  useEffect(() => setText(serialize(value)), [value]);

  return (
    <>
      <textarea
        id={id}
        className="mono"
        rows={5}
        spellCheck={false}
        value={text}
        placeholder='{ "key": "value" }'
        aria-invalid={!!error}
        onChange={(e) => setText(e.target.value)}
        onBlur={() => {
          if (text.trim() === '') {
            setError(undefined);
            onChange(undefined);
            return;
          }
          try {
            onChange(JSON.parse(text));
            setError(undefined);
          } catch (e) {
            setError((e as Error).message);
          }
        }}
      />
      {error && <p className="field-error">Invalid JSON: {error}</p>}
    </>
  );
}

function KeyValueField({ value, onChange }: { value: unknown; onChange: (v: unknown) => void }) {
  const entries = Object.entries((value && typeof value === 'object' ? value : {}) as Record<string, string>);
  const commit = (next: [string, string][]) => onChange(next.length ? Object.fromEntries(next) : undefined);

  return (
    <div className="kv">
      {entries.map(([k, v], i) => (
        <div className="kv-row" key={i}>
          <input aria-label="Key" value={k} placeholder="key" onChange={(e) => commit(entries.map((en, j) => (j === i ? [e.target.value, en[1]] : en)))} />
          <input aria-label="Value" value={v} placeholder="value" onChange={(e) => commit(entries.map((en, j) => (j === i ? [en[0], e.target.value] : en)))} />
          <button className="icon-button" aria-label="Remove" onClick={() => commit(entries.filter((_, j) => j !== i))}><X size={14} /></button>
        </div>
      ))}
      <button className="link-button" onClick={() => commit([...entries, [`key${entries.length + 1}`, '']])}>
        <Plus size={14} /> Add
      </button>
    </div>
  );
}

export const humanize = (value: string) =>
  value.replace(/([a-z0-9])([A-Z])/g, '$1 $2').replace(/^./, (c) => c.toUpperCase());
