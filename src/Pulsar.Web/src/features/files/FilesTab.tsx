import { useQueryClient } from '@tanstack/react-query';
import { File as FileIcon, Folder, Link2 } from 'lucide-react';
import { useEffect, useRef, useState, type FormEvent } from 'react';
import { useTranslation } from 'react-i18next';
import { useBlocker, useSearchParams } from 'react-router';
import { ApiError } from '../../api/client';
import { endsSession } from '../../app/queryClient';
import { Button, Spinner } from '../../components/ui/Button';
import { RowActions } from '../../components/ui/RowActions';
import { Dialog } from '../../components/ui/Dialog';
import { Alert, Badge, Card, Table, Td, Th } from '../../components/ui/Display';
import { Checkbox, Field, Input } from '../../components/ui/Form';
import { errorMessage } from '../../lib/errors';
import { useFormatDate, useFormatFileSize } from '../../lib/format';
import { canAnywhere, canOnServer, Permission } from '../../lib/permissions';
import { invalidateAfterChange } from '../../lib/queries';
import { sessionKey, useCurrentUser } from '../auth/api';
import { useNodes } from '../nodes/api';
import type { ServerDetails } from '../servers/api';
import {
  downloadUrl,
  fileKeys,
  isZip,
  MAX_EDITABLE_BYTES,
  useCompressFiles,
  useCreateDirectory,
  useDeleteFile,
  useExtractArchive,
  useFileListing,
  useMoveFile,
  writeFile,
  type FileEntry,
} from './api';
import { SftpServerHint } from '../sftp/SftpServerHint';
import { FileEditor } from './FileEditor';
import { baseName, breadcrumbs, joinPath, nameProblem, parentPath, visibleName } from './paths';

/**
 * The server's files (docs/architecture/07, "Files"): a folder at a time, with the folder and the open file in the
 * address (?path=…, ?file=…) so they survive a reload and can be shared. Links (junctions, symbolic links) are listed
 * but never followed.
 */
export function FilesTab({ details }: { details: ServerDetails }) {
  const me = useCurrentUser();
  const [search, setSearch] = useSearchParams();
  const { server } = details;
  const canEdit = canOnServer(me, server, Permission.ServerFilesEdit);
  // What a name may hold depends on its node's platform; unknown (no right to list nodes, not loaded yet): the stricter, Windows.
  const canListNodes = canAnywhere(me, Permission.NodeView, Permission.NodeManage, Permission.ServerCreate);
  const platform = useNodes(canListNodes).data?.find((node) => node.id === server.nodeId)?.platform;
  const path = search.get('path') ?? '';
  const file = search.get('file');

  const go = (changes: { path?: string; file?: string | null }) => {
    const next = new URLSearchParams(search);
    if (changes.path !== undefined) {
      if (changes.path === '') {
        next.delete('path');
      } else {
        next.set('path', changes.path);
      }
    }
    if (changes.file !== undefined) {
      if (changes.file === null) {
        next.delete('file');
      } else {
        next.set('file', changes.file);
      }
    }
    setSearch(next);
  };

  if (file) {
    return (
      <FileEditor
        // The same path on another server is another file.
        key={`${server.id}:${file}`}
        serverId={server.id}
        path={file}
        canEdit={canEdit}
        onClose={() => go({ file: null, path: parentPath(file) })}
      />
    );
  }
  return (
    <>
      <FileBrowser
        serverId={server.id}
        path={path}
        canEdit={canEdit}
        platform={platform}
        // Operations that rewrite files (provision, install, update, restore, delete): the node refuses changes meanwhile.
        // A backup only reads them, and the file manager's zips work beside other changes.
        busy={server.activeOperation !== null && !besideFileChanges.has(server.activeOperation.type)}
        // The panel runs one operation at a time on a server: a zip waits for the one under way.
        operating={server.activeOperation !== null}
        connected={server.nodeConnected}
        onOpenFolder={(folder) => go({ path: folder })}
        onOpenFile={(target) => go({ file: target })}
      />
      <SftpServerHint shortId={server.shortId} />
    </>
  );
}

interface FileBrowserProps {
  serverId: string;
  path: string;
  canEdit: boolean;
  /** The server's node's platform, which says what names the files may have. */
  platform?: string | undefined;
  busy: boolean;
  /** An operation runs on the server: no zip can start meanwhile. */
  operating: boolean;
  /** Changes go through the node: none while it is disconnected. */
  connected: boolean;
  onOpenFolder: (path: string) => void;
  onOpenFile: (path: string) => void;
}

