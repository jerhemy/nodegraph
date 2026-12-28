import { ChevronLeft, CircleAlert, Download, FilePlus, Play, Save, Square, Trash2, TriangleAlert } from 'lucide-react';
import { api } from '../api';
import type { ValidationIssue } from '../types';

interface ToolbarProps {
  name: string;
  currentId: string;
  dirty: boolean;
  saving: boolean;
  status?: string;
  issues: ValidationIssue[];
  onRename: (name: string) => void;
  onBack: () => void;
  onNew: () => void;
  onSave: () => void;
  onDelete: () => void;
  onShowProblems: () => void;
  running: boolean;
  onRun: () => void;
  onStop: () => void;
}

export function Toolbar(props: ToolbarProps) {
  const errors = props.issues.filter((i) => i.severity === 'error').length;
  const warnings = props.issues.length - errors;
  const statusText = props.saving ? 'Saving…' : props.status ?? (props.dirty ? 'Unsaved changes' : 'Saved');

  return (
    <header className="toolbar">
      <a className="brand" href="#/" onClick={(e) => { e.preventDefault(); props.onBack(); }} title="All workflows">
        <img src="/favicon.svg" alt="" width={22} height={22} />
        <span>NodeGraph</span>
      </a>

      <button className="button back" onClick={props.onBack} title="Back to all workflows">
        <ChevronLeft size={15} /> Workflows
      </button>

      <input
        className="workflow-name"
        aria-label="Workflow name"
        value={props.name}
        onChange={(e) => props.onRename(e.target.value)}
      />

      <div className="toolbar-spacer" />

      <button className={`problems${errors ? ' has-errors' : warnings ? ' has-warnings' : ''}`} onClick={props.onShowProblems} title="Show problems">
        {errors > 0 ? <CircleAlert size={15} /> : <TriangleAlert size={15} />}
        {errors === 0 && warnings === 0 ? 'No problems' : `${errors} error${errors === 1 ? '' : 's'}, ${warnings} warning${warnings === 1 ? '' : 's'}`}
      </button>

      <span className="status" role="status" title={statusText}>{statusText}</span>

      <button className="button" onClick={props.onNew} title="New workflow"><FilePlus size={15} /> New</button>
      {props.currentId ? (
        <a className="button" href={api.exportUrl(props.currentId)} download aria-label="Export workflow"
          title={props.dirty
            ? 'Export the saved version as a file. Save first to include your changes. Credentials are left out.'
            : 'Export as a file for another NodeGraph. Credentials are left out.'}>
          <Download size={15} />
        </a>
      ) : (
        <button className="button" disabled title="Save the workflow to export it" aria-label="Export workflow"><Download size={15} /></button>
      )}
      <button className="button" onClick={props.onDelete} disabled={!props.currentId} title="Delete workflow" aria-label="Delete workflow"><Trash2 size={15} /></button>
      {props.running ? (
        <button className="button run stop" onClick={props.onStop} title="Stop the run"><Square size={14} /> Stop</button>
      ) : (
        <button className="button run" onClick={props.onRun} disabled={errors > 0} title={errors > 0 ? 'Fix the errors to run' : 'Run the workflow (Ctrl+Enter)'}>
          <Play size={15} /> Run
        </button>
      )}
      <button className="button primary" onClick={props.onSave} disabled={props.saving} title="Save (Ctrl+S)">
        <Save size={15} /> Save
      </button>
    </header>
  );
}
