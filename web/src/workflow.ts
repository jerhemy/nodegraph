import type { Edge, Node } from '@xyflow/react';
import { checkConnection, compatibilityLabel, type Compatibility } from './portTypes';
import {
  descriptorKey, type NodeDescriptor, type WorkflowConnection, type WorkflowDefinition, type WorkflowNode,
} from './types';

export type NodeData = { config: WorkflowNode };
export type FlowNode = Node<NodeData, 'nodegraph'>;
export type EdgeData = { compatibility: Compatibility; field?: string };
export type FlowEdge = Edge<EdgeData>;

export type Registry = Map<string, NodeDescriptor>;

export const findDescriptor = (registry: Registry, config: { type: string; typeVersion: number }) =>
  registry.get(descriptorKey(config.type, config.typeVersion));

const randomId = (prefix: string) => `${prefix}_${Math.random().toString(36).slice(2, 10)}`;

export function emptyWorkflow(): WorkflowDefinition {
  return { id: '', name: 'Untitled workflow', revision: 0, active: false, nodes: [], connections: [] };
}

export function createNodeConfig(descriptor: NodeDescriptor, position: { x: number; y: number }, existingNames: Set<string>): WorkflowNode {
  let name = descriptor.displayName;
  for (let i = 2; existingNames.has(name); i++) name = `${descriptor.displayName} ${i}`;

  return {
    id: randomId('n'),
    type: descriptor.type,
    typeVersion: descriptor.version,
    name,
    position: [Math.round(position.x), Math.round(position.y)],
    parameters: {},
    inputs: {},
    credentials: {},
    settings: { executeOnce: false, alwaysOutputData: false },
  };
}

export function edgeCompatibility(registry: Registry, nodes: FlowNode[], c: { source: string; sourceHandle?: string | null; target: string; targetHandle?: string | null }, field?: string): Compatibility {
  const source = nodes.find((n) => n.id === c.source);
  const target = nodes.find((n) => n.id === c.target);
  if (!source || !target || source.id === target.id) return 'incompatible';
  const output = findDescriptor(registry, source.data.config)?.outputs.find((o) => o.name === c.sourceHandle);
  const input = findDescriptor(registry, target.data.config)?.inputs.find((i) => i.name === c.targetHandle);
  if (!output || !input) return 'incompatible';
  // A field nobody described is only checked when the workflow runs.
  const type = field === undefined ? output.type : output.fields?.find((f) => f.path === field)?.type ?? { kind: 'any' as const };
  return checkConnection(type, input.type);
}

export function makeEdge(id: string, c: WorkflowConnection, compatibility: Compatibility): FlowEdge {
  return {
    id,
    source: c.from.node,
    sourceHandle: c.from.port,
    target: c.to.node,
    targetHandle: c.to.port,
    data: { compatibility, field: c.field },
    className: `edge-${compatibility}`,
    label: c.field ?? compatibilityLabel[compatibility],
  };
}

export function toFlow(workflow: WorkflowDefinition, registry: Registry): { nodes: FlowNode[]; edges: FlowEdge[] } {
  const nodes: FlowNode[] = workflow.nodes.map((config) => ({
    id: config.id,
    type: 'nodegraph',
    position: { x: config.position?.[0] ?? 0, y: config.position?.[1] ?? 0 },
    data: { config: normalize(config) },
  }));

  const edges = workflow.connections.map((c) =>
    makeEdge(c.id, c, edgeCompatibility(registry, nodes, {
      source: c.from.node, sourceHandle: c.from.port, target: c.to.node, targetHandle: c.to.port,
    }, c.field)));

  return { nodes, edges };
}

export function toWorkflow(meta: WorkflowDefinition, nodes: FlowNode[], edges: FlowEdge[]): WorkflowDefinition {
  return {
    ...meta,
    nodes: nodes.map((n) => ({ ...n.data.config, position: [Math.round(n.position.x), Math.round(n.position.y)] })),
    connections: edges.map((e) => ({
      id: e.id,
      from: { node: e.source, port: e.sourceHandle ?? '' },
      to: { node: e.target, port: e.targetHandle ?? '' },
      ...(e.data?.field === undefined ? {} : { field: e.data.field }),
    })),
  };
}

export const newConnectionId = () => randomId('c');

function normalize(config: WorkflowNode): WorkflowNode {
  return {
    ...config,
    parameters: config.parameters ?? {},
    inputs: config.inputs ?? {},
    credentials: config.credentials ?? {},
    settings: config.settings ?? { executeOnce: false, alwaysOutputData: false },
  };
}

/** Value a parameter currently has: the configured one, else the descriptor default. */
export const parameterValue = (config: WorkflowNode, name: string, fallback: unknown) =>
  name in config.parameters ? config.parameters[name] : fallback;

/** Whether a port/parameter's show-when condition is met. */
export function isShown(showWhen: { parameter: string; in: string[] } | undefined, config: WorkflowNode, descriptor: NodeDescriptor): boolean {
  if (!showWhen) return true;
  const parameter = descriptor.parameters.find((p) => p.name === showWhen.parameter);
  const value = parameterValue(config, showWhen.parameter, parameter?.default);
  return showWhen.in.includes(String(value));
}