type NameAction = { kind: 'folder' } | { kind: 'file' } | { kind: 'rename'; entry: FileEntry };

type ArchiveAction = { kind: 'compress'; entries: [FileEntry, ...FileEntry[]] } | { kind: 'extract'; entry: FileEntry };

/** Operations during which the node still takes changes to the files. */
const besideFileChanges = new Set(['backupCreate', 'filesCompress', 'filesExtract']);

/** Pulsar's own folder (by its name or its 8.3 short name): Pulsar changes it, and never zips it. */
function inPulsarFolder(path: string): boolean {
  return /^(\.pulsar|pulsar~[0-9]+)$/i.test(path.split('/')[0] ?? '');
}

function FileBrowser({
  serverId,
  path,
  canEdit,
  platform,
  busy,
  operating,
  connected,
  onOpenFolder,
  onOpenFile,
}: FileBrowserProps) {
  const { t } = useTranslation();
  const formatDate = useFormatDate();
  const formatSize = useFormatFileSize();
  const listing = useFileListing(serverId, path);
  const remove = useDeleteFile(serverId);
  const [naming, setNaming] = useState<NameAction | null>(null);
  const [archiving, setArchiving] = useState<ArchiveAction | null>(null);
  // The names checked in this folder; a name no longer listed (deleted, renamed elsewhere) is no longer chosen.
  const [checked, setChecked] = useState<ReadonlySet<string>>(new Set());
  const [bulk, setBulk] = useState<BulkDelete | null>(null);
  const [dialogDirectory, setDialogDirectory] = useState(path);
  // Back/forward can change folders while a modal is open. Drop that folder's dialogs and selection before rendering
  // another one; uploads stay mounted and finish in the folder they captured when they started.
  if (dialogDirectory !== path) {
    setDialogDirectory(path);
    setNaming(null);
    setArchiving(null);
    setChecked(new Set());
    setBulk(null);
  }
  const uploads = useUploads(serverId, path);
  const input = useRef<HTMLInputElement>(null);
  const blocked = busy || !connected;

  const deleteEntry = (entry: FileEntry) => {
    const message = entry.kind === 'directory' ? 'files.deleteFolderConfirm' : 'files.deleteConfirm';
    if (window.confirm(t(message, { name: visibleName(entry.name) }))) {
      remove.mutate(joinPath(path, entry.name));
    }
  };

  const entries = listing.data?.entries ?? [];
  const chosen = entries.filter((entry) => checked.has(entry.name));
  const allChosen = entries.length > 0 && chosen.length === entries.length;
  // Zips take files and folders, never links or Pulsar's own folder (the same as each row offers).
  const zippable = chosen.filter((entry) => entry.kind !== 'link' && !inPulsarFolder(joinPath(path, entry.name)));
  const deleting = bulk?.state === 'running';
  const check = (name: string, on: boolean) =>
    setChecked((current) => {
      const next = new Set(current);
      if (on) {
        next.add(name);
      } else {
        next.delete(name);
      }
      return next;
    });

  /** Deletes the chosen entries one after another, after asking once; says which ones could not be deleted. */
  const deleteChosen = async () => {
    const targets = [...chosen];
    if (targets.length === 0 || !window.confirm(t('files.selection.deleteConfirm', { count: targets.length }))) {
      return;
    }
    const failed: { name: string; error: unknown }[] = [];
    setBulk({ state: 'running', done: 0, total: targets.length, failed });
    for (const [i, entry] of targets.entries()) {
      try {
        await remove.mutateAsync(joinPath(path, entry.name));
      } catch (error) {
        failed.push({ name: entry.name, error });
      }
      setBulk({ state: 'running', done: i + 1, total: targets.length, failed: [...failed] });
    }
    setBulk({ state: 'done', done: targets.length, total: targets.length, failed });
    setChecked(new Set(failed.map((f) => f.name)));
  };

  return (
    <div className="space-y-4">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <nav aria-label={t('files.location')} className="flex min-w-0 flex-wrap items-center gap-1 font-mono text-sm">
          <button type="button" onClick={() => onOpenFolder('')} className="rounded px-1 text-accent hover:underline">
            {t('files.root')}
          </button>
          {breadcrumbs(path).map((crumb, i, all) => (
            <span key={crumb.path} className="flex items-center gap-1">
              <span className="text-muted">/</span>
              {i === all.length - 1 ? (
                <span aria-current="location">{visibleName(crumb.name)}</span>
              ) : (
                <button
                  type="button"
                  onClick={() => onOpenFolder(crumb.path)}
                  className="rounded px-1 text-accent hover:underline"
                >
                  {visibleName(crumb.name)}
                </button>
              )}
            </span>
          ))}
        </nav>
        <div className="flex flex-wrap gap-2">
          <Button variant="ghost" busy={listing.isFetching} onClick={() => void listing.refetch()}>
            {t('files.refresh')}
          </Button>
          {canEdit && (
            <>
              <Button variant="secondary" disabled={blocked} onClick={() => setNaming({ kind: 'folder' })}>
                {t('files.newFolder')}
              </Button>
              <Button variant="secondary" disabled={blocked} onClick={() => setNaming({ kind: 'file' })}>
                {t('files.newFile')}
              </Button>
              <Button disabled={blocked} onClick={() => input.current?.click()}>
                {t('files.upload')}
              </Button>
              <input
                ref={input}
                type="file"
                multiple
                hidden
                aria-label={t('files.upload')}
                onChange={(event) => {
                  uploads.start(Array.from(event.target.files ?? []));
                  event.target.value = '';
                }}
              />
            </>
          )}
        </div>
      </div>

      {canEdit && !connected && <p className="text-sm text-muted">{t('files.nodeOffline')}</p>}
      {busy && <p className="text-sm text-muted">{t('files.busy')}</p>}
      {uploads.items.length > 0 && <UploadList uploads={uploads} />}
      {remove.isError && !bulk && <Alert>{errorMessage(t, remove.error)}</Alert>}
      {bulk?.state === 'running' && (
        <p role="status" className="text-sm text-muted">
          {t('files.selection.deleting', { done: bulk.done, count: bulk.total })}
        </p>
      )}
      {bulk?.state === 'done' && bulk.failed.length > 0 && (
        <Alert>
          {t('files.selection.deleteFailed', { count: bulk.failed.length })}{' '}
          {bulk.failed.map((f) => `${visibleName(f.name)}: ${errorMessage(t, f.error)}`).join(' · ')}
        </Alert>
      )}
      {canEdit && chosen.length > 0 && (
        <div
          role="toolbar"
          aria-label={t('files.selection.label')}
          className="flex flex-wrap items-center gap-2 rounded-md border border-border bg-surface-raised px-3 py-2"
        >
          <span className="mr-auto text-sm">{t('files.selection.count', { count: chosen.length })}</span>
          <Button
            variant="secondary"
            size="sm"
            disabled={blocked || operating || deleting || zippable.length === 0}
            onClick={() => {
              const [first, ...rest] = zippable;
              if (first) setArchiving({ kind: 'compress', entries: [first, ...rest] });
            }}
          >
            {t('files.selection.compress')}
          </Button>
          <Button variant="danger" size="sm" busy={deleting} disabled={blocked} onClick={() => void deleteChosen()}>
            {t('files.selection.delete')}
          </Button>
          <Button variant="ghost" size="sm" disabled={deleting} onClick={() => setChecked(new Set())}>
            {t('files.selection.clear')}
          </Button>
        </div>
      )}

      {listing.isPending && <Spinner label={t('common.loading')} />}
      {listing.isError && <Alert>{errorMessage(t, listing.error)}</Alert>}
      {listing.data && (
        <>
          {listing.data.truncated && (
            <p className="text-sm text-muted">{t('files.truncated', { count: listing.data.entries.length })}</p>
          )}
          {listing.data.skipped > 0 && (
            <p className="text-sm text-muted">{t('files.skipped', { count: listing.data.skipped })}</p>
          )}
          <Table label={t('files.title')}>
            <thead>
              <tr>
                {canEdit && (
                  <Th className="w-8">
                    <SelectBox
                      label={t('files.selection.all')}
                      checked={allChosen}
                      mixed={chosen.length > 0 && !allChosen}
                      disabled={entries.length === 0 || deleting}
                      onChange={(on) => setChecked(new Set(on ? entries.map((entry) => entry.name) : []))}
                    />
                  </Th>
                )}
                <Th>{t('files.name')}</Th>
                <Th className="hidden text-right sm:table-cell">{t('files.size')}</Th>
                <Th className="hidden xl:table-cell">{t('files.modified')}</Th>
                <Th className="text-right">
                  <span className="sr-only">{t('files.actions')}</span>
                </Th>
              </tr>
            </thead>
            <tbody>
              {path !== '' && (
                <tr>
                  {canEdit && <Td />}
                  <Td>
                    <button
                      type="button"
                      onClick={() => onOpenFolder(parentPath(path))}
                      className="font-mono text-accent hover:underline"
                    >
                      ..
                    </button>
                  </Td>
                  <Td />
                  <Td className="hidden sm:table-cell" />
                  <Td className="hidden xl:table-cell" />
                </tr>
              )}
              {listing.data.entries.length === 0 && (
                <tr>
                  {canEdit && <Td />}
                  <Td className="text-muted">{t('files.empty')}</Td>
                  <Td />
                  <Td className="hidden sm:table-cell" />
                  <Td className="hidden xl:table-cell" />
                </tr>
              )}
              {listing.data.entries.map((entry) => {
                const target = joinPath(path, entry.name);
                const editable = entry.kind === 'file' && entry.size <= MAX_EDITABLE_BYTES;
                return (
                  <tr key={entry.name}>
                    {canEdit && (
                      <Td className="w-8">
                        <SelectBox
                          label={t('files.selection.one', { name: visibleName(entry.name) })}
                          checked={checked.has(entry.name)}
                          disabled={deleting}
                          onChange={(on) => check(entry.name, on)}
                        />
                      </Td>
                    )}
                    <Td className="max-w-md">
                      <span className="flex min-w-0 items-center gap-2">
                        {entry.kind === 'directory' ? (
                          <Folder aria-hidden="true" className="size-4 shrink-0 text-accent" />
                        ) : entry.kind === 'link' ? (
                          <Link2 aria-hidden="true" className="size-4 shrink-0 text-muted" />
                        ) : (
                          <FileIcon aria-hidden="true" className="size-4 shrink-0 text-muted" />
                        )}
                        {entry.kind === 'directory' ? (
                          <button
                            type="button"
                            onClick={() => onOpenFolder(target)}
                            className="truncate font-mono text-accent hover:underline"
                          >
                            {visibleName(entry.name)}/
                          </button>
                        ) : editable ? (
                          <button
                            type="button"
                            onClick={() => onOpenFile(target)}
                            className="truncate font-mono text-accent hover:underline"
                          >
                            {visibleName(entry.name)}
                          </button>
                        ) : (
                          <span className="truncate font-mono">{visibleName(entry.name)}</span>
                        )}
                        {entry.kind === 'link' && <Badge>{t('files.link')}</Badge>}
                      </span>
                    </Td>
                    <Td className="hidden text-right sm:table-cell whitespace-nowrap tabular-nums text-muted">
                      {entry.kind === 'file' ? formatSize(entry.size) : ''}
                    </Td>
                    <Td className="hidden whitespace-nowrap text-muted xl:table-cell">
                      {formatDate(entry.modifiedAt)}
                    </Td>
                    <Td className="text-right whitespace-nowrap">
                      <RowActions name={visibleName(entry.name)}>
                        {editable && (
                          <Button
                            variant="ghost"
                            size="sm"
                            aria-label={t(canEdit ? 'files.editNamed' : 'files.viewNamed', {
                              name: visibleName(entry.name),
                            })}
                            onClick={() => onOpenFile(target)}
                          >
                            {t(canEdit ? 'files.edit' : 'files.view')}
                          </Button>
                        )}
                        {entry.kind === 'file' && (
                          <a
                            href={downloadUrl(serverId, target)}
                            className="inline-flex h-8 items-center rounded-md px-3 text-sm font-medium text-accent hover:bg-surface-raised"
                            aria-label={t('files.downloadNamed', { name: visibleName(entry.name) })}
                          >
                            {t('files.download')}
                          </a>
                        )}
                        {canEdit && (
                          <>
                            {isZip(entry) && !inPulsarFolder(target) && (
                              <Button
                                variant="ghost"
                                size="sm"
                                disabled={blocked || operating}
                                aria-label={t('files.archives.extractNamed', { name: visibleName(entry.name) })}
                                onClick={() => setArchiving({ kind: 'extract', entry })}
                              >
                                {t('files.archives.extract')}
                              </Button>
                            )}
                            {entry.kind !== 'link' && !inPulsarFolder(target) && (
                              <Button
                                variant="ghost"
                                size="sm"
                                disabled={blocked || operating}
                                aria-label={t('files.archives.compressNamed', { name: visibleName(entry.name) })}
                                onClick={() => setArchiving({ kind: 'compress', entries: [entry] })}
                              >
                                {t('files.archives.compress')}
                              </Button>
                            )}
                            <Button
                              variant="ghost"
                              size="sm"
                              disabled={blocked}
                              aria-label={t('files.renameNamed', { name: visibleName(entry.name) })}
                              onClick={() => setNaming({ kind: 'rename', entry })}
                            >
                              {t('files.rename')}
                            </Button>
                            <Button
                              variant="ghost"
                              size="sm"
                              disabled={blocked || (remove.isPending && remove.variables === target)}
                              aria-label={t('files.deleteNamed', { name: visibleName(entry.name) })}
                              onClick={() => deleteEntry(entry)}
                            >
                              {t('actions.delete')}
                            </Button>
                          </>
                        )}
                      </RowActions>
                    </Td>
                  </tr>
                );
              })}
            </tbody>
          </Table>
        </>
      )}

      {archiving && (
        <ArchiveDialog
          serverId={serverId}
          platform={platform}
          directory={path}
          action={archiving}
          onDone={() => setArchiving(null)}
        />
      )}
      {naming && (
        <NameDialog
          serverId={serverId}
          platform={platform}
          directory={path}
          action={naming}
          onDone={(created) => {
            setNaming(null);
            if (created) {
              onOpenFile(created);
            }
          }}
        />
      )}
    </div>
  );
}

