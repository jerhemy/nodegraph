import { useCallback, useRef, useState, type KeyboardEvent, type PointerEvent } from 'react';

export interface PaneLimits {
  /** localStorage key the width is kept under. */
  key: string;
  initial: number;
  min: number;
  max: number;
}

// As in the desktop app: the Nodes pane 180–560 px, the inspector 260–720 px.
export const PALETTE: PaneLimits = { key: 'nodegraph.pane.palette', initial: 236, min: 180, max: 560 };
export const INSPECTOR: PaneLimits = { key: 'nodegraph.pane.inspector', initial: 320, min: 260, max: 720 };

const clamp = (value: number, limits: PaneLimits) => Math.round(Math.min(limits.max, Math.max(limits.min, value)));

function load(limits: PaneLimits) {
  try {
    const saved = Number(localStorage.getItem(limits.key));
    return saved > 0 ? clamp(saved, limits) : limits.initial;
  } catch {
    return limits.initial;
  }
}

/** A pane's width, as last dragged in this browser. */
export function usePaneWidth(limits: PaneLimits) {
  const [width, setWidth] = useState(() => load(limits));
  const set = useCallback((value: number, persist: boolean) => {
    const next = clamp(value, limits);
    setWidth(next);
    if (persist) {
      try {
        localStorage.setItem(limits.key, String(next));
      } catch {
        // Private mode and the like: the width just isn't remembered.
      }
    }
  }, [limits]);
  return [width, set] as const;
}

/**
 * The draggable edge of a side pane. `side` is where the pane is: dragging away from it widens the pane.
 * Double-click puts the default width back; arrow keys resize it when it has focus.
 */
export function PaneSplitter({ side, limits, width, onResize, label }: {
  side: 'left' | 'right';
  limits: PaneLimits;
  width: number;
  onResize: (width: number, persist: boolean) => void;
  label: string;
}) {
  const drag = useRef<{ x: number; width: number }>(null);
  const [dragging, setDragging] = useState(false);
  const direction = side === 'left' ? 1 : -1;

  const onPointerDown = (e: PointerEvent<HTMLDivElement>) => {
    if (e.button !== 0) return;
    e.preventDefault();
    try {
      e.currentTarget.setPointerCapture(e.pointerId); // keep getting moves when the pointer leaves the thin edge
    } catch {
      // Not an active pointer: the drag still works while the pointer stays over the edge.
    }
    drag.current = { x: e.clientX, width };
    setDragging(true);
  };
  const onPointerMove = (e: PointerEvent<HTMLDivElement>) => {
    if (drag.current) onResize(drag.current.width + direction * (e.clientX - drag.current.x), false);
  };
  const onPointerUp = (e: PointerEvent<HTMLDivElement>) => {
    if (!drag.current) return;
    onResize(drag.current.width + direction * (e.clientX - drag.current.x), true);
    drag.current = null;
    setDragging(false);
  };
  const onKeyDown = (e: KeyboardEvent<HTMLDivElement>) => {
    const step = e.shiftKey ? 40 : 10;
    if (e.key === 'ArrowLeft' || e.key === 'ArrowRight') {
      e.preventDefault();
      onResize(width + (e.key === 'ArrowRight' ? step : -step) * direction, true);
    }
  };

  return (
    <div
      className={`pane-splitter ${side}${dragging ? ' dragging' : ''}`}
      style={side === 'left' ? { left: width - 3 } : { right: width - 3 }}
      role="separator"
      aria-orientation="vertical"
      aria-label={label}
      aria-valuemin={limits.min}
      aria-valuemax={limits.max}
      aria-valuenow={width}
      tabIndex={0}
      title="Drag to resize · double-click to reset"
      onPointerDown={onPointerDown}
      onPointerMove={onPointerMove}
      onPointerUp={onPointerUp}
      onPointerCancel={onPointerUp}
      onDoubleClick={() => onResize(limits.initial, true)}
      onKeyDown={onKeyDown}
    />
  );
}
