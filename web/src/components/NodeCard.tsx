import { Handle, Position, type NodeProps } from '@xyflow/react';
import { Check, LoaderCircle, SkipForward, X } from 'lucide-react';
import { memo } from 'react';
import { useEditor } from '../context';
import { NodeIcon } from '../icons';
import { describeType, portColor } from '../portTypes';
import type { NodeRunRecord, NodeRunStatus, PortDescriptor } from '../types';
import { findDescriptor, isShown, type FlowNode } from '../workflow';

const runBadges: Record<NodeRunStatus, { icon: React.ReactNode; label: string }> = {
  running: { icon: <LoaderCircle size={13} className="spin" />, label: 'Running' },
  succeeded: { icon: <Check size={13} />, label: 'Succeeded' },
  failed: { icon: <X size={13} />, label: 'Failed' },
  skipped: { icon: <SkipForward size={12} />, label: 'Skipped' },
};

function RunBadge({ record }: { record: NodeRunRecord }) {
  const badge = runBadges[record.status];
  const detail = record.error?.message ?? record.skipReason
    ?? (record.durationMs !== undefined ? `${Math.round(record.durationMs)} ms` : undefined);
  return (
    <span className={`run-badge run-${record.status}`} title={[badge.label, detail].filter(Boolean).join(': ')} aria-label={badge.label}>
      {badge.icon}
    </span>
  );
}

function PortRow({ port, side, hasInline, count }: { port: PortDescriptor; side: 'in' | 'out'; hasInline?: boolean; count?: number }) {
  const title = [
    `${port.displayName}: ${describeType(port.type)}${port.cardinality === 'many' ? ' (all items)' : ''}`,
    port.required ? 'required' : undefined,
    port.description,
  ].filter(Boolean).join('\n');

  return (
    <div className={`port port-${side}${port.implicit ? ' port-implicit' : ''}`} title={title}>
      <Handle
        type={side === 'in' ? 'target' : 'source'}
        position={side === 'in' ? Position.Left : Position.Right}
        id={port.name}
        className={`handle handle-${port.cardinality}`}
        style={{ '--handle-color': portColor(port.type) } as React.CSSProperties}
      />
      <span className="port-label">
        {port.displayName}
        {port.required && side === 'in' && <span className="port-required" aria-label="required">*</span>}
        {hasInline && <span className="port-inline" title="Has an inline value">=</span>}
        {count !== undefined && (
          <span className={`port-count${count === 0 ? ' empty' : ''}`} title={`${count} item${count === 1 ? '' : 's'} in the last run`}>{count}</span>
        )}
      </span>
    </div>
  );
}

export const NodeCard = memo(function NodeCard({ data, selected, id }: NodeProps<FlowNode>) {
  const { registry, issuesByNode, runNodes } = useEditor();
  const config = data.config;
  const descriptor = findDescriptor(registry, config);
  const issues = issuesByNode.get(id) ?? [];
  const hasError = issues.some((i) => i.severity === 'error');
  const run = runNodes?.[id];

  const classes = [
    'node-card',
    descriptor?.kind === 'trigger' ? 'node-trigger' : '',
    selected ? 'selected' : '',
    hasError ? 'has-error' : issues.length ? 'has-warning' : '',
    config.disabled ? 'disabled' : '',
    run ? `ran ran-${run.status}` : '',
  ].join(' ');

  if (!descriptor) {
    return (
      <div className={`${classes} has-error`}>
        <div className="node-header">
          <NodeIcon />
          <div className="node-titles">
            <span className="node-name">{config.name}</span>
            <span className="node-type">Missing: {config.type} v{config.typeVersion}</span>
          </div>
        </div>
      </div>
    );
  }

  const inputs = descriptor.inputs.filter((p) => isShown(p.showWhen, config, descriptor));
  const outputs = descriptor.outputs.filter((p) => isShown(p.showWhen, config, descriptor));

  return (
    <div className={classes} title={issues.map((i) => i.message).join('\n') || undefined}>
      <div className="node-header">
        <span className="node-icon"><NodeIcon name={descriptor.icon} /></span>
        <div className="node-titles">
          <span className="node-name">{config.name}</span>
          {config.name !== descriptor.displayName && <span className="node-type">{descriptor.displayName}</span>}
        </div>
        {descriptor.runsPer === 'execution' && descriptor.kind === 'action' && (
          <span className="node-badge" title="Runs once with all items">Σ</span>
        )}
        {run && <RunBadge record={run} />}
      </div>
      {(inputs.length > 0 || outputs.length > 0) && (
        <div className="node-ports">
          <div className="ports-in">
            {inputs.map((p) => (
              <PortRow key={p.name} port={p} side="in" hasInline={!!config.inputs[p.name]} />
            ))}
          </div>
          <div className="ports-out">
            {outputs.map((p) => (
              <PortRow key={p.name} port={p} side="out"
                count={run?.status === 'succeeded' ? run.outputCounts?.[p.name] ?? 0 : undefined} />
            ))}
          </div>
        </div>
      )}
    </div>
  );
});
