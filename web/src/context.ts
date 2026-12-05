import { createContext, useContext } from 'react';
import type { NodeRunRecord, ValidationIssue } from './types';
import type { Registry } from './workflow';

export interface EditorContextValue {
  registry: Registry;
  issuesByNode: Map<string, ValidationIssue[]>;
  /** Per-node results of the run shown on the canvas, if any. */
  runNodes?: Record<string, NodeRunRecord>;
}

export const EditorContext = createContext<EditorContextValue>({ registry: new Map(), issuesByNode: new Map() });

export const useEditor = () => useContext(EditorContext);
