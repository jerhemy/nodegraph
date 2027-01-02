import { Copy, Eye, EyeOff, FileUp, KeyRound, Lock, Plus, ShieldCheck, Ticket, Trash2, TriangleAlert } from 'lucide-react';
import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { api } from '../api';
import type { CredentialFieldDescriptor, CredentialSummary, CredentialTypeDescriptor } from '../types';
import { formatWhen } from './RunPanel';
import { TopNav } from './TopNav';

interface CredentialsProps {
  /** "new", a credential id, or undefined for just the list. */
  selected?: string;
  /** Pre-selected type for a new credential (from the node inspector's "New" link). */
  newType?: string;
  onDirtyChange?: (dirty: boolean) => void;
}

const typeIcon = (type: string) =>
  type.startsWith('ssh.') ? <KeyRound size={16} /> : type.endsWith('bearer') ? <Ticket size={16} /> : <Lock size={16} />;

/** Warns about common private-key mistakes: a public key, or text that isn't a key at all. */
function keyProblem(field: CredentialFieldDescriptor, value: string): string | undefined {
  if (!field.multiline || !/key/i.test(field.name) || value.trim() === '') return undefined;
  const text = value.trim();
  if (/^(ssh-(ed25519|rsa|dss)|ecdsa-sha2-)\s/.test(text) || text.includes('PUBLIC KEY')) {
    return 'That is a public key. Paste the private key: the same file without .pub.';
  }
  if (!/-----BEGIN [A-Z ]*PRIVATE KEY-----/.test(text)) {
    return "This doesn't look like a private key. Expected text starting with -----BEGIN … PRIVATE KEY-----.";
  }
  if (text.includes('ENCRYPTED')) return 'This key is encrypted: fill in its passphrase too.';
  return undefined;
}

type SecretState = { mode: 'keep' } | { mode: 'clear' } | { mode: 'set'; value: string };

