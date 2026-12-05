import { Fragment, type ReactNode } from 'react';

// A small Markdown renderer for plugin READMEs: headings, paragraphs, lists, quotes, fenced code, tables (as text),
// and inline code, bold, italics and links. It builds React elements, never HTML, so a README can't inject markup.

const safeUrl = (url: string) => (/^https?:\/\//i.test(url) ? url : undefined);

function inline(text: string, key = 0): ReactNode[] {
  const out: ReactNode[] = [];
  // `code`, ![alt](src), [text](href), **bold**, *em* / _em_
  const pattern = /`([^`]+)`|!\[([^\]]*)\]\(([^)\s]+)[^)]*\)|\[([^\]]+)\]\(([^)\s]+)[^)]*\)|\*\*([^*]+)\*\*|(?<![\w*])[*_]([^*_]+)[*_](?![\w*])/g;
  let last = 0;
  for (const m of text.matchAll(pattern)) {
    if (m.index > last) out.push(text.slice(last, m.index));
    const k = `${key}-${m.index}`;
    if (m[1] !== undefined) out.push(<code key={k}>{m[1]}</code>);
    else if (m[2] !== undefined) {
      const href = safeUrl(m[3]);
      if (m[2] && href) out.push(<a key={k} href={href} target="_blank" rel="noreferrer">{m[2]}</a>);
    } else if (m[4] !== undefined) {
      const href = safeUrl(m[5]);
      out.push(href ? <a key={k} href={href} target="_blank" rel="noreferrer">{inline(m[4], key + 1)}</a> : <Fragment key={k}>{m[4]}</Fragment>);
    } else if (m[6] !== undefined) out.push(<strong key={k}>{inline(m[6], key + 1)}</strong>);
    else if (m[7] !== undefined) out.push(<em key={k}>{m[7]}</em>);
    last = m.index + m[0].length;
  }
  if (last < text.length) out.push(text.slice(last));
  return out;
}

export function Markdown({ text }: { text: string }) {
  const lines = text.replace(/\r\n/g, '\n').split('\n');
  const blocks: ReactNode[] = [];
  let i = 0;
  while (i < lines.length) {
    const line = lines[i];
    const trimmed = line.trim();
    const key = blocks.length;

    if (trimmed.startsWith('```')) {
      const code: string[] = [];
      for (i++; i < lines.length && !lines[i].trim().startsWith('```'); i++) code.push(lines[i]);
      i++;
      blocks.push(<pre key={key} className="md-code"><code>{code.join('\n')}</code></pre>);
      continue;
    }

    const heading = /^(#{1,6})\s+(.*)$/.exec(trimmed);
    if (heading) {
      const level = Math.min(heading[1].length + 2, 6);
      const Tag = `h${level}` as 'h3';
      blocks.push(<Tag key={key}>{inline(heading[2].replace(/\s#+$/, ''))}</Tag>);
      i++;
      continue;
    }

    const listItem = /^\s*([-*+]|\d+[.)])\s+(.*)$/;
    if (listItem.test(line)) {
      const ordered = /^\s*\d/.test(line);
      const items: string[] = [];
      while (i < lines.length && lines[i].trim()) {
        const m = listItem.exec(lines[i]);
        if (m) items.push(m[2]);
        else items[items.length - 1] += ' ' + lines[i].trim();
        i++;
      }
      const List = ordered ? 'ol' : 'ul';
      blocks.push(<List key={key}>{items.map((item, n) => <li key={n}>{inline(item)}</li>)}</List>);
      continue;
    }

    if (trimmed.startsWith('>')) {
      const quote: string[] = [];
      for (; i < lines.length && lines[i].trim().startsWith('>'); i++) quote.push(lines[i].trim().replace(/^>\s?/, ''));
      blocks.push(<blockquote key={key}>{inline(quote.join(' '))}</blockquote>);
      continue;
    }

    if (trimmed.startsWith('|')) {
      const rows: string[] = [];
      for (; i < lines.length && lines[i].trim().startsWith('|'); i++) rows.push(lines[i].trim());
      blocks.push(<pre key={key} className="md-code">{rows.join('\n')}</pre>);
      continue;
    }

    if (!trimmed) {
      i++;
      continue;
    }

    const paragraph: string[] = [];
    for (; i < lines.length && lines[i].trim() && !/^(#{1,6}\s|```|>|\||\s*([-*+]|\d+[.)])\s)/.test(lines[i]); i++) {
      paragraph.push(lines[i].trim());
    }
    blocks.push(<p key={key}>{inline(paragraph.join(' '))}</p>);
  }

  return <div className="markdown">{blocks}</div>;
}
