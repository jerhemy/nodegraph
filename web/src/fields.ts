import { checkConnection } from './portTypes';
import type { NodeDescriptor, PortType, WorkflowNode } from './types';

/** A field a connection can carry, e.g. `body.host`, with its type and its value in the last run when there is one. */
export interface FieldOption {
  path: string;
  type: PortType;
  sample?: unknown;
  hasSample: boolean;
}

const MAX_DEPTH = 4;
const MAX_FIELDS = 300;

/** Whether an output's items can hold fields at all; text and numbers can't. Same rule as OutputFields.CanHaveFields. */
export const canHaveFields = (type: PortType) =>
  type.kind === 'any' || type.kind === 'json' || type.kind === 'object' || type.kind === 'list' || type.kind === 'named';

/** Whether a field can go into an input without being turned into something else entirely. */
export const fits = (field: PortType, input: PortType) => checkConnection(field, input) !== 'incompatible';

// Same paths as the JSON nodes: names joined by dots, [0] for an element, ["..."] for a name that needs quotes.
function join(prefix: string, key: string): string {
  if (/^[^\s.[\]"'$*]+$/.test(key)) return prefix ? `${prefix}.${key}` : key;
  return `${prefix}[${key.includes('"') ? `'${key}'` : `"${key}"`}]`;
}

export function typeOfValue(value: unknown): PortType {
  if (Array.isArray(value)) return { kind: 'list', element: value.length > 0 ? typeOfValue(value[0]) : { kind: 'any' } };
  switch (typeof value) {
    case 'string': return { kind: 'string' };
    case 'boolean': return { kind: 'boolean' };
    case 'number': return { kind: Number.isInteger(value) ? 'integer' : 'number' };
    case 'object': return { kind: value === null ? 'any' : 'object' };
    default: return { kind: 'any' };
  }
}

function walk(value: unknown, prefix: string, depth: number, add: (path: string, value: unknown) => void) {
  if (depth > MAX_DEPTH || value === null || typeof value !== 'object') return;
  // Only a list's first element: the others usually look the same.
  const entries: [string, unknown][] = Array.isArray(value)
    ? value.slice(0, 1).map((v) => [`${prefix}[0]`, v])
    : Object.entries(value).map(([key, v]) => [join(prefix, key), v]);
  for (const [path, child] of entries) {
    add(path, child);
    walk(child, path, depth + 1, add);
  }
}

/**
 * The fields an output's items have: what the server knows about the node, what the node's own settings say, and what
 * its items held in the last run (`item` is undefined when it hasn't run).
 */
export function fieldOptions(config: WorkflowNode, descriptor: NodeDescriptor | undefined, port: string, item: unknown): FieldOption[] {
  const options = new Map<string, FieldOption>();
  const output = descriptor?.outputs.find((o) => o.name === port);
  for (const field of output?.fields ?? []) options.set(field.path, { path: field.path, type: field.type, hasSample: false });

  if (config.type === 'core.input-form' && Array.isArray(config.parameters.inputs)) {
    for (const input of config.parameters.inputs as { name?: string; type?: string }[]) {
      const name = input?.name?.trim();
      if (!name) continue;
      const kind = input.type === 'number' ? 'number' : input.type === 'boolean' ? 'boolean' : 'string';
      options.set(join('', name), { path: join('', name), type: { kind }, hasSample: false });
    }
  }

  // A Manual Trigger emits its test payload: one item per element when it's a list.
  const payload = config.type === 'core.manual-trigger' ? config.parameters.testPayload : undefined;
  const example = item !== undefined ? item : Array.isArray(payload) ? payload[0] : payload;
  walk(example, '', 1, (path, value) => {
    if (!options.has(path) && options.size >= MAX_FIELDS) return;
    const known = options.get(path)?.type;
    options.set(path, { path, type: known && known.kind !== 'json' && known.kind !== 'any' ? known : typeOfValue(value), sample: value, hasSample: true });
  });

  // Keep fields under the one they're in, in the node's own order: a webhook's body comes before its many headers.
  const root = (path: string) => /^(\[[^\]]*\]|[^.[]+)/.exec(path)?.[0] ?? path;
  const order = new Map<string, number>();
  for (const path of options.keys()) if (!order.has(root(path))) order.set(root(path), order.size);
  return [...options.values()].sort((a, b) => order.get(root(a.path))! - order.get(root(b.path))!);
}