function SecretField({ field, saved, state, onChange, reveal }: {
  field: CredentialFieldDescriptor;
  saved: boolean;
  state: SecretState;
  onChange: (state: SecretState) => void;
  /** Fetches the saved value from the server. */
  reveal: () => Promise<string | undefined>;
}) {
  const [visible, setVisible] = useState(false);
  const [shown, setShown] = useState<string>();
  const [revealError, setRevealError] = useState<string>();
  const [copied, setCopied] = useState(false);
  const fileInput = useRef<HTMLInputElement>(null);
  const id = `cred-${field.name}`;

  const show = async () => {
    setRevealError(undefined);
    try {
      const value = await reveal();
      if (value === undefined) setRevealError('No value is saved for this field any more.');
      else setShown(value);
    } catch (e) {
      setRevealError((e as Error).message);
    }
  };

  const copy = async () => {
    if (shown === undefined) return;
    try {
      await navigator.clipboard.writeText(shown);
      setCopied(true);
      setTimeout(() => setCopied(false), 1500);
    } catch {
      setRevealError("Couldn't copy: select the text and copy it yourself.");
    }
  };

  if (saved && state.mode !== 'set') {
    return (
      <>
        <div className="secret-saved">
          {state.mode === 'clear'
            ? <span className="muted">Will be cleared when you save.</span>
            : <span><ShieldCheck size={14} /> Saved and encrypted</span>}
          {shown === undefined
            ? <button type="button" className="link-button" onClick={() => void show()}>Show</button>
            : <button type="button" className="link-button" onClick={() => setShown(undefined)}>Hide</button>}
          <button type="button" className="link-button" onClick={() => onChange({ mode: 'set', value: '' })}>Replace</button>
          {!field.required && (state.mode === 'clear'
            ? <button type="button" className="link-button" onClick={() => onChange({ mode: 'keep' })}>Keep</button>
            : <button type="button" className="link-button danger" onClick={() => onChange({ mode: 'clear' })}>Clear</button>)}
        </div>
        {shown !== undefined && (
          <div className="secret-input secret-shown">
            {field.multiline
              ? <textarea id={id} className="mono" rows={7} readOnly spellCheck={false} value={shown} aria-label={`Saved ${field.displayName}`} />
              : <input id={id} className="mono" type="text" readOnly value={shown} aria-label={`Saved ${field.displayName}`} onFocus={(e) => e.target.select()} />}
            <div className="secret-actions">
              <button type="button" className="button small" onClick={() => void copy()}><Copy size={14} /> {copied ? 'Copied' : 'Copy'}</button>
            </div>
          </div>
        )}
        {revealError && <p className="field-warning" role="alert"><TriangleAlert size={13} /> {revealError}</p>}
      </>
    );
  }

  const value = state.mode === 'set' ? state.value : '';
  const set = (v: string) => onChange({ mode: 'set', value: v });
  const problem = keyProblem(field, value);

  const loadFile = async (file: File | undefined) => {
    if (!file) return;
    if (file.size > 64 * 1024) {
      alert('That file is too large to be a key.');
      return;
    }
    set(await file.text());
  };

  return (
    <div className="secret-input">
      {field.multiline ? (
        <textarea
          id={id}
          className={`mono${visible ? '' : ' masked'}`}
          rows={7}
          spellCheck={false}
          autoComplete="off"
          value={value}
          placeholder={'-----BEGIN OPENSSH PRIVATE KEY-----\n…\n-----END OPENSSH PRIVATE KEY-----'}
          onChange={(e) => set(e.target.value)}
        />
      ) : (
        <input id={id} type={visible ? 'text' : 'password'} autoComplete="new-password" value={value} onChange={(e) => set(e.target.value)} />
      )}
      <div className="secret-actions">
        <button type="button" className="icon-button" onClick={() => setVisible((v) => !v)}
          aria-label={visible ? `Hide ${field.displayName}` : `Show ${field.displayName}`} title={visible ? 'Hide' : 'Show'}>
          {visible ? <EyeOff size={14} /> : <Eye size={14} />}
        </button>
        {field.multiline && (
          <>
            <button type="button" className="button small" onClick={() => fileInput.current?.click()}>
              <FileUp size={14} /> Load from file…
            </button>
            <input ref={fileInput} type="file" hidden onChange={(e) => { void loadFile(e.target.files?.[0]); e.target.value = ''; }} />
          </>
        )}
        {saved && <button type="button" className="link-button" onClick={() => onChange({ mode: 'keep' })}>Cancel</button>}
      </div>
      {problem && <p className="field-warning"><TriangleAlert size={13} /> {problem}</p>}
    </div>
  );
}

