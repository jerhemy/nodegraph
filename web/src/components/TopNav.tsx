import type { ReactNode } from 'react';

/** Header for the top-level pages: brand, section links, and page actions on the right. */
export function TopNav({ current, children }: { current: 'workflows' | 'credentials' | 'plugins'; children?: ReactNode }) {
  return (
    <header className="toolbar">
      <a className="brand" href="#/">
        <img src="/favicon.svg" alt="" width={22} height={22} />
        <span>Nodecraft</span>
      </a>
      <nav className="top-nav" aria-label="Sections">
        <a href="#/" aria-current={current === 'workflows' ? 'page' : undefined}>Workflows</a>
        <a href="#/credentials" aria-current={current === 'credentials' ? 'page' : undefined}>Credentials</a>
        <a href="#/plugins" aria-current={current === 'plugins' ? 'page' : undefined}>Plugins</a>
      </nav>
      <div className="toolbar-spacer" />
      {children}
    </header>
  );
}