interface NameDialogProps {
  serverId: string;
  platform?: string | undefined;
  directory: string;
  action: NameAction;
  /** Closes the dialog; with the path of a new file to open it in the editor. */
  onDone: (createdFile?: string) => void;
}

function NameDialog({ serverId, platform, directory, action, onDone }: NameDialogProps) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const createDirectory = useCreateDirectory(serverId);
  const move = useMoveFile(serverId);
  const [name, setName] = useState(action.kind === 'rename' ? action.entry.name : '');
  const [creating, setCreating] = useState(false);
  const [error, setError] = useState<unknown>(null);
  const [touched, setTouched] = useState(false);
  const problem = nameProblem(name, platform);
  const shown = visibleName(name);
  const pending = createDirectory.isPending || move.isPending || creating;
  const title =
    action.kind === 'folder'
      ? t('files.newFolder')
      : action.kind === 'file'
        ? t('files.newFile')
        : t('files.renameTitle', { name: visibleName(action.entry.name) });

  const submit = async (event: FormEvent) => {
    event.preventDefault();
    setTouched(true);
    if (problem) {
      return;
    }
    setError(null);
    const target = joinPath(directory, name);
    try {
      if (action.kind === 'folder') {
        await createDirectory.mutateAsync(target);
        onDone();
      } else if (action.kind === 'rename') {
        if (name !== action.entry.name) {
          await move.mutateAsync({ path: joinPath(directory, action.entry.name), destination: target });
        }
        onDone();
      } else {
        setCreating(true);
        await writeFile(serverId, target, new Blob([]), { createOnly: true });
        await queryClient.invalidateQueries({ queryKey: fileKeys.all(serverId) });
        onDone(target);
      }
    } catch (caught) {
      setError(caught);
      if (endsSession(caught)) {
        void queryClient.invalidateQueries({ queryKey: sessionKey });
      }
    } finally {
      setCreating(false);
    }
  };

  return (
    <Dialog open onOpenChange={(open) => !open && onDone()} title={title}>
      <form onSubmit={(event) => void submit(event)} className="space-y-4" noValidate>
        {error !== null && <Alert>{errorMessage(t, error)}</Alert>}
        <Field
          label={t('files.name')}
          error={touched && problem ? t(`files.nameProblems.${problem}`) : undefined}
          // An input draws direction controls: the field alone could show a spoofed name under a safe title.
          hint={shown !== name ? t('files.hiddenInName', { name: shown }) : undefined}
        >
          {(ids) => (
            <Input {...ids} autoFocus value={name} onChange={(e) => setName(e.target.value)} className="font-mono" />
          )}
        </Field>
        <div className="flex justify-end gap-2">
          <Button type="button" variant="secondary" onClick={() => onDone()}>
            {t('actions.cancel')}
          </Button>
          <Button type="submit" busy={pending}>
            {action.kind === 'rename' ? t('files.rename') : t('actions.create')}
          </Button>
        </div>
      </form>
    </Dialog>
  );
}