function CredentialForm({ types, existing, initialType, onSaved, onCancel, onDirtyChange }: {
  types: CredentialTypeDescriptor[];
  existing?: CredentialSummary;
  initialType?: string;
  onSaved: (saved: CredentialSummary, created: boolean) => void;
  onCancel: () => void;
  onDirtyChange?: (dirty: boolean) => void;
}) {
  const [type, setType] = useState(existing?.type ?? (types.some((t) => t.type === initialType) ? initialType! : types[0]?.type ?? ''));
  const [name, setName] = useState(existing?.name ?? '');
  const [plain, setPlain] = useState<Record<string, string>>(existing?.fields ?? {});
  const [secrets, setSecrets] = useState<Record<string, SecretState>>({});
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<string>();
  const [dirty, setDirty] = useState(false);
  const descriptor = types.find((t) => t.type === type);

  useEffect(() => onDirtyChange?.(dirty), [dirty, onDirtyChange]);
  const touch = () => setDirty(true);

  const save = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!descriptor) return;
    const fields: Record<string, string | null> = {};
    for (const field of descriptor.fields) {
      if (field.secret) {
        const state = secrets[field.name] ?? { mode: 'keep' };
        if (state.mode === 'set' && state.value !== '') fields[field.name] = state.value;
        if (state.mode === 'clear') fields[field.name] = '';
      } else {
        fields[field.name] = plain[field.name]?.trim() || null;
      }
    }

    setSaving(true);
    setError(undefined);
    try {
      const body = { name: name.trim(), type, fields };
      const saved = existing ? await api.updateCredential(existing.id, body) : await api.createCredential(body);
      setDirty(false);
      onDirtyChange?.(false);
      onSaved(saved, !existing);
    } catch (err) {
      setError((err as Error).message);
    } finally {
      setSaving(false);
    }
  };

  return (
    <form className="cred-form" onSubmit={(e) => void save(e)} autoComplete="off">
      <h2>{existing ? `Edit ${existing.name}` : 'New credential'}</h2>

      <div className="field">
        <label htmlFor="cred-type">Type</label>
        {existing ? (
          <p className="readonly">{descriptor?.displayName ?? type}</p>
        ) : (
          <select id="cred-type" value={type} onChange={(e) => { setType(e.target.value); setSecrets({}); touch(); }}>
            {types.map((t) => <option key={t.type} value={t.type}>{t.displayName}</option>)}
          </select>
        )}
        {descriptor?.description && <p className="hint">{descriptor.description}</p>}
      </div>

      <div className="field">
        <label htmlFor="cred-name">Name<span className="port-required">*</span></label>
        <input id="cred-name" value={name} placeholder="e.g. Pi cluster" onChange={(e) => { setName(e.target.value); touch(); }} required />
      </div>

      {descriptor?.fields.map((field) => (
        <div className="field" key={field.name}>
          <label htmlFor={`cred-${field.name}`}>
            {field.displayName}{field.required && <span className="port-required">*</span>}
            {field.secret && <span className="secret-chip" title="Encrypted on the server and hidden until you choose Show"><Lock size={11} /> secret</span>}
          </label>
          {field.secret ? (
            <SecretField
              field={field}
              saved={!!existing?.secretsSet.includes(field.name)}
              state={secrets[field.name] ?? { mode: 'keep' }}
              onChange={(s) => { setSecrets((all) => ({ ...all, [field.name]: s })); touch(); }}
              reveal={async () => (existing ? (await api.credentialSecrets(existing.id))[field.name] : undefined)}
            />
          ) : (
            <input id={`cred-${field.name}`} value={plain[field.name] ?? ''} autoComplete="off"
              onChange={(e) => { setPlain((p) => ({ ...p, [field.name]: e.target.value })); touch(); }} />
          )}
          {field.description && <p className="hint">{field.description}</p>}
        </div>
      ))}

      {error && <div className="run-error" role="alert">{error}</div>}

      <div className="form-actions">
        <button type="button" className="button" onClick={onCancel}>Cancel</button>
        <button type="submit" className="button primary" disabled={saving || !descriptor}>{saving ? 'Saving…' : existing ? 'Save changes' : 'Create credential'}</button>
      </div>
    </form>
  );
}

