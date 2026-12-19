import { QueryClient } from '@tanstack/react-query';
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { createMemoryRouter } from 'react-router';
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import type { Schemas } from '../../api/client';
import { App } from '../../app/App';
import { initI18n } from '../../app/i18n';
import { routes } from '../../app/routes';
import { adminUser, fakeApi, json, problem, session } from '../../test/fakeApi';
import { connections, openedConnection } from '../../test/fakeSignalR';
import { serverActions, serverDisplayState } from '../servers/serverStatus';

const serverId = '0192f1a0-0000-7000-8000-0000000000e1';
const manager = {
  ...adminUser,
  permissions: [
    'server.view',
    'server.backups.view',
    'server.backups.create',
    'server.backups.restore',
    'server.backups.delete',
  ],
};
const viewer = { ...adminUser, permissions: ['server.view', 'server.backups.view'] };

const server: Schemas['ServerSummary'] = {
  id: serverId,
  shortId: 'k3x7m2qa',
  name: 'Retakes',
  nodeId: '0192f1a0-0000-7000-8000-0000000000a1',
  nodeName: 'Buenos Aires 1',
  nodeConnected: true,
  templateId: '0192f1a0-0000-7000-8000-0000000000f1',
  templateName: 'Counter-Strike 2',
  templateKey: 'cs2',
  gameAddress: null,
  gameUpdateAvailable: false,
  installState: 'installed',
  runtimeState: 'offline',
  desiredState: 'stopped',
  lastStateReason: null,
  lastExitCode: null,
  lastStartedAt: null,
  lastStoppedAt: null,
  activeOperation: null,
  createdAt: '2026-10-02T12:00:00Z',
};

function details(changes: Partial<Schemas['ServerSummary']> = {}): Schemas['ServerDetails'] {
  return {
    server: { ...server, ...changes },
    description: null,
    autoStart: false,
    restartOnCrash: true,
    templateKey: 'cs2',
    templateVersion: '1.0.0',
    canUpdate: true,
    ports: [],
    recentOperations: [],
    limits: { cpuPercent: null, memoryMb: null, databases: 2 },
    hasAddons: false,
    hasMods: false,
  };
}

function backup(changes: Partial<Schemas['BackupView']>): Schemas['BackupView'] {
  return {
    id: '0192f1a0-0000-7000-8000-0000000000b1',
    name: 'Before the update',
    status: 'completed',
    size: 3 * 1024 * 1024,
    fileCount: 42,
    skippedFiles: 0,
    sha256: 'ab'.repeat(32),
    locked: false,
    createdVia: 'user',
    createdAt: '2026-10-03T10:00:00Z',
    completedAt: '2026-10-03T10:00:05Z',
    durationSeconds: 4.6,
    errorMessage: null,
    operationId: '0192f1a0-0000-7000-8000-0000000000c1',
    remoteStatus: 'none',
    remoteError: null,
    copyMode: 'stopped',
    snapshotError: null,
    gameSave: null,
    hasGameDatabase: false,
    whole: false,
    ...changes,
  };
}

const list: Schemas['BackupList'] = {
  limit: null,
  storageId: null,
  storages: [],
  backups: [
    backup({}),
    backup({
      id: '0192f1a0-0000-7000-8000-0000000000b2',
      name: 'Nightly',
      createdVia: 'schedule',
      locked: true,
      skippedFiles: 2,
      copyMode: 'live',
      snapshotError: 'snapshot.not_permitted',
      gameSave: 'unconfirmed',
    }),
    backup({
      id: '0192f1a0-0000-7000-8000-0000000000b4',
      name: 'While playing',
      copyMode: 'snapshot',
      gameSave: 'confirmed',
    }),
    backup({
      id: '0192f1a0-0000-7000-8000-0000000000b5',
      name: 'Started meanwhile',
      copyMode: 'live',
      snapshotError: 'snapshot.game_started',
    }),
    backup({
      id: '0192f1a0-0000-7000-8000-0000000000b3',
      name: 'Broken',
      status: 'failed',
      size: null,
      fileCount: null,
      sha256: null,
      durationSeconds: null,
      errorMessage: 'There is not enough space on the disk.',
      errorCode: 'files.disk_full',
    }),
  ],
};

