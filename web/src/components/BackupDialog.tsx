import { CircleAlert, Download, RotateCcw, TriangleAlert } from 'lucide-react';
import { useEffect, useRef, useState } from 'react';
import { api } from '../api';
import type { BackupContents, StagedRestore } from '../types';
import { formatWhen } from './RunPanel';

const sleep = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));

function contents(c: BackupContents, runs = true) {
  const count = (n: number, one: string) => `${n} ${one}${n === 1 ? '' : 's'}`;
  return [count(c.workflows, 'workflow'), count(c.credentials, 'credential'), count(c.plugins, 'plugin'),
    runs ? count(c.runs, 'run') : 'no run history'].join(', ');
}

/**
 * Backs up the whole install to one file, and restores it from one. A restore replaces what is here: the file is
 * uploaded and checked first, then NodeGraph restarts to put it in place.
 */
export function BackupDialog({ onClose }: { onClose: () => void }) {
  const ref = useRef<HTMLDialogElement>(null);
  const [runs, setRuns] = useState(true);
  const [files, setFiles] = useState(false);
  const [staged, setStaged] = useState<StagedRestore>();
  const [inactive, setInactive] = useState(false);
  const [busy, setBusy] = useState<'upload' | 'restart'>();
  const [error, setError] = useState<string>();
  const [waited, setWaited] = useState(false);

  useEffect(() => {
    const dialog = ref.current;
    dialog?.showModal();
    api.stagedRestore().then(setStaged).catch(() => { /* none shown */ });
    return () => dialog?.close();
  }, []);

  const upload = async (chosen: FileList | null) => {
    if (!chosen || chosen.length === 0) return;
    setBusy('upload');
    setError(undefined);
    try {
      setStaged(await api.stageRestore(chosen[0]));
    } catch (e) {
      setError((e as Error).message);
    } finally {
      setBusy(undefined);
    }
  };

  const cancel = async () => {
    setError(undefined);
    try {
      await api.cancelRestore();
    } catch {
      // Already gone.
    }
    setStaged(undefined);
  };

  const restore = async () => {
    if (!staged) return;
    if (!confirm(`Replace everything here (${contents(staged.current)}) with the backup from ${formatWhen(staged.backup.createdAt)}?\n\n`
      + 'NodeGraph restarts to do it, which stops any run that is going. What is here now is kept in the data folder, under replaced-by-restore.')) return;

    setBusy('restart');
    setError(undefined);
    try {
      await api.applyRestore(inactive);
    } catch (e) {
      setError((e as Error).message);
      setBusy(undefined);
      return;
    }

    // It stops within a second, then starts again (in Docker, by itself) and rebuilds its plugins.
    await sleep(3000);
    for (let tries = 0; ; tries++) {
      try {
        await api.health();
        break;
      } catch {
        if (tries === 20) setWaited(true);
        await sleep(2000);
      }
    }

    location.reload();
  };

  const restarting = busy === 'restart';

  return (
    <dialog ref={ref} className="run-dialog import-dialog" aria-labelledby="backup-dialog-title"
      onCancel={(e) => { e.preventDefault(); if (!restarting) onClose(); }}>
      <h2 id="backup-dialog-title">Backup</h2>

      <section className="import-item">
        <header>
          <strong>Back up this NodeGraph</strong>
          <span className="muted small">
            One zip with every workflow, credential, plugin and plugin approval. Plugin builds and downloaded tools are
            left out: they are made again.
          </span>
        </header>
        <p className="import-line warn">
          <TriangleAlert size={14} />
          <span>
            The file holds your credentials together with the keys that decrypt them. Anyone who has it has every
            secret saved here. Keep it where you would keep the passwords themselves.
          </span>
        </p>
        <div className="field">
          <label className="toggle"><input type="checkbox" checked={runs} onChange={(e) => setRuns(e.target.checked)} /> Include run history</label>
          <p className="hint">Runs record the data that went through them, which can be private too. Without it the file is smaller.</p>
        </div>
        <div className="field">
          <label className="toggle"><input type="checkbox" checked={files} onChange={(e) => setFiles(e.target.checked)} /> Include the files folder</label>
          <p className="hint">What file nodes wrote, if this NodeGraph has a files folder set. It can be large.</p>
        </div>
        <a className="button" href={api.backupUrl(runs, files)} download><Download size={14} /> Download backup</a>
      </section>

      <section className="import-item">
        <header>
          <strong>Restore from a backup</strong>
          <span className="muted small">
            Replaces what is here with what the backup holds; it doesn't merge. To add single workflows, use Import.
          </span>
        </header>

        {!staged && (
          <div className="field">
            <label htmlFor="backup-file">Backup file</label>
            <input id="backup-file" type="file" accept=".zip,application/zip" disabled={busy !== undefined}
              onChange={(e) => void upload(e.target.files)} />
            <p className="hint">{busy === 'upload' ? 'Uploading and checking…' : 'It is checked first. Nothing changes until you confirm.'}</p>
          </div>
        )}

        {staged && (
          <>
            <p className="import-line">
              <span>
                <strong>The backup</strong>, made {formatWhen(staged.backup.createdAt)}
                {staged.backup.version ? ` by NodeGraph ${staged.backup.version}` : ''}: {contents(staged.backup.contents, staged.backup.runs)}.
              </span>
            </p>
            <p className="import-line"><span><strong>Here now</strong>, to be replaced: {contents(staged.current)}.</span></p>
            {staged.warnings.map((w) => (
              <p className="import-line warn small" key={w}><TriangleAlert size={13} /><span>{w}</span></p>
            ))}
            <div className="field" style={{ marginTop: 10 }}>
              <label className="toggle">
                <input type="checkbox" checked={inactive} disabled={restarting} onChange={(e) => setInactive(e.target.checked)} /> Restore every workflow inactive
              </label>
              <p className="hint">
                Otherwise workflows that were active in the backup start their schedules and triggers again. Tick this
                when the NodeGraph the backup came from is still running.
              </p>
            </div>
            {restarting && (
              <p className="import-line" role="status">
                <span>
                  Restarting NodeGraph… this page reloads when it is back.
                  {waited && ' Still waiting: if NodeGraph doesn\'t run in Docker (or under something else that restarts it), start it again yourself.'}
                </span>
              </p>
            )}
          </>
        )}

        {error && <p className="import-line danger"><CircleAlert size={14} /><span>{error}</span></p>}
      </section>

      <div className="run-dialog-actions">
        <button type="button" className="button" disabled={restarting} onClick={onClose}>Close</button>
        {staged && (
          <>
            <button type="button" className="button" disabled={restarting} onClick={() => void cancel()}>Discard the upload</button>
            <button type="button" className="button primary" disabled={restarting} onClick={() => void restore()}>
              <RotateCcw size={14} /> {restarting ? 'Restarting…' : 'Restore and restart'}
            </button>
          </>
        )}
      </div>
    </dialog>
  );
}