interface ArchiveDialogProps {
  serverId: string;
  platform?: string | undefined;
  directory: string;
  action: ArchiveAction;
  onDone: () => void;
}

/** A name without its last extension: "world" for "world.zip", "server" for "server.properties". */
function stem(name: string): string {
  const dot = name.lastIndexOf('.');
  return dot > 0 ? name.slice(0, dot) : name;
}

/**
 * Zips a file or folder into a new zip beside it, or writes a zip's files into a folder (by default a new one named
 * like the zip; empty: this folder). The node does it as an operation: the server's page shows how far it got.
 */
function ArchiveDialog({ serverId, platform, directory, action, onDone }: ArchiveDialogProps) {
  const { t } = useTranslation();
  const compress = useCompressFiles(serverId);
  const extract = useExtractArchive(serverId);
  const entries: [FileEntry, ...FileEntry[]] = action.kind === 'compress' ? action.entries : [action.entry];
  const [entry] = entries;
  const several = entries.length > 1;
  const [target, setTarget] = useState(
    action.kind === 'extract'
      ? stem(entry.name)
      : several
        ? `${directory === '' ? 'server' : baseName(directory)}.zip`
        : `${entry.kind === 'directory' ? entry.name : stem(entry.name)}.zip`,
  );
  const [overwrite, setOverwrite] = useState(false);
  const [touched, setTouched] = useState(false);
  // A zip's name is required; the folder it is written into may be this one (empty).
  const problem = action.kind === 'compress' || target !== '' ? nameProblem(target, platform) : null;
  const shown = visibleName(target);
  const error = compress.error ?? extract.error;

  const submit = async (event: FormEvent) => {
    event.preventDefault();
    setTouched(true);
    if (problem) {
      return;
    }
    try {
      if (action.kind === 'compress') {
        await compress.mutateAsync({
          directory,
          names: entries.map((e) => e.name),
          archive: joinPath(directory, target),
        });
      } else {
        await extract.mutateAsync({
          archive: joinPath(directory, entry.name),
          destination: target === '' ? directory : joinPath(directory, target),
          overwrite,
        });
      }
      onDone();
    } catch {
      // Shown in the dialog.
    }
  };

  return (
    <Dialog
      open
      onOpenChange={(open) => !open && onDone()}
      title={
        several
          ? t('files.selection.compressTitle', { count: entries.length })
          : t(action.kind === 'compress' ? 'files.archives.compressTitle' : 'files.archives.extractTitle', {
              name: visibleName(entry.name),
            })
      }
      description={t(action.kind === 'compress' ? 'files.archives.compressHint' : 'files.archives.extractHint')}
    >
      <form onSubmit={(event) => void submit(event)} className="space-y-4" noValidate>
        {error && <Alert>{errorMessage(t, error)}</Alert>}
        <Field
          label={t(action.kind === 'compress' ? 'files.archives.zipName' : 'files.archives.folder')}
          error={touched && problem ? t(`files.nameProblems.${problem}`) : undefined}
          hint={
            shown !== target
              ? t('files.hiddenInName', { name: shown })
              : action.kind === 'extract'
                ? t('files.archives.folderHint')
                : undefined
          }
        >
          {(ids) => (
            <Input
              {...ids}
              autoFocus
              value={target}
              onChange={(e) => setTarget(e.target.value)}
              className="font-mono"
            />
          )}
        </Field>
        {action.kind === 'extract' && (
          <Checkbox
            label={t('files.archives.overwrite')}
            checked={overwrite}
            onChange={(e) => setOverwrite(e.target.checked)}
          />
        )}
        <div className="flex justify-end gap-2">
          <Button type="button" variant="secondary" onClick={onDone}>
            {t('actions.cancel')}
          </Button>
          <Button type="submit" busy={compress.isPending || extract.isPending}>
            {t(action.kind === 'compress' ? 'files.archives.compress' : 'files.archives.extract')}
          </Button>
        </div>
      </form>
    </Dialog>
  );
}

