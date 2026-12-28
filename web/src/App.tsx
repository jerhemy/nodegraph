import {
  addEdge, Background, BackgroundVariant, ConnectionLineType, Controls, MiniMap, ReactFlow, useEdgesState, useNodesState, useReactFlow,
  type Connection, type IsValidConnection, type NodeChange,
} from '@xyflow/react';
import { useCallback, useEffect, useMemo, useRef, useState, type CSSProperties } from 'react';
import { api, ConflictError, RunRefusedError } from './api';
import { NodeCard } from './components/NodeCard';
import { NodeInspector, WorkflowInspector, type IncomingConnection } from './components/Inspector';
import { INSPECTOR, PALETTE, PaneSplitter, usePaneWidth } from './components/PaneSplitter';
import { DRAG_TYPE, Palette } from './components/Palette';
import { formatDuration } from './components/RunPanel';
import { useRunInputs, workflowInputs } from './components/RunInputs';
import { Toolbar } from './components/Toolbar';
import { EditorContext } from './context';
import {
  descriptorKey, type CredentialSummary, type CredentialTypeDescriptor, type NodeDescriptor, type RunRecord, type RunSummary, type ValidationIssue, type WorkflowDefinition, type WorkflowNode,
} from './types';
import {
  createNodeConfig, edgeCompatibility, emptyWorkflow, findDescriptor, makeEdge, newConnectionId, toFlow, toWorkflow,
  type FlowEdge, type FlowNode, type Registry,
} from './workflow';

const nodeTypes = { nodegraph: NodeCard };

const sleep = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));

interface AppProps {
  /** The workflow to open; undefined starts a new one. */
  workflowId?: string;
  /** Reports unsaved changes so navigation away can ask first. */
  onDirtyChange?: (dirty: boolean) => void;
}

export const workflowHash = (id?: string) => (id ? `#/workflows/${id}` : '#/workflows/new');

