import { useEffect, useId, useMemo, useRef, useState } from 'react';
import { fits, type FieldOption } from '../fields';
import { describeType } from '../portTypes';
import type { PortDescriptor } from '../types';

interface FieldPickerProps {
  /** Where the items come from, e.g. "Webhook › Fired". */
  from: string;
  input: PortDescriptor;
  options: FieldOption[];
  /** The last run is still being read, so more fields may appear. */
  loading: boolean;
  /** Whether the input takes the item as it is; when it doesn't, a field has to be picked. */
  wholeItemFits: boolean;
  current?: string;
  /** Screen position to open at. */
  at: { x: number; y: number };
  /** Called with undefined for the whole item. */
  onPick: (field: string | undefined) => void;
  onClose: () => void;
}

const WIDTH = 320;
const HEIGHT = 380;

interface Row {
  key: string;
  field?: string;
  label: string;
  detail?: string;
  type?: string;
  dim?: boolean;
}

const preview = (value: unknown) => {
  const text = typeof value === 'string' ? value : JSON.stringify(value) ?? '';
  return text.length > 80 ? `${text.slice(0, 77)}…` : text;
};

/** Asks which field of each item a connection passes on. Type to search, or to name a field that isn't listed. */
export function FieldPicker({ from, input, options, loading, wholeItemFits, current, at, onPick, onClose }: FieldPickerProps) {
  const [query, setQuery] = useState('');
  const [active, setActive] = useState<string>();
  const panel = useRef<HTMLDivElement>(null);
  const list = useRef<HTMLUListElement>(null);
  const id = useId();

  const rows = useMemo(() => {
    const text = query.trim();
    const match = text.toLowerCase();
    const found = options.filter((o) => o.path.toLowerCase().includes(match));
    const row = (o: FieldOption, dim: boolean): Row => ({
      key: `f:${o.path}`, field: o.path, label: o.path, type: describeType(o.type), dim,
      detail: o.hasSample ? preview(o.sample) : undefined,
    });
    const result: Row[] = [];
    if (wholeItemFits && !text) result.push({ key: 'whole', label: 'Whole item' });
    // What the input can't take as it is goes last.
    result.push(...found.filter((o) => fits(o.type, input.type)).map((o) => row(o, false)));
    result.push(...found.filter((o) => !fits(o.type, input.type)).map((o) => row(o, true)));
    for (const name of new Set([text, text ? '' : current ?? ''])) {
      if (name && !options.some((o) => o.path === name)) result.push({ key: `t:${name}`, field: name, label: name, detail: text ? 'Use this field' : 'Current field' });
    }
    return result;
  }, [query, options, input.type, wholeItemFits, current]);

  const preferred = !query.trim() && (current ? rows.find((r) => r.field === current) : undefined);
  const selected = rows.find((r) => r.key === active) ?? (preferred || rows[0]);

  useEffect(() => {
    const onDown = (e: PointerEvent) => { if (!panel.current?.contains(e.target as Node)) onClose(); };
    window.addEventListener('pointerdown', onDown, true);
    return () => window.removeEventListener('pointerdown', onDown, true);
  }, [onClose]);

  useEffect(() => {
    list.current?.querySelector('[aria-selected="true"]')?.scrollIntoView({ block: 'nearest' });
  }, [selected?.key]);

  const onKeyDown = (e: React.KeyboardEvent) => {
    if (e.key === 'Escape') {
      e.preventDefault();
      onClose();
    } else if (e.key === 'Enter') {
      e.preventDefault();
      e.stopPropagation();
      if (selected) onPick(selected.field);
    } else if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
      e.preventDefault();
      if (rows.length === 0) return;
      const index = rows.findIndex((r) => r.key === selected?.key);
      setActive(rows[(index + (e.key === 'ArrowDown' ? 1 : rows.length - 1)) % rows.length].key);
    }
  };

  const left = Math.max(8, Math.min(at.x, window.innerWidth - WIDTH - 8));
  const top = Math.max(8, Math.min(at.y, window.innerHeight - HEIGHT - 8));

  return (
    <div className="field-picker" ref={panel} role="dialog" aria-label={`Choose what goes into ${input.displayName}`}
      style={{ left, top, width: WIDTH, maxHeight: HEIGHT }} onKeyDown={onKeyDown}>
      <div className="field-picker-head">
        <strong>What goes into {input.displayName}?</strong>
        <span className="muted small">From {from}</span>
      </div>
      <input
        autoFocus
        role="combobox"
        aria-expanded="true"
        aria-controls={`${id}-list`}
        aria-activedescendant={selected ? `${id}-${rows.indexOf(selected)}` : undefined}
        aria-label="Search fields, or type one"
        placeholder="Search, or type a field such as body.host"
        value={query}
        onChange={(e) => { setQuery(e.target.value); setActive(undefined); }}
      />
      <ul id={`${id}-list`} role="listbox" aria-label="Fields" ref={list}>
        {rows.map((r, i) => (
          <li key={r.key} id={`${id}-${i}`} role="option" aria-selected={r.key === selected?.key}
            className={r.dim ? 'dim' : undefined}
            title={r.dim ? `${input.displayName} takes ${describeType(input.type)}, and this is ${r.type}` : r.detail}
            onPointerMove={() => setActive(r.key)} onClick={() => onPick(r.field)}>
            <span className="field-picker-name">
              <span className={r.field ? 'mono' : undefined}>{r.label}</span>
              {r.type && <span className="type-chip">{r.type}</span>}
            </span>
            {r.detail && <span className="field-picker-sample">{r.detail}</span>}
          </li>
        ))}
      </ul>
      {(loading || !options.some((o) => o.hasSample)) && (
        <p className="hint">{loading ? 'Reading the last run…' : 'Run the workflow once to see every field here, or type one.'}</p>
      )}
    </div>
  );
}