interface BulkDelete {
  state: 'running' | 'done';
  done: number;
  total: number;
  failed: { name: string; error: unknown }[];
}

/** A row's (or every row's) checkbox, named for screen readers; partly checked when only some rows are. */
function SelectBox({
  label,
  checked,
  mixed = false,
  disabled,
  onChange,
}: {
  label: string;
  checked: boolean;
  mixed?: boolean;
  disabled?: boolean;
  onChange: (on: boolean) => void;
}) {
  const box = useRef<HTMLInputElement>(null);
  useEffect(() => {
    if (box.current) box.current.indeterminate = mixed;
  }, [mixed]);
  return (
    <input
      ref={box}
      type="checkbox"
      aria-label={label}
      checked={checked}
      disabled={disabled}
      onChange={(event) => onChange(event.target.checked)}
      className="size-4 cursor-pointer accent-[var(--pulsar-accent)] disabled:cursor-not-allowed"
    />
  );
}

interface Upload {
  id: number;
  serverId: string;
  name: string;
  /** The folder it goes to: the one open when it was chosen, not the one open when it is retried. */
  directory: string;
  file: File;
  progress: number;
  state: 'queued' | 'uploading' | 'done' | 'failed' | 'exists' | 'cancelled' | 'unconfirmed';
  overwrite: boolean;
  error?: unknown;
}