export function App({ workflowId, onDirtyChange }: AppProps) {
  const flow = useReactFlow<FlowNode, FlowEdge>();
  const [descriptors, setDescriptors] = useState<NodeDescriptor[]>([]);
  // The Nodes pane and the inspector are resizable (drag their inner edge); widths are kept per browser.
  const [paletteWidth, setPaletteWidth] = usePaneWidth(PALETTE);
  const [inspectorWidth, setInspectorWidth] = usePaneWidth(INSPECTOR);
  const [meta, setMeta] = useState<WorkflowDefinition>(emptyWorkflow);
  const [nodes, setNodes, onNodesChange] = useNodesState<FlowNode>([]);
  const [edges, setEdges, onEdgesChange] = useEdgesState<FlowEdge>([]);
  const [issues, setIssues] = useState<ValidationIssue[]>([]);
  const [dirty, setDirty] = useState(false);
  const [saving, setSaving] = useState(false);
  const [status, setStatus] = useState<string>();
  const [loadError, setLoadError] = useState<string>();
  const [run, setRun] = useState<RunRecord>();
  const [runs, setRuns] = useState<RunSummary[]>([]);
  const [running, setRunning] = useState(false);
  const { ask: askInputs, dialog: inputsDialog } = useRunInputs();
  const [credentials, setCredentials] = useState<CredentialSummary[]>([]);
  const [credentialTypes, setCredentialTypes] = useState<CredentialTypeDescriptor[]>([]);

  // Credentials for the inspector's pickers; refreshed when the tab regains focus (e.g. after adding one in another tab).
  useEffect(() => {
    const load = () => {
      Promise.all([api.credentials(), api.credentialTypes()])
        .then(([list, types]) => { setCredentials(list); setCredentialTypes(types); })
        .catch(() => { /* pickers stay as they were */ });
    };
    load();
    window.addEventListener('focus', load);
    return () => window.removeEventListener('focus', load);
  }, []);

  // Plugins can add, update or remove node types while the server runs: refresh the palette when they change.
  const typesVersion = useRef<number>(undefined);
  useEffect(() => {
    const check = async () => {
      if (document.hidden) return;
      try {
        const { version } = await api.nodeTypesVersion();
        if (typesVersion.current !== undefined && version !== typesVersion.current) {
          const [types, credTypes] = await Promise.all([api.nodeTypes(), api.credentialTypes()]);
          setDescriptors(types);
          setCredentialTypes(credTypes);
        }
        typesVersion.current = version;
      } catch { /* try again next time */ }
    };
    void check();
    const timer = setInterval(() => void check(), 3000);
    return () => clearInterval(timer);
  }, []);
  const activeRun = useRef<string>(undefined);
  const wrapper = useRef<HTMLDivElement>(null);

  const registry: Registry = useMemo(
    () => new Map(descriptors.map((d) => [descriptorKey(d.type, d.version), d])),
    [descriptors]);

  const issuesByNode = useMemo(() => {
    const map = new Map<string, ValidationIssue[]>();
    for (const issue of issues) {
      if (issue.nodeId) map.set(issue.nodeId, [...(map.get(issue.nodeId) ?? []), issue]);
    }
    return map;
  }, [issues]);

  const selected = nodes.find((n) => n.selected);
  const changed = () => { setDirty(true); setStatus(undefined); };

  const load = useCallback((workflow: WorkflowDefinition, reg: Registry) => {
    const { nodes: n, edges: e } = toFlow(workflow, reg);
    setMeta({ ...workflow, nodes: [], connections: [] });
    setNodes(n);
    setEdges(e);
    setDirty(false);
    setStatus(undefined);
    setRun(undefined);
    setRuns([]);
    activeRun.current = undefined;
    if (workflow.id) api.listRuns(workflow.id).then(setRuns).catch(() => { /* history is optional */ });
    history.replaceState(null, '', workflowHash(workflow.id));
    requestAnimationFrame(() => flow.fitView({ padding: 0.25, maxZoom: 1.1 }));
  }, [flow, setEdges, setNodes]);

  useEffect(() => {
    (async () => {
      try {
        const types = await api.nodeTypes();
        const reg: Registry = new Map(types.map((d) => [descriptorKey(d.type, d.version), d]));
        setDescriptors(types);
        if (!workflowId) {
          load(emptyWorkflow(), reg);
          return;
        }

        try {
          load(await api.getWorkflow(workflowId), reg);
        } catch {
          setLoadError(`Workflow ${workflowId} doesn't exist. It may have been deleted.`);
        }
      } catch (e) {
        setLoadError(`Couldn't reach the NodeGraph server (${(e as Error).message}). Is NodeGraph.Server running on :5180?`);
      }
    })();
  }, [load, workflowId]);

  useEffect(() => onDirtyChange?.(dirty), [dirty, onDirtyChange]);

  const confirmDiscard = () => !dirty || confirm('Discard unsaved changes?');

  // The router asks again on hash changes; clear the flag first so it doesn't ask twice.
  const goToDashboard = () => {
    if (!confirmDiscard()) return;
    onDirtyChange?.(false);
    location.hash = '#/';
  };

  const current = useCallback(() => toWorkflow(meta, nodes, edges), [meta, nodes, edges]);

  useEffect(() => {
    if (descriptors.length === 0) return;
    const timer = setTimeout(() => {
      api.validate(current()).then(setIssues).catch(() => { /* keep the last result */ });
    }, 400);
    return () => clearTimeout(timer);
    // Re-validate when node types change too (a plugin was added, updated or removed).
  }, [current, descriptors]);

  const save = useCallback(async () => {
    setSaving(true);
    try {
      const workflow = current();
      const result = workflow.id ? await api.updateWorkflow(workflow) : await api.createWorkflow(workflow);
      setMeta({ ...result.workflow, nodes: [], connections: [] });
      setIssues(result.issues);
      setDirty(false);
      setStatus(`Saved · revision ${result.workflow.revision}`);
      history.replaceState(null, '', workflowHash(result.workflow.id));
    } catch (e) {
      setStatus(e instanceof ConflictError
        ? `Someone else saved revision ${e.currentRevision}. Reopen the workflow to get it.`
        : `Save failed: ${(e as Error).message}`);
    } finally {
      setSaving(false);
    }
  }, [current]);

  const runWorkflow = useCallback(async (targetNodeId?: string) => {
    if (running) return;
    const workflow = current();
    const inputs = workflowInputs(workflow);
    const payload = inputs.length > 0 ? await askInputs(workflow.id, workflow.name, inputs) : undefined;
    if (inputs.length > 0 && payload === undefined) return;
    setRunning(true);
    setStatus(targetNodeId ? 'Running to the selected node…' : 'Running…');
    try {
      const { runId } = await api.startRun(workflow, { targetNodeId, payload });
      activeRun.current = runId;

      // Poll until the run finishes; node badges update as records arrive.
      let record: RunRecord;
      do {
        await sleep(250);
        if (activeRun.current !== runId) return;
        record = await api.getRun(runId);
        if (activeRun.current !== runId) return;
        setRun(record);
      } while (record.status === 'running' || record.status === 'queued');

      const failedNode = record.error?.nodeId ? record.nodes[record.error.nodeId]?.name : undefined;
      setStatus(record.status === 'succeeded'
        ? `Run succeeded · ${formatDuration(record.durationMs)}`
        : record.status === 'cancelled'
          ? 'Run cancelled'
          : `Run failed${failedNode ? ` at ${failedNode}` : ''}: ${record.error?.message ?? 'unknown error'}`);
      if (workflow.id) setRuns(await api.listRuns(workflow.id));
    } catch (e) {
      if (e instanceof RunRefusedError && e.issues.length > 0) setIssues(e.issues);
      setStatus(`Can't run: ${(e as Error).message}`);
    } finally {
      setRunning(false);
    }
  }, [current, running, askInputs]);

  const stopRun = () => {
    if (activeRun.current) void api.cancelRun(activeRun.current).catch(() => { /* it may have just finished */ });
  };

  const openRun = async (runId: string) => {
    try {
      const record = await api.getRun(runId);
      activeRun.current = undefined;
      setRun(record);
      setStatus(`Showing run from ${new Date(record.startedAt).toLocaleString()}`);
    } catch (e) {
      setStatus(`Couldn't open the run: ${(e as Error).message}`);
    }
  };

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 's') {
        e.preventDefault();
        void save();
      } else if ((e.ctrlKey || e.metaKey) && e.key === 'Enter') {
        e.preventDefault();
        void runWorkflow();
      }
    };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [save, runWorkflow]);

  // Edges show how many items flowed through them in the run on the canvas.
  const shownEdges = useMemo(() => {
    if (!run) return edges;
    return edges.map((e) => {
      const source = run.nodes[e.source];
      const count = source?.status === 'succeeded' ? source.outputCounts?.[e.sourceHandle ?? ''] ?? 0 : undefined;
      if (count === undefined) return e;
      return {
        ...e,
        className: `${e.className ?? ''} ${count > 0 ? 'edge-ran' : 'edge-empty'}`,
        label: count > 0 ? `${count} item${count === 1 ? '' : 's'}` : e.label,
      };
    });
  }, [edges, run]);

  useEffect(() => {
    const onUnload = (e: BeforeUnloadEvent) => { if (dirty) e.preventDefault(); };
    window.addEventListener('beforeunload', onUnload);
    return () => window.removeEventListener('beforeunload', onUnload);
  }, [dirty]);

  const remove = async () => {
    if (!meta.id || !confirm(`Delete "${meta.name}"? This can't be undone.`)) return;
    await api.deleteWorkflow(meta.id);
    onDirtyChange?.(false);
    location.hash = '#/';
  };

  const newWorkflow = () => {
    if (confirmDiscard()) load(emptyWorkflow(), registry);
  };

  const addNode = useCallback((descriptor: NodeDescriptor, position?: { x: number; y: number }) => {
    setNodes((ns) => {
      let at = position;
      if (!at) {
        // Clicked in the palette: go right of the selected node, else the middle of the view, then step down until clear.
        const anchor = ns.find((n) => n.selected);
        const rect = wrapper.current?.getBoundingClientRect();
        at = anchor
          ? { x: anchor.position.x + 280, y: anchor.position.y }
          : flow.screenToFlowPosition({ x: (rect?.left ?? 0) + (rect?.width ?? 800) / 2 - 100, y: (rect?.top ?? 0) + (rect?.height ?? 600) / 2 - 60 });
        while (ns.some((n) => Math.abs(n.position.x - at!.x) < 230 && Math.abs(n.position.y - at!.y) < 130)) {
          at = { x: at.x, y: at.y + 150 };
        }
      }

      const config = createNodeConfig(descriptor, at, new Set(ns.map((n) => n.data.config.name)));
      return [
        ...ns.map((n) => ({ ...n, selected: false })),
        { id: config.id, type: 'nodegraph', position: at, data: { config }, selected: true },
      ];
    });
    changed();
  }, [flow, setNodes]);

  const onDrop = (e: React.DragEvent) => {
    e.preventDefault();
    const descriptor = registry.get(e.dataTransfer.getData(DRAG_TYPE));
    if (descriptor) addNode(descriptor, flow.screenToFlowPosition({ x: e.clientX - 90, y: e.clientY - 20 }));
  };

  const isValidConnection: IsValidConnection<FlowEdge> = useCallback((c) => {
    if (c.source === c.target) return false;
    if (edges.some((e) => e.source === c.source && e.sourceHandle === c.sourceHandle && e.target === c.target && e.targetHandle === c.targetHandle)) return false;
    return edgeCompatibility(registry, nodes, c) !== 'incompatible';
  }, [edges, nodes, registry]);

  const onConnect = useCallback((c: Connection) => {
    const compatibility = edgeCompatibility(registry, nodes, c);
    const edge = makeEdge(newConnectionId(), {
      id: '', from: { node: c.source, port: c.sourceHandle ?? '' }, to: { node: c.target, port: c.targetHandle ?? '' },
    }, compatibility);
    setEdges((es) => addEdge(edge, es));
    // A connected input no longer uses its inline value.
    setNodes((ns) => ns.map((n) => {
      if (n.id !== c.target || !c.targetHandle || !(c.targetHandle in n.data.config.inputs)) return n;
      const inputs = { ...n.data.config.inputs };
      delete inputs[c.targetHandle];
      return { ...n, data: { config: { ...n.data.config, inputs } } };
    }));
    changed();
  }, [nodes, registry, setEdges, setNodes]);

  const handleNodesChange = useCallback((changes: NodeChange<FlowNode>[]) => {
    onNodesChange(changes);
    if (changes.some((c) => c.type === 'remove' || (c.type === 'position' && c.dragging === false))) changed();
  }, [onNodesChange]);

  const updateSelected = (update: (c: WorkflowNode) => WorkflowNode) => {
    if (!selected) return;
    setNodes((ns) => ns.map((n) => (n.id === selected.id ? { ...n, data: { config: update(n.data.config) } } : n)));
    changed();
  };

  const deleteSelected = () => {
    if (!selected) return;
    setNodes((ns) => ns.filter((n) => n.id !== selected.id));
    setEdges((es) => es.filter((e) => e.source !== selected.id && e.target !== selected.id));
    changed();
  };

  const selectNode = (id: string) => {
    setNodes((ns) => ns.map((n) => ({ ...n, selected: n.id === id })));
    const node = nodes.find((n) => n.id === id);
    if (node) flow.setCenter(node.position.x + 90, node.position.y + 40, { zoom: flow.getZoom(), duration: 300 });
  };

  const incoming: IncomingConnection[] = selected
    ? edges.filter((e) => e.target === selected.id).map((e) => ({
      port: e.targetHandle ?? '',
      fromNode: nodes.find((n) => n.id === e.source)?.data.config.name ?? e.source,
      fromPort: findDescriptor(registry, nodes.find((n) => n.id === e.source)?.data.config ?? { type: '', typeVersion: 0 })
        ?.outputs.find((o) => o.name === e.sourceHandle)?.displayName ?? e.sourceHandle ?? '',
    }))
    : [];

  if (loadError) {
    return (
      <div className="load-error" role="alert">
        <p>{loadError}</p>
        <a href="#/">Back to all workflows</a>
      </div>
    );
  }

  return (
    <EditorContext.Provider value={{ registry, issuesByNode, runNodes: run?.nodes }}>
      {inputsDialog}
      <div className="app">
        <Toolbar
          name={meta.name}
          currentId={meta.id}
          dirty={dirty}
          saving={saving}
          status={status}
          issues={issues}
          onRename={(name) => { setMeta((m) => ({ ...m, name })); changed(); }}
          onBack={goToDashboard}
          onNew={newWorkflow}
          onSave={save}
          onDelete={remove}
          onShowProblems={() => setNodes((ns) => ns.map((n) => ({ ...n, selected: false })))}
          running={running}
          onRun={() => void runWorkflow()}
          onStop={stopRun}
        />
        <div className="workspace" style={{ '--palette-width': `${paletteWidth}px`, '--inspector-width': `${inspectorWidth}px` } as CSSProperties}>
          <Palette descriptors={descriptors} onAdd={(d) => addNode(d)} />
          <PaneSplitter side="left" limits={PALETTE} width={paletteWidth} onResize={setPaletteWidth} label="Resize the Nodes pane" />
          <PaneSplitter side="right" limits={INSPECTOR} width={inspectorWidth} onResize={setInspectorWidth} label="Resize the inspector" />
          <div className="canvas" ref={wrapper} onDragOver={(e) => { e.preventDefault(); e.dataTransfer.dropEffect = 'move'; }} onDrop={onDrop}>
            <ReactFlow<FlowNode, FlowEdge>
              nodes={nodes}
              edges={shownEdges}
              nodeTypes={nodeTypes}
              onNodesChange={handleNodesChange}
              onEdgesChange={(changes) => { onEdgesChange(changes); if (changes.some((c) => c.type === 'remove')) changed(); }}
              onConnect={onConnect}
              isValidConnection={isValidConnection}
              deleteKeyCode={['Backspace', 'Delete']}
              defaultEdgeOptions={{ type: 'smoothstep' }}
              connectionLineType={ConnectionLineType.SmoothStep}
              colorMode="system"
              snapToGrid
              snapGrid={[10, 10]}
              minZoom={0.2}
              proOptions={{ hideAttribution: true }}
            >
              <Background variant={BackgroundVariant.Dots} gap={20} size={1.2} />
              <Controls showInteractive={false} />
              <MiniMap pannable zoomable nodeStrokeWidth={3} bgColor="var(--panel)" maskColor="color-mix(in srgb, var(--canvas) 70%, transparent)" nodeColor="var(--border-strong)" />
            </ReactFlow>
            {nodes.length === 0 && descriptors.length > 0 && (
              <div className="empty-state">
                <strong>Start with a trigger</strong>
                <span>Drag <em>Manual Trigger</em> or <em>Schedule</em> from the left onto the canvas.</span>
              </div>
            )}
          </div>
          {selected ? (
            <NodeInspector
              key={selected.id}
              config={selected.data.config}
              descriptor={findDescriptor(registry, selected.data.config)}
              incoming={incoming}
              issues={issuesByNode.get(selected.id) ?? []}
              onChange={updateSelected}
              onDelete={deleteSelected}
              runRecord={run?.nodes[selected.id]}
              runId={run?.id}
              running={running}
              onRunToHere={() => void runWorkflow(selected.id)}
              credentials={credentials}
              credentialTypes={credentialTypes}
            />
          ) : (
            <WorkflowInspector
              workflow={meta}
              issues={issues}
              onChange={(update) => { setMeta(update); changed(); }}
              onSelectNode={selectNode}
              runs={runs}
              currentRunId={run?.id}
              onOpenRun={openRun}
            />
          )}
        </div>
      </div>
    </EditorContext.Provider>
  );
}