function renderAt(path: string) {
  const router = createMemoryRouter(routes, { initialEntries: [path] });
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false, refetchInterval: false } } });
  render(<App router={router} queryClient={queryClient} />);
  return router;
}

function row(name: string): HTMLElement {
  const table = screen.getByRole('table', { name: 'Backups' });
  return within(table)
    .getAllByRole('row')
    .find((r) => within(r).queryByText(name) !== null) as HTMLElement;
}

beforeAll(async () => {
  await initI18n('en-US');
});

afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('backups tab', () => {
  it('keeps the last confirmed save out of the retention preview and the estimated space', async () => {
    const items = [
      backup({ id: 'a', name: 'Latest', createdAt: '2026-10-03T11:00:00Z', gameSave: 'unconfirmed' }),
      backup({ id: 'b', name: 'Last good', createdAt: '2026-10-03T10:00:00Z', gameSave: 'confirmed' }),
      backup({ id: 'c', name: 'Old', createdAt: '2026-10-03T09:00:00Z', gameSave: 'confirmed' }),
    ];
    fakeApi({
      'GET /api/v1/auth/session': session(manager),
      [`GET /api/v1/servers/${serverId}`]: () => json(details()),
      [`GET /api/v1/servers/${serverId}/backups`]: () => json({ ...list, backups: items }),
    });
    renderAt(`/servers/${serverId}?tab=backups`);
    await userEvent.type(await screen.findByLabelText('Backups to keep'), '1');
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    const dialog = await screen.findByRole('dialog', { name: 'Retention' });
    const candidates = within(dialog).getByRole('list');
    expect(candidates).toHaveTextContent('Old');
    expect(candidates).not.toHaveTextContent('Last good');
    expect(within(dialog).getByRole('status')).toHaveTextContent('Eligible backups: 1 · Estimated space: 3 MB');
  });

  it('counts an unlocked whole copy separately and keeps the latest regular backup without a save warning', async () => {
    const items = [
      backup({ id: 'copy', name: 'Transfer', whole: true, createdAt: '2026-10-03T12:00:00Z' }),
      backup({ id: 'a', name: 'Latest', createdAt: '2026-10-03T11:00:00Z', gameSave: 'unconfirmed' }),
      backup({ id: 'b', name: 'Offline', createdAt: '2026-10-03T10:00:00Z', gameSave: null }),
      backup({ id: 'c', name: 'Old', createdAt: '2026-10-03T09:00:00Z', gameSave: 'confirmed' }),
    ];
    fakeApi({
      'GET /api/v1/auth/session': session(manager),
      [`GET /api/v1/servers/${serverId}`]: () => json(details()),
      [`GET /api/v1/servers/${serverId}/backups`]: () => json({ ...list, backups: items }),
    });
    renderAt(`/servers/${serverId}?tab=backups`);
    await userEvent.type(await screen.findByLabelText('Backups to keep'), '1');
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    const dialog = within(await screen.findByRole('dialog', { name: 'Retention' }));
    expect(dialog.getByRole('list')).toHaveTextContent('Transfer');
    expect(dialog.getByRole('list')).toHaveTextContent('Old');
    expect(dialog.getByRole('status')).toHaveTextContent('Eligible backups: 2 · Estimated space: 6 MB');
  });

  it('lists backups with what they hold and how they ended', async () => {
    fakeApi({
      'GET /api/v1/auth/session': session(manager),
      [`GET /api/v1/servers/${serverId}`]: () => json(details()),
      [`GET /api/v1/servers/${serverId}/backups`]: () => json(list),
    });

    renderAt(`/servers/${serverId}?tab=backups`);

    await screen.findByRole('table', { name: 'Backups' });
    expect(row('Before the update')).toHaveTextContent('42 files · 5 s');
    expect(row('Before the update')).toHaveTextContent('3 MB');
    expect(row('Before the update')).toHaveTextContent('Ready');
    expect(screen.getByRole('link', { name: 'Download Before the update' })).toHaveAttribute(
      'href',
      `/api/v1/servers/${serverId}/backups/0192f1a0-0000-7000-8000-0000000000b1/download`,
    );
    expect(row('Nightly')).toHaveTextContent('Locked');
    expect(row('Nightly')).toHaveTextContent('scheduled');
    expect(row('Nightly')).toHaveTextContent('2 files left out (in use)');
    expect(row('Nightly')).toHaveTextContent(
      'Copied while the game ran, without a snapshot (the agent is not running as an administrator) · the game did not confirm its save',
    );
    expect(row('While playing')).toHaveTextContent('Copied from a snapshot of the disk · the game saved first');
    expect(row('Started meanwhile')).toHaveTextContent(
      'Copied while the game ran, without a snapshot (the game started while its files were read)',
    );
    expect(row('Before the update')).not.toHaveTextContent('Copied'); // the server was stopped: nothing to say
    expect(screen.getByRole('button', { name: 'Delete Nightly' })).toBeDisabled();
    expect(row('Broken')).toHaveTextContent('Failed');
    // Why, in the user's language; the code only as a tooltip.
    expect(within(row('Broken')).getByText("The node's disk is full.")).toHaveAttribute('title', 'files.disk_full');
    expect(row('Broken')).not.toHaveTextContent('There is not enough space on the disk.');
    expect(screen.queryByRole('link', { name: 'Download Broken' })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Restore Broken' })).not.toBeInTheDocument();
  });

  it('makes a backup, warning when the server runs', async () => {
    const created: unknown[] = [];
    fakeApi({
      'GET /api/v1/auth/session': session(manager),
      [`GET /api/v1/servers/${serverId}`]: () => json(details({ runtimeState: 'running', desiredState: 'running' })),
      [`GET /api/v1/servers/${serverId}/backups`]: () =>
        json({ limit: null, storageId: null, storages: [], backups: [] }),
      [`POST /api/v1/servers/${serverId}/backups`]: async (request) => {
        created.push(await request.json());
        return json(backup({ status: 'creating' }), 201);
      },
    });

    renderAt(`/servers/${serverId}?tab=backups`);

    expect(await screen.findByText('No backups yet.')).toBeInTheDocument();
    expect(screen.getByText('Stop the server to restore a backup.')).toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: 'Create backup' }));
    const dialog = await screen.findByRole('dialog', { name: 'Create a backup' });
    expect(within(dialog).getByText(/The server is running/)).toBeInTheDocument();
    await userEvent.type(within(dialog).getByLabelText('Name'), '  Before the map change  ');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Create backup' }));

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    expect(created).toEqual([{ name: 'Before the map change' }]);
  });

  it('restores, locks and deletes after asking', async () => {
    const calls: string[] = [];
    fakeApi({
      'GET /api/v1/auth/session': session(manager),
      [`GET /api/v1/servers/${serverId}`]: () => json(details()),
      [`GET /api/v1/servers/${serverId}/backups`]: () => json(list),
      [`POST /api/v1/servers/${serverId}/backups/0192f1a0-0000-7000-8000-0000000000b1/restore`]: (request) => {
        calls.push(`restore ${new URL(request.url).search}`);
        return new Response(null, { status: 204 });
      },
      [`PUT /api/v1/servers/${serverId}/backups/0192f1a0-0000-7000-8000-0000000000b1/lock`]: async (request) => {
        calls.push(`lock ${JSON.stringify(await request.json())}`);
        return json(backup({ locked: true }));
      },
      [`DELETE /api/v1/servers/${serverId}/backups/0192f1a0-0000-7000-8000-0000000000b3`]: () => {
        calls.push('delete');
        return new Response(null, { status: 204 });
      },
    });
    renderAt(`/servers/${serverId}?tab=backups`);
    await screen.findByRole('table', { name: 'Backups' });
    vi.spyOn(window, 'confirm').mockReturnValue(true);

    // Asked first; cancelled, nothing happens.
    await userEvent.click(screen.getByRole('button', { name: 'Restore Before the update' }));
    let dialog = await screen.findByRole('dialog', { name: 'Restore Before the update' });
    expect(dialog).toHaveTextContent("The backup's files replace the current ones in Retakes.");
    expect(dialog).toHaveTextContent('Files the backup does not have stay as they are.');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }));
    expect(calls).toEqual([]);

    // Restored clean: the files made after the backup go first.
    await userEvent.click(screen.getByRole('button', { name: 'Restore Before the update' }));
    dialog = await screen.findByRole('dialog', { name: 'Restore Before the update' });
    const clean = within(dialog).getByRole('checkbox', { name: 'Delete the files made after this backup' });
    expect(clean).toHaveAccessibleDescription(/^Files the backup would include but does not have are deleted first/);
    await userEvent.click(clean);
    expect(dialog).not.toHaveTextContent('Files the backup does not have stay as they are.');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Restore' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());

    await userEvent.click(screen.getByRole('button', { name: 'Lock Before the update' }));
    await userEvent.click(screen.getByRole('button', { name: 'Delete Broken' }));

    await waitFor(() => expect(calls).toEqual(['restore ?clean=true', 'lock {"locked":true}', 'delete']));
  });

  it('says a backup holds the game database, which only a full restore brings back', async () => {
    fakeApi({
      'GET /api/v1/auth/session': session(manager),
      [`GET /api/v1/servers/${serverId}`]: () => json(details()),
      [`GET /api/v1/servers/${serverId}/backups`]: () =>
        json({ ...list, backups: [backup({ hasGameDatabase: true })] }),
    });
    renderAt(`/servers/${serverId}?tab=backups`);
    const table = await screen.findByRole('table', { name: 'Backups' });
    expect(table).toHaveTextContent("With the game's database");

    await userEvent.click(screen.getByRole('button', { name: 'Restore Before the update' }));
    const dialog = await screen.findByRole('dialog', { name: 'Restore Before the update' });
    expect(dialog).toHaveTextContent("The game's database comes back first");
    await userEvent.click(within(dialog).getByRole('radio', { name: /Some files/ }));
    expect(dialog).toHaveTextContent("A restore of some files leaves the game's database as it is.");
  });

  it('restores some files and folders picked from the backup', async () => {
    const calls: string[] = [];
    const entry = (name: string, kind: 'file' | 'directory', size = 0): Schemas['FileEntry'] => ({
      name,
      kind,
      size,
      modifiedAt: '2026-10-29T10:00:00Z',
    });
    const folders: Record<string, Schemas['FileEntry'][]> = {
      '': [entry('data', 'directory'), entry('MOTD.txt', 'file', 12)],
      data: [entry('world', 'directory'), entry('server.cfg', 'file', 2048)],
      'data/world': [entry('region.dat', 'file', 4096)],
    };
    fakeApi({
      'GET /api/v1/auth/session': session(manager),
      [`GET /api/v1/servers/${serverId}`]: () => json(details()),
      [`GET /api/v1/servers/${serverId}/backups`]: () => json(list),
      [`GET /api/v1/servers/${serverId}/backups/0192f1a0-0000-7000-8000-0000000000b1/files`]: (request) => {
        const path = new URL(request.url).searchParams.get('path') ?? '';
        calls.push(`list ${path}`);
        return json({ path, entries: folders[path] ?? [], truncated: false, skipped: 0 });
      },
      [`POST /api/v1/servers/${serverId}/backups/0192f1a0-0000-7000-8000-0000000000b1/restore-files`]: async (
        request,
      ) => {
        calls.push(`restore ${JSON.stringify(await request.json())}`);
        return new Response(null, { status: 204 });
      },
    });
    renderAt(`/servers/${serverId}?tab=backups`);
    await screen.findByRole('table', { name: 'Backups' });

    await userEvent.click(screen.getByRole('button', { name: 'Restore Before the update' }));
    const dialog = await screen.findByRole('dialog', { name: 'Restore Before the update' });
    expect(calls).toEqual([]); // the whole backup by default: nothing to list
    await userEvent.click(within(dialog).getByRole('radio', { name: 'Some files and folders' }));
    expect(within(dialog).getByRole('button', { name: 'Restore 0 items' })).toBeDisabled();

    // Into data: its world folder picked, then a file inside it is picked with it.
    await userEvent.click(await within(dialog).findByRole('button', { name: 'data/' }));
    await userEvent.click(await within(dialog).findByRole('checkbox', { name: 'Pick server.cfg' }));
    await userEvent.click(within(dialog).getByRole('checkbox', { name: 'Pick world' }));
    await userEvent.click(within(dialog).getByRole('button', { name: 'world/' }));
    const inside = await within(dialog).findByRole('checkbox', { name: 'Pick region.dat' });
    expect(inside).toBeChecked();
    expect(inside).toBeDisabled();

    // Back to the top for a file there.
    await userEvent.click(within(dialog).getByRole('button', { name: 'Backup' }));
    await userEvent.click(await within(dialog).findByRole('checkbox', { name: 'Pick MOTD.txt' }));
    expect(dialog).toHaveTextContent('3 picked');
    const clean = within(dialog).getByRole('checkbox', {
      name: 'Delete the files made after this backup in what you pick',
    });
    expect(clean).toHaveAccessibleDescription(/^In the folders you pick/);
    await userEvent.click(clean);
    await userEvent.click(within(dialog).getByRole('button', { name: 'Restore 3 items' }));

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    expect(calls).toEqual([
      'list ',
      'list data',
      'list data/world',
      'restore {"paths":["data/server.cfg","data/world","MOTD.txt"],"clean":true}',
    ]);
  });

  it('picking a folder drops what was picked inside it', async () => {
    const entry = (name: string, kind: 'file' | 'directory'): Schemas['FileEntry'] => ({
      name,
      kind,
      size: 1,
      modifiedAt: '2026-10-29T10:00:00Z',
    });
    let body = '';
    fakeApi({
      'GET /api/v1/auth/session': session(manager),
      [`GET /api/v1/servers/${serverId}`]: () => json(details()),
      [`GET /api/v1/servers/${serverId}/backups`]: () => json(list),
      [`GET /api/v1/servers/${serverId}/backups/0192f1a0-0000-7000-8000-0000000000b1/files`]: (request) => {
        const path = new URL(request.url).searchParams.get('path') ?? '';
        return json({
          path,
          entries: path === '' ? [entry('cfg', 'directory')] : [entry('server.cfg', 'file')],
          truncated: false,
          skipped: 0,
        });
      },
      [`POST /api/v1/servers/${serverId}/backups/0192f1a0-0000-7000-8000-0000000000b1/restore-files`]: async (
        request,
      ) => {
        body = JSON.stringify(await request.json());
        return new Response(null, { status: 204 });
      },
    });
    renderAt(`/servers/${serverId}?tab=backups`);
    await screen.findByRole('table', { name: 'Backups' });
    await userEvent.click(screen.getByRole('button', { name: 'Restore Before the update' }));
    const dialog = await screen.findByRole('dialog', { name: 'Restore Before the update' });
    await userEvent.click(within(dialog).getByRole('radio', { name: 'Some files and folders' }));

    await userEvent.click(await within(dialog).findByRole('button', { name: 'cfg/' }));
    await userEvent.click(await within(dialog).findByRole('checkbox', { name: 'Pick server.cfg' }));
    await userEvent.click(within(dialog).getByRole('button', { name: 'Backup' }));
    await userEvent.click(await within(dialog).findByRole('checkbox', { name: 'Pick cfg' }));
    await userEvent.click(within(dialog).getByRole('button', { name: 'Restore 1 item' }));

    await waitFor(() => expect(body).toBe('{"paths":["cfg"],"clean":false}'));
  });

  it('says when the agent is too old to show the files of a backup', async () => {
    fakeApi({
      'GET /api/v1/auth/session': session(manager),
      [`GET /api/v1/servers/${serverId}`]: () => json(details()),
      [`GET /api/v1/servers/${serverId}/backups`]: () => json(list),
      [`GET /api/v1/servers/${serverId}/backups/0192f1a0-0000-7000-8000-0000000000b1/files`]: () =>
        problem(409, 'backups.partial_unsupported', 'The agent is too old.'),
    });
    renderAt(`/servers/${serverId}?tab=backups`);
    await screen.findByRole('table', { name: 'Backups' });
    await userEvent.click(screen.getByRole('button', { name: 'Restore Before the update' }));
    const dialog = await screen.findByRole('dialog', { name: 'Restore Before the update' });
    await userEvent.click(within(dialog).getByRole('radio', { name: 'Some files and folders' }));

    expect(await within(dialog).findByRole('alert')).toHaveTextContent(
      "The node's agent cannot show a backup's files or restore some of them. Update the agent.",
    );
    // The whole backup still can be.
    await userEvent.click(within(dialog).getByRole('radio', { name: 'The whole backup' }));
    expect(within(dialog).getByRole('button', { name: 'Restore' })).toBeEnabled();
  });

  it('does not restore clean a backup that left files out', async () => {
    const calls: string[] = [];
    fakeApi({
      'GET /api/v1/auth/session': session(manager),
      [`GET /api/v1/servers/${serverId}`]: () => json(details()),
      [`GET /api/v1/servers/${serverId}/backups`]: () => json(list),
      [`POST /api/v1/servers/${serverId}/backups/0192f1a0-0000-7000-8000-0000000000b2/restore`]: (request) => {
        calls.push(`restore ${new URL(request.url).search}`);
        return new Response(null, { status: 204 });
      },
    });
    renderAt(`/servers/${serverId}?tab=backups`);
    await screen.findByRole('table', { name: 'Backups' });

    await userEvent.click(screen.getByRole('button', { name: 'Restore Nightly' }));
    const dialog = await screen.findByRole('dialog', { name: 'Restore Nightly' });
    const clean = within(dialog).getByRole('checkbox', { name: 'Delete the files made after this backup' });
    expect(clean).toBeDisabled();
    // Screen readers say why with the box itself.
    expect(clean).toHaveAccessibleDescription(
      'Not available: this backup left out files the game held open, and restoring clean would delete them.',
    );
    await userEvent.click(within(dialog).getByRole('button', { name: 'Restore' }));

    await waitFor(() => expect(calls).toEqual(['restore ?clean=false']));
  });

  it('says when the agent is too old to restore clean', async () => {
    fakeApi({
      'GET /api/v1/auth/session': session(manager),
      [`GET /api/v1/servers/${serverId}`]: () => json(details()),
      [`GET /api/v1/servers/${serverId}/backups`]: () => json(list),
      [`POST /api/v1/servers/${serverId}/backups/0192f1a0-0000-7000-8000-0000000000b1/restore`]: () =>
        problem(409, 'backups.clean_unsupported', "The node's agent cannot restore a backup clean (update the agent)."),
    });
    renderAt(`/servers/${serverId}?tab=backups`);
    await screen.findByRole('table', { name: 'Backups' });

    await userEvent.click(screen.getByRole('button', { name: 'Restore Before the update' }));
    const dialog = await screen.findByRole('dialog', { name: 'Restore Before the update' });
    await userEvent.click(within(dialog).getByRole('checkbox', { name: 'Delete the files made after this backup' }));
    await userEvent.click(within(dialog).getByRole('button', { name: 'Restore' }));

    expect(await within(dialog).findByRole('alert')).toHaveTextContent(
      "The node's agent cannot restore a backup clean. Update the agent.",
    );
    expect(dialog).toBeInTheDocument(); // still open: it can be restored without cleaning
  });

  it('keeps a number of backups, asking before deleting old ones', async () => {
    const limits: unknown[] = [];
    const ordered = {
      ...list,
      // The server returns newest first, with fractional seconds omitted for exact seconds.
      backups: [
        backup({ id: 'newest', name: 'Newest', createdAt: '2026-10-03T10:00:00.2+00:00' }),
        backup({ id: 'newer', name: 'Newer', createdAt: '2026-10-03T10:00:00.1+00:00' }),
        backup({ id: 'locked', name: 'Locked', locked: true, createdAt: '2026-10-03T10:00:00.1+00:00' }),
        backup({ createdAt: '2026-10-03T10:00:00+00:00' }),
        backup({ id: 'broken', name: 'Broken', status: 'failed', createdAt: '2026-10-03T09:59:59+00:00' }),
      ],
    };
    let current = ordered;
    fakeApi({
      'GET /api/v1/auth/session': session(manager),
      [`GET /api/v1/servers/${serverId}`]: () => json(details()),
      [`GET /api/v1/servers/${serverId}/backups`]: () => json(current),
      [`PUT /api/v1/servers/${serverId}/backups/settings`]: async (request) => {
        const body = (await request.json()) as { limit: number | null };
        limits.push(body);
        current = { ...ordered, limit: body.limit };
        return json(current);
      },
    });
    renderAt(`/servers/${serverId}?tab=backups`);
    const input = await screen.findByLabelText('Backups to keep');

    await userEvent.type(input, '0');
    expect(screen.getByText('A whole number from 1 to 1000, or empty to keep them all.')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Save' })).toBeDisabled();
    await userEvent.clear(input);
    await userEvent.type(input, '2');
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    const preview = await screen.findByRole('dialog', { name: 'Retention' });
    expect(within(preview).getByRole('status')).toHaveTextContent('Eligible backups: 1');
    expect(within(preview).getByRole('status')).toHaveTextContent('3 MB');
    const candidates = within(preview).getByRole('list', { name: 'Backups' });
    expect(within(candidates).getAllByRole('listitem')).toHaveLength(1);
    expect(candidates).toHaveTextContent('Before the update');
    expect(candidates).toHaveTextContent('3 MB');
    expect(limits).toEqual([]);
    await userEvent.click(within(preview).getByRole('button', { name: 'Cancel' }));
    expect(limits).toEqual([]);
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    await userEvent.click(
      within(await screen.findByRole('dialog', { name: 'Retention' })).getByRole('button', { name: 'Save' }),
    );
    expect(await screen.findByRole('status')).toHaveTextContent('Saved.');
    expect(limits).toEqual([{ limit: 2 }]);
  });

  it('does not remove the retention limit when the field holds something that is not a number', async () => {
    const limits: unknown[] = [];
    fakeApi({
      'GET /api/v1/auth/session': session(manager),
      [`GET /api/v1/servers/${serverId}`]: () => json(details()),
      [`GET /api/v1/servers/${serverId}/backups`]: () => json({ ...list, limit: 5 }),
      [`PUT /api/v1/servers/${serverId}/backups/settings`]: async (request) => {
        limits.push(await request.json());
        return json(list);
      },
    });
    renderAt(`/servers/${serverId}?tab=backups`);
    const input = await screen.findByLabelText('Backups to keep');

    // A half-typed "1e": the browser reports the value as empty, and that it cannot read what is typed.
    Object.defineProperty(input, 'validity', { configurable: true, value: { badInput: true, valid: false } });
    await userEvent.clear(input);

    expect(screen.getByText('Type a whole number, or leave it empty to keep them all.')).toBeInTheDocument();
    expect(input).toHaveAttribute('aria-invalid', 'true');
    expect(screen.getByRole('button', { name: 'Save' })).toBeDisabled();
    await userEvent.type(input, '{Enter}');
    expect(limits).toEqual([]);
  });

  it('copies new backups to the chosen storage and shows how each copy went', async () => {
    const storageId = '0192f1a0-0000-7000-8000-0000000000e9';
    const choices: unknown[] = [];
    let current: Schemas['BackupList'] = {
      limit: null,
      storageId: null,
      storages: [{ id: storageId, name: 'Cloudflare R2' }],
      backups: [
        backup({ remoteStatus: 'copied' }),
        backup({
          id: '0192f1a0-0000-7000-8000-0000000000b2',
          name: 'Nightly',
          remoteStatus: 'failed',
          remoteError: 'Remote storage refused the credentials or the bucket (AccessDenied).',
        }),
      ],
    };
    fakeApi({
      'GET /api/v1/auth/session': session(manager),
      [`GET /api/v1/servers/${serverId}`]: () => json(details()),
      [`GET /api/v1/servers/${serverId}/backups`]: () => json(current),
      [`PUT /api/v1/servers/${serverId}/backups/storage`]: async (request) => {
        const body = (await request.json()) as { storageId: string | null };
        choices.push(body);
        current = { ...current, storageId: body.storageId };
        return json(current);
      },
    });
    renderAt(`/servers/${serverId}?tab=backups`);

    await screen.findByRole('table', { name: 'Backups' });
    expect(row('Before the update')).toHaveTextContent('Copied to remote storage');
    expect(row('Nightly')).toHaveTextContent(
      'Not copied to remote storage: Remote storage refused the credentials or the bucket (AccessDenied).',
    );
    await userEvent.selectOptions(screen.getByLabelText('Copy new backups to'), storageId);
    const form = screen.getByLabelText('Copy new backups to').closest('form') as HTMLElement;
    await userEvent.click(within(form).getByRole('button', { name: 'Save' }));

    await waitFor(() => expect(choices).toEqual([{ storageId }]));
    expect(await screen.findByText('Saved.')).toBeInTheDocument();
  });

  it('follows the retention limit and the remote storage another admin changes', async () => {
    const storageId = '0192f1a0-0000-7000-8000-0000000000e9';
    let current: Schemas['BackupList'] = { ...list, storages: [{ id: storageId, name: 'Cloudflare R2' }] };
    fakeApi({
      'GET /api/v1/auth/session': session(manager),
      [`GET /api/v1/servers/${serverId}`]: () => json(details()),
      [`GET /api/v1/servers/${serverId}/backups`]: () => json(current),
    });
    const before = connections.length;
    renderAt(`/servers/${serverId}?tab=backups`);
    const live = await openedConnection(before);
    expect(await screen.findByLabelText('Backups to keep')).toHaveValue(null);
    expect(screen.getByLabelText('Copy new backups to')).toHaveValue('');

    current = { ...current, limit: 5, storageId };
    live.emit('ServersChanged', [serverId]);

    await waitFor(() => expect(screen.getByLabelText('Backups to keep')).toHaveValue(5));
    expect(screen.getByLabelText('Copy new backups to')).toHaveValue(storageId);
    // Nothing to save: the fields show what is stored.
    for (const button of screen.getAllByRole('button', { name: 'Save' })) {
      expect(button).toBeDisabled();
    }
  });

  it('shows only what a viewer may do', async () => {
    fakeApi({
      'GET /api/v1/auth/session': session(viewer),
      [`GET /api/v1/servers/${serverId}`]: () => json(details()),
      [`GET /api/v1/servers/${serverId}/backups`]: () => json(list),
    });

    renderAt(`/servers/${serverId}?tab=backups`);

    await screen.findByRole('table', { name: 'Backups' });
    expect(screen.getByRole('link', { name: 'Download Before the update' })).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Create backup' })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /^Restore / })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /^Delete / })).not.toBeInTheDocument();
    expect(screen.queryByLabelText('Backups to keep')).not.toBeInTheDocument();
  });
});

describe('servers during backups', () => {
  const operation = (type: Schemas['OperationType']): Schemas['OperationView'] => ({
    id: '0192f1a0-0000-7000-8000-0000000000c1',
    type,
    status: 'running',
    stage: 'archiving',
    percent: 40,
    errorCode: null,
    errorMessage: null,
    createdAt: '2026-10-03T10:00:00Z',
    completedAt: null,
    cancellable: type === 'backupCreate',
    cancelRequested: false,
  });

  it('can still start and restart during a backup, but not during a restore', () => {
    const backingUp = { ...server, activeOperation: operation('backupCreate') };
    const restoring = { ...server, activeOperation: operation('backupRestore') };

    expect(serverActions(backingUp).start).toBe(true);
    expect(serverActions({ ...backingUp, runtimeState: 'running' }).restart).toBe(true);
    expect(serverActions(backingUp).delete).toBe(false);
    expect(serverActions(restoring).start).toBe(false);
    expect(serverDisplayState(backingUp)).toBe('offline');
    expect(serverDisplayState(restoring)).toBe('restoring');
  });
});
