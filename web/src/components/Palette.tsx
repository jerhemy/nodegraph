import { ChevronRight, Search } from 'lucide-react';
import { useMemo, useState } from 'react';
import { NodeIcon } from '../icons';
import { descriptorKey, type NodeDescriptor } from '../types';

export const DRAG_TYPE = 'application/x-nodegraph-type';

/** Top-level categories in this order; anything else follows alphabetically. */
const categoryOrder = ['Triggers', 'Flow', 'Items', 'Data', 'Text', 'Network', 'Files', 'AI'];

const COLLAPSED_KEY = 'nodegraph.palette.collapsed';

/** One folder of the palette tree. A node's category "Data/JSON" puts it in Data → JSON. */
interface CategoryNode {
  name: string;
  path: string;
  children: CategoryNode[];
  nodes: NodeDescriptor[];
  count: number;
}

/** Splits "AI / LLM" into ["AI", "LLM"]; blank segments are dropped. */
function categoryPath(category: string | undefined): string[] {
  const segments = (category ?? '').split('/').map((s) => s.trim()).filter(Boolean);
  return segments.length > 0 ? segments : ['Other'];
}

function buildTree(descriptors: NodeDescriptor[]): CategoryNode[] {
  const root: CategoryNode = { name: '', path: '', children: [], nodes: [], count: 0 };
  for (const d of descriptors) {
    let folder = root;
    for (const segment of categoryPath(d.category)) {
      let child = folder.children.find((c) => c.name.toLowerCase() === segment.toLowerCase());
      if (!child) {
        child = { name: segment, path: folder.path ? `${folder.path}/${segment}` : segment, children: [], nodes: [], count: 0 };
        folder.children.push(child);
      }

      folder = child;
    }

    folder.nodes.push(d);
  }

  const sort = (folder: CategoryNode, depth: number): number => {
    const rank = (c: CategoryNode) => (depth === 0 ? categoryOrder.indexOf(c.name) + 1 || 99 : 0);
    folder.children.sort((a, b) => rank(a) - rank(b) || a.name.localeCompare(b.name));
    folder.nodes.sort((a, b) => a.displayName.localeCompare(b.displayName));
    folder.count = folder.nodes.length + folder.children.reduce((sum, c) => sum + sort(c, depth + 1), 0);
    return folder.count;
  };
  sort(root, 0);
  return root.children;
}

function loadCollapsed(): Set<string> {
  try {
    const raw = localStorage.getItem(COLLAPSED_KEY);
    return new Set(raw ? (JSON.parse(raw) as string[]) : []);
  } catch {
    return new Set();
  }
}

function saveCollapsed(collapsed: Set<string>) {
  try {
    localStorage.setItem(COLLAPSED_KEY, JSON.stringify([...collapsed]));
  } catch {
    // Storage can be unavailable (private window); collapsing still works for this session.
  }
}

export function Palette({ descriptors, onAdd }: { descriptors: NodeDescriptor[]; onAdd: (d: NodeDescriptor) => void }) {
  const [query, setQuery] = useState('');
  const [collapsed, setCollapsed] = useState(loadCollapsed);
  const searching = query.trim().length > 0;

  const tree = useMemo(() => {
    const q = query.trim().toLowerCase();
    const matches = descriptors.filter((d) =>
      !q
      || d.displayName.toLowerCase().includes(q)
      || d.type.includes(q)
      || d.description?.toLowerCase().includes(q)
      || d.category?.toLowerCase().includes(q));
    return buildTree(matches);
  }, [descriptors, query]);

  const toggle = (path: string) => {
    setCollapsed((current) => {
      const next = new Set(current);
      if (!next.delete(path)) {
        next.add(path);
      }

      saveCollapsed(next);
      return next;
    });
  };

  const renderFolder = (folder: CategoryNode, depth: number) => {
    // While searching, every folder with a match is open so results are never hidden.
    const open = searching || !collapsed.has(folder.path);
    return (
      <section key={folder.path} className={`palette-folder depth-${Math.min(depth, 3)}`}>
        <button
          type="button"
          className="palette-folder-header"
          aria-expanded={open}
          onClick={() => toggle(folder.path)}
          disabled={searching}
        >
          <ChevronRight size={13} className="palette-chevron" aria-hidden />
          <span className="palette-folder-name">{folder.name}</span>
          <span className="palette-count">{folder.count}</span>
        </button>
        {open && (
          <div className="palette-folder-body">
            {folder.nodes.map((d) => (
              <button
                key={descriptorKey(d.type, d.version)}
                className={`palette-item${d.kind === 'trigger' ? ' palette-trigger' : ''}`}
                draggable
                onDragStart={(e) => {
                  e.dataTransfer.setData(DRAG_TYPE, descriptorKey(d.type, d.version));
                  e.dataTransfer.effectAllowed = 'move';
                }}
                onClick={() => onAdd(d)}
                title={d.description ? `${d.description}\n\nDrag onto the canvas, or click to add.` : 'Drag onto the canvas, or click to add.'}
              >
                <span className="palette-icon"><NodeIcon name={d.icon} size={15} /></span>
                <span className="palette-text">
                  <span className="palette-name">{d.displayName}</span>
                  {d.description && <span className="palette-desc">{d.description}</span>}
                </span>
              </button>
            ))}
            {folder.children.map((child) => renderFolder(child, depth + 1))}
          </div>
        )}
      </section>
    );
  };

  return (
    <aside className="palette" aria-label="Node palette">
      <label className="search">
        <Search size={14} aria-hidden />
        <input
          type="search"
          placeholder="Search nodes"
          value={query}
          onChange={(e) => setQuery(e.target.value)}
        />
      </label>
      <div className="palette-groups">
        {tree.map((folder) => renderFolder(folder, 0))}
        {tree.length === 0 && <p className="muted pad">No nodes match “{query}”.</p>}
      </div>
    </aside>
  );
}