/** Files uploaded into the folder one after another, with their progress; an existing name asks before replacing. */
function useUploads(serverId: string, directory: string) {
  const queryClient = useQueryClient();
  const [items, setItems] = useState<Upload[]>([]);
  const counter = useRef(0);
  const queue = useRef(Promise.resolve());
  const controllers = useRef(new Map<number, { controller: AbortController; running: boolean }>());
  const mounted = useRef(true);
  useEffect(() => {
    mounted.current = true;
    const active = controllers.current;
    return () => {
      mounted.current = false;
      for (const { controller } of active.values()) controller.abort();
      active.clear();
    };
  }, [serverId]);

  // The uploads are this view's: opening a file in the editor, another tab of the server or another page ends them
  // (the queued files with them). Whoever leaves while some still run is asked first; going to another folder is no leaving.
  const { t } = useTranslation();
  const busy = items.some(
    (item) => item.serverId === serverId && (item.state === 'queued' || item.state === 'uploading'),
  );
  const blocker = useBlocker(({ currentLocation, nextLocation }) => {
    if (!busy) return false;
    const next = new URLSearchParams(nextLocation.search);
    return currentLocation.pathname !== nextLocation.pathname || next.get('tab') !== 'files' || next.has('file');
  });
  useEffect(() => {
    if (blocker.state === 'blocked') {
      if (window.confirm(t('files.editor.discardUploads'))) {
        blocker.proceed();
      } else {
        blocker.reset();
      }
    }
  }, [blocker, t]);
  useEffect(() => {
    if (!busy) return;
    const warn = (event: BeforeUnloadEvent) => event.preventDefault();
    window.addEventListener('beforeunload', warn);
    return () => window.removeEventListener('beforeunload', warn);
  }, [busy]);

  const update = (id: number, change: Partial<Upload>) => {
    if (mounted.current) setItems((current) => current.map((item) => (item.id === id ? { ...item, ...change } : item)));
  };

  const run = ({ id, file, directory: target, serverId: owner }: Upload, overwrite: boolean) => {
    if (controllers.current.has(id)) return;
    const transfer = { controller: new AbortController(), running: false };
    controllers.current.set(id, transfer);
    update(id, { state: 'queued', progress: 0, error: undefined, overwrite });
    queue.current = queue.current.then(async () => {
      try {
        if (transfer.controller.signal.aborted || !mounted.current) return;
        transfer.running = true;
        update(id, { state: 'uploading' });
        await writeFile(owner, joinPath(target, file.name), file, {
          createOnly: !overwrite,
          signal: transfer.controller.signal,
          onProgress: (progress) => update(id, { progress }),
        });
        update(id, { state: 'done', progress: 1 });
        await queryClient.invalidateQueries({ queryKey: fileKeys.listing(owner, target) });
      } catch (error) {
        if (error instanceof DOMException && error.name === 'AbortError') {
          // A request already sent can be committed by the agent before the browser sees its answer.
          update(id, { state: 'unconfirmed' });
          void invalidateAfterChange(queryClient, { queryKey: fileKeys.listing(owner, target), exact: true });
          return;
        }
        update(
          id,
          error instanceof ApiError && error.code === 'files.exists' ? { state: 'exists' } : { state: 'failed', error },
        );
        if (endsSession(error)) {
          void queryClient.invalidateQueries({ queryKey: sessionKey });
        }
      } finally {
        if (controllers.current.get(id) === transfer) controllers.current.delete(id);
      }
    });
  };

  return {
    // A question about a name is asked in the folder it is about: elsewhere it would read as about that folder's files.
    items: items.filter(
      (item) => item.serverId === serverId && (item.state !== 'exists' || item.directory === directory),
    ),
    start: (files: File[]) => {
      const added = files.map((file) => ({
        id: ++counter.current,
        serverId,
        name: file.name,
        directory,
        file,
        progress: 0,
        state: 'queued' as const,
        overwrite: false,
      }));
      setItems((current) => [
        ...current.filter((item) => item.serverId === serverId && item.state !== 'done' && item.state !== 'cancelled'),
        ...added,
      ]);
      for (const item of added) {
        run(item, false);
      }
    },
    replace: (item: Upload) => run(item, true),
    retry: (item: Upload) => run(item, item.overwrite),
    cancel: (item: Upload) => {
      const transfer = controllers.current.get(item.id);
      if (transfer) {
        transfer.controller.abort();
        if (!transfer.running) {
          controllers.current.delete(item.id);
          update(item.id, { state: 'cancelled' });
        }
      }
    },
    dismiss: (item: Upload) => setItems((current) => current.filter((other) => other.id !== item.id)),
  };
}

