import type { PortType } from './types';

export type Compatibility = 'incompatible' | 'compatible' | 'converted' | 'runtimeChecked' | 'warning';

const primitive = new Set(['string', 'integer', 'number', 'boolean', 'dateTime', 'duration']);
const ANY: PortType = { kind: 'any' };

const same = (a: PortType, b: PortType): boolean =>
  a.kind === b.kind && a.schemaRef === b.schemaRef && a.id === b.id &&
  (a.element === undefined) === (b.element === undefined) &&
  (a.element === undefined || same(a.element, b.element!));

/** Same rules as PortType.Check in Nodecraft.Abstractions (contracts design, section 3.2). */
export function checkConnection(from: PortType, to: PortType): Compatibility {
  if (to.kind === 'any' || to.kind === 'json') return 'compatible';
  if (same(from, to)) return 'compatible';
  if (from.kind === 'any' || from.kind === 'json') return 'runtimeChecked';
  if (from.kind === 'integer' && to.kind === 'number') return 'compatible';
  if (primitive.has(from.kind) && to.kind === 'string') return 'converted';
  if (from.kind === 'list' && to.kind === 'list') return checkConnection(from.element ?? ANY, to.element ?? ANY);
  if (to.kind === 'list') return checkConnection(from, to.element ?? ANY) === 'incompatible' ? 'incompatible' : 'converted';
  if (from.kind === 'object' && to.kind === 'object') {
    return !from.schemaRef || !to.schemaRef || from.schemaRef === to.schemaRef ? 'compatible' : 'warning';
  }
  return 'incompatible';
}

export function describeType(type: PortType): string {
  switch (type.kind) {
    case 'list':
      return `list of ${describeType(type.element ?? ANY)}`;
    case 'object':
      return type.schemaRef ? type.schemaRef.split('.').pop()! : 'object';
    case 'named':
      return type.id ?? 'named';
    case 'dateTime':
      return 'date/time';
    default:
      return type.kind;
  }
}

/** CSS variable holding the handle colour for a port type. */
export function portColor(type: PortType): string {
  const kind = type.kind === 'list' ? (type.element?.kind ?? 'any') : type.kind;
  return `var(--port-${kind})`;
}

export const compatibilityLabel: Record<Compatibility, string | undefined> = {
  incompatible: undefined,
  compatible: undefined,
  converted: 'converts',
  runtimeChecked: 'checked at run time',
  warning: 'shape differs',
};