export function Credentials({ selected, newType, onDirtyChange }: CredentialsProps) {
  const [types, setTypes] = useState<CredentialTypeDescriptor[]>([]);
  const [list, setList] = useState<CredentialSummary[]>();
  const [error, setError] = useState<string>();
  const [notice, setNotice] = useState<string>();

  const refresh = useCallback(async () => {
    try {
      const [t, l] = await Promise.all([api.credentialTypes(), api.credentials()]);
      setTypes(t);
      setList(l);
    } catch (e) {
      setError(`Couldn't load credentials: ${(e as Error).message}`);
    }
  }, []);

  useEffect(() => { void refresh(); }, [refresh]);

  const typeName = useMemo(() => new Map(types.map((t) => [t.type, t.displayName])), [types]);
  const editing = selected && selected !== 'new' ? list?.find((c) => c.id === selected) : undefined;
  const showForm = selected === 'new' || (editing && editing.source === 'store');

  const close = () => { onDirtyChange?.(false); location.hash = '#/credentials'; };

  const remove = async (c: CredentialSummary) => {
    const warning = c.usedBy.length > 0
      ? `\n\nIt is used by: ${c.usedBy.join(', ')}. Those nodes will fail until you pick another credential.`
      : '';
    if (!confirm(`Delete "${c.name}"? Its secrets are destroyed and can't be recovered.${warning}`)) return;
    try {
      await api.deleteCredential(c.id);
      setNotice(`Deleted ${c.name}.`);
      if (selected === c.id) close();
      await refresh();
    } catch (e) {
      setError((e as Error).message);
    }
  };

  return (
    <div className="dashboard">
      <TopNav current="credentials">
        <a className="button primary" href="#/credentials/new" aria-label="New credential"><Plus size={15} /> <span className="hide-narrow">New credential</span></a>
      </TopNav>

      <main className="dash-main">
        <div className="dash-head">
          <div>
            <h1>Credentials</h1>
            <p className="muted small">Logins and keys that nodes use. Secrets are encrypted on the server and stay hidden until you choose Show on one.</p>
          </div>
          {notice && (
            <p className="notice notice-ok" role="status">
              {notice}
              <button className="link-button" onClick={() => setNotice(undefined)}>Dismiss</button>
            </p>
          )}
        </div>

        {error && <div className="run-error" role="alert">{error}</div>}

        <div className={`cred-layout${showForm ? ' with-form' : ''}`}>
          <section className="wf-list cred-list" aria-label="Credentials">
            {list && list.length === 0 && (
              <div className="dash-empty">
                <KeyRound size={28} />
                <strong>No credentials yet</strong>
                <span className="muted">Add an SSH key, a username and password, or an API token.</span>
                <a className="button primary" href="#/credentials/new"><Plus size={15} /> New credential</a>
              </div>
            )}
            {list?.map((c) => (
              <div key={c.id} className={`cred-row${c.id === selected ? ' current' : ''}`}>
                <span className="cred-icon">{typeIcon(c.type)}</span>
                <div className="cred-main">
                  {c.source === 'store'
                    ? <a href={`#/credentials/${c.id}`} className="cred-name">{c.name}</a>
                    : <span className="cred-name">{c.name}</span>}
                  <div className="wf-meta">
                    <span className="trigger-chip">{typeName.get(c.type) ?? (c.type || 'unknown type')}</span>
                    {c.fields.username && <span className="muted small">{c.fields.username}</span>}
                    {c.secretsSet.map((s) => (
                      <span key={s} className="trigger-chip secret" title="Saved and encrypted">
                        <Lock size={10} /> {types.find((t) => t.type === c.type)?.fields.find((f) => f.name === s)?.displayName ?? s}
                      </span>
                    ))}
                    {c.source === 'file' && <span className="trigger-chip warn" title="Defined in data/credentials.json; edit that file to change it">credentials.json</span>}
                  </div>
                </div>
                <div className="cred-facts small muted">
                  <span title={c.usedBy.join(', ') || undefined}>
                    {c.usedBy.length === 0 ? 'Not used' : `Used by ${c.usedBy.length} workflow${c.usedBy.length === 1 ? '' : 's'}`}
                  </span>
                  {c.updatedAt && <span>Updated {formatWhen(c.updatedAt)}</span>}
                </div>
                {c.source === 'store' && (
                  <button className="icon-button danger" onClick={() => void remove(c)} aria-label={`Delete ${c.name}`} title="Delete">
                    <Trash2 size={15} />
                  </button>
                )}
              </div>
            ))}
          </section>

          {showForm && types.length > 0 && (
            <aside className="cred-panel">
              <CredentialForm
                key={selected}
                types={types}
                existing={editing}
                initialType={newType}
                onDirtyChange={onDirtyChange}
                onCancel={close}
                onSaved={(saved, created) => {
                  setNotice(created ? `Created ${saved.name}. Pick it in a node's Credentials section.` : `Saved ${saved.name}.`);
                  close();
                  void refresh();
                }}
              />
            </aside>
          )}
          {selected && selected !== 'new' && list && !editing && (
            <aside className="cred-panel"><p className="muted">That credential doesn't exist any more.</p></aside>
          )}
        </div>
      </main>
    </div>
  );
}