function UploadList({ uploads }: { uploads: ReturnType<typeof useUploads> }) {
  const { t } = useTranslation();
  return (
    <Card className="divide-y divide-border">
      {uploads.items.map((item) => {
        const percent = Math.round(item.progress * 100);
        return (
          <div key={item.id} role="group" aria-label={visibleName(item.name)} className="space-y-2 px-4 py-3">
            <div className="flex flex-wrap items-center justify-between gap-2 text-sm">
              <span className="truncate font-mono">{visibleName(baseName(item.name))}</span>
              <span className="text-muted">
                {item.state === 'queued' && t('files.queue.queued')}
                {item.state === 'uploading' && t('files.uploads.progress', { percent })}
                {item.state === 'done' && t('files.uploads.done')}
                {item.state === 'cancelled' && t('files.queue.cancelled')}
              </span>
            </div>
            {item.state === 'uploading' && (
              <div
                role="progressbar"
                aria-label={t('files.uploads.label', { name: visibleName(item.name) })}
                aria-valuemin={0}
                aria-valuemax={100}
                aria-valuenow={percent}
                className="h-1.5 overflow-hidden rounded-full bg-bg"
              >
                <div className="h-full rounded-full bg-accent transition-[width]" style={{ width: `${percent}%` }} />
              </div>
            )}
            {item.state === 'exists' && (
              <div className="flex flex-wrap items-center gap-2 text-sm">
                <span>{t('files.uploads.exists')}</span>
                <Button size="sm" variant="danger" onClick={() => uploads.replace(item)}>
                  {t('files.uploads.replace')}
                </Button>
                <Button size="sm" variant="secondary" onClick={() => uploads.dismiss(item)}>
                  {t('files.uploads.skip')}
                </Button>
              </div>
            )}
            {item.state === 'failed' && <Alert>{errorMessage(t, item.error)}</Alert>}
            {item.state === 'unconfirmed' && (
              <p role="status" className="text-sm text-muted">
                {t('files.queue.unconfirmed')}
              </p>
            )}
            <p className="break-all text-xs text-muted">{visibleName(joinPath(item.directory, item.name))}</p>
            <div className="flex flex-wrap gap-2">
              {(item.state === 'queued' || item.state === 'uploading') && (
                <Button size="sm" variant="secondary" onClick={() => uploads.cancel(item)}>
                  {t('actions.cancel')}
                </Button>
              )}
              {(item.state === 'failed' || item.state === 'cancelled') && (
                <Button size="sm" variant="secondary" onClick={() => uploads.retry(item)}>
                  {t('actions.retry')}
                </Button>
              )}
              {(item.state === 'failed' ||
                item.state === 'cancelled' ||
                item.state === 'done' ||
                item.state === 'unconfirmed') && (
                <Button size="sm" variant="ghost" onClick={() => uploads.dismiss(item)}>
                  {t('files.queue.dismiss')}
                </Button>
              )}
            </div>
          </div>
        );
      })}
    </Card>
  );
}
