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
import { serverActions, serverDisplayState } from './serverStatus';

// CodeMirror needs a real layout: the editor is a plain text area with the same contract.
vi.mock('../files/CodeEditor', () => ({
  default: ({ label, initial, onChange }: { label: string; initial: string; onChange: (text: string) => void }) => (
    <textarea aria-label={label} defaultValue={initial} onChange={(e) => onChange(e.target.value)} />
  ),
}));

const operator = {
  ...adminUser,
  permissions: [
    ...adminUser.permissions,
    'node.view',
    'template.view',
    'server.view',
    'server.create',
    'server.start',
    'server.stop',
    'server.restart',
    'server.kill',
    'server.install',
    'server.delete',
  ],
};
const viewer = { ...adminUser, permissions: ['server.view'] };

const installedOffline: Schemas['ServerSummary'] = {
  id: '0192f1a0-0000-7000-8000-0000000000e1',
  shortId: 'k3x7m2qa',
  name: 'Retakes',
  nodeId: '0192f1a0-0000-7000-8000-0000000000a1',
  nodeName: 'Buenos Aires 1',
  nodeConnected: true,
  templateId: '0192f1a0-0000-7000-8000-0000000000f1',
  templateName: 'Pulsar test server',
  templateKey: 'pulsar-test',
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
const running: Schemas['ServerSummary'] = {
  ...installedOffline,
  id: '0192f1a0-0000-7000-8000-0000000000e2',
  name: 'Surf',
  runtimeState: 'running',
  desiredState: 'running',
  lastStateReason: 'ready',
  lastStartedAt: '2026-10-02T12:05:00Z',
};
const crashLoop: Schemas['ServerSummary'] = {
  ...installedOffline,
  id: '0192f1a0-0000-7000-8000-0000000000e3',
  name: 'Zombies',
  runtimeState: 'crashed',
  lastStateReason: 'crashLoop',
  lastExitCode: 3,
  nodeConnected: false,
};
const installOperation: Schemas['OperationView'] = {
  id: '0192f1a0-0000-7000-8000-0000000000b1',
  type: 'serverInstall',
  status: 'running',
  stage: 'installing',
  percent: null,
  errorCode: null,
  errorMessage: null,
  createdAt: '2026-10-02T12:00:00Z',
  completedAt: null,
  cancellable: true,
  cancelRequested: false,
};
const installing: Schemas['ServerSummary'] = {
  ...installedOffline,
  id: '0192f1a0-0000-7000-8000-0000000000e4',
  name: 'Fresh',
  installState: 'installing',
  activeOperation: installOperation,
};

function details(
  server: Schemas['ServerSummary'],
  operations: Schemas['OperationView'][] = [],
): Schemas['ServerDetails'] {
  return {
    server,
    description: null,
    autoStart: false,
    restartOnCrash: true,
    templateKey: 'pulsar-test',
    templateVersion: '1.0.0',
    canUpdate: false,
    ports: [],
    recentOperations: operations,
    limits: { cpuPercent: null, memoryMb: null, databases: 2 },
    hasAddons: false,
    hasMods: false,
  };
}

function renderAt(
  path: string,
  queryClient = new QueryClient({ defaultOptions: { queries: { retry: false, refetchInterval: false } } }),
) {
  const router = createMemoryRouter(routes, { initialEntries: [path] });
  render(<App router={router} queryClient={queryClient} />);
  return router;
}

beforeAll(async () => {
  await initI18n('en-US');
});

afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('server status', () => {
  it.each([
    [installing, 'installing'],
    [{ ...installing, activeOperation: { ...installOperation, type: 'serverDelete' } }, 'deleting'],
    [{ ...installedOffline, installState: 'failed' }, 'installFailed'],
    [{ ...installedOffline, installState: 'notInstalled' }, 'notInstalled'],
    [installedOffline, 'offline'],
    [running, 'online'],
    [crashLoop, 'crashed'],
    [{ ...running, runtimeState: 'stopping' }, 'stopping'],
  ] as const)('shows %#: %s', (server, state) => {
    expect(serverDisplayState(server)).toBe(state);
  });

  it('offers only the actions that make sense in each state', () => {
    expect(serverActions(installedOffline)).toEqual({
      start: true,
      stop: false,
      restart: false,
      kill: false,
      reinstall: true,
      delete: true,
    });
    expect(serverActions(running)).toEqual({
      start: false,
      stop: true,
      restart: true,
      kill: true,
      reinstall: false,
      delete: true,
    });
    expect(serverActions(installing)).toMatchObject({ start: false, reinstall: false, delete: false });
    // Nothing can reach a server whose node is disconnected.
    expect(Object.values(serverActions(crashLoop)).some(Boolean)).toBe(false);
  });
});

describe('servers page', () => {
  it.each([
    ['game', 'Game'],
    ['node', 'Node'],
  ])('ignores a saved %s filter that no longer exists', async (key, label) => {
    fakeApi({
      'GET /api/v1/auth/session': session(viewer),
      'GET /api/v1/servers': () => json([running, installedOffline]),
    });
    renderAt('/servers?' + key + '=0192f1a0-0000-7000-8000-0000000000f2');
    const list = await screen.findByRole('list', { name: 'Servers' });
    expect(within(list).getAllByRole('listitem')).toHaveLength(2);
    expect(screen.getByRole('combobox', { name: label })).toHaveValue('');
  });

  it('filters all versions of the same game together', async () => {
    const old = { ...running, templateId: '0192f1a0-0000-7000-8000-0000000000f2' };
    fakeApi({
      'GET /api/v1/auth/session': session(viewer),
      'GET /api/v1/servers': () => json([old, installedOffline]),
    });
    const router = renderAt(`/servers?game=${old.templateId}`);
    const user = userEvent.setup();
    const list = await screen.findByRole('list', { name: 'Servers' });
    expect(within(list).getAllByRole('listitem')).toHaveLength(2);
    const filter = screen.getByRole('combobox', { name: 'Game' });
    const option = within(filter).getByRole('option', { name: old.templateName });
    expect(filter).toHaveValue(old.templateKey);
    await user.selectOptions(filter, '');
    await user.selectOptions(filter, option);
    expect(new URLSearchParams(router.state.location.search).get('game')).toBe(old.templateKey);
    expect(within(list).getAllByRole('listitem')).toHaveLength(2);
  });

  it('lists servers with their state, the reason and their node', async () => {
    fakeApi({
      'GET /api/v1/auth/session': session(operator),
      'GET /api/v1/servers': () => json([running, crashLoop, installing]),
    });

    renderAt('/servers');

    const list = await screen.findByRole('list', { name: 'Servers' });
    const cards = within(list).getAllByRole('listitem');
    expect(cards[0]).toHaveTextContent('Installing');
    expect(cards[1]).toHaveTextContent('Surf');
    expect(cards[1]).toHaveTextContent('Online');
    expect(cards[2]).toHaveTextContent('Last known: Crashed');
    expect(cards[2]).toHaveTextContent('Node disconnected');
    expect(cards[2]).toHaveTextContent('Crashed too many times in a row');
    expect(screen.getByRole('link', { name: 'Servers' })).toBeInTheDocument();
  });

  it('creates a server on a connected node and opens it', async () => {
    let body: unknown;
    fakeApi({
      'GET /api/v1/auth/session': session(operator),
      'GET /api/v1/servers': () => json([]),
      'GET /api/v1/nodes': () =>
        json([
          {
            id: installedOffline.nodeId,
            name: 'Buenos Aires 1',
            connected: true,
            status: 'active',
            platform: 'windows-x64',
          },
          {
            id: '0192f1a0-0000-7000-8000-0000000000a9',
            name: 'Offline box',
            connected: false,
            status: 'active',
            platform: 'windows-x64',
          },
        ]),
      'GET /api/v1/templates': () =>
        json([
          {
            id: installedOffline.templateId,
            key: 'pulsar-test',
            version: '1.0.0',
            name: 'Pulsar test server',
            description: null,
            isTestGame: true,
            source: 'bundled',
            platforms: ['windows-x64'],
          },
        ]),
      [`GET /api/v1/templates/${installedOffline.templateId}`]: () =>
        json({
          template: {
            id: installedOffline.templateId,
            key: 'pulsar-test',
            version: '1.0.0',
            name: 'Pulsar test server',
            description: null,
            isTestGame: true,
            source: 'bundled',
            platforms: ['windows-x64'],
          },
          minDiskGb: null,
          minMemoryMb: null,
          variables: [],
          ports: [],
          allowExtraArguments: false,
          canUpdate: false,
          capabilities: {
            executable: 'bin/Pulsar.TestGameServer.exe',
            steamAppIds: [],
            configFiles: [],
            consoleMode: 'pty',
          },
        }),
      [`GET /api/v1/nodes/${installedOffline.nodeId}/allocations`]: () => json([]),
      'POST /api/v1/servers': async (request) => {
        body = await request.json();
        return json(details(installing, [installOperation]), 201);
      },
      [`GET /api/v1/servers/${installing.id}`]: () => json(details(installing, [installOperation])),
    });
    const before = connections.length;
    const router = renderAt('/servers');
    const user = userEvent.setup();
    const live = await openedConnection(before);

    await user.click(await screen.findByRole('button', { name: 'Create server' }));
    // Nodes connecting or dropping while the dialog is open update its list.
    await waitFor(() => expect(live.calls('WatchNodes')).toHaveLength(1));
    await user.type(screen.getByLabelText('Name'), 'Fresh');
    const nodes = screen.getByLabelText('Node');
    expect(within(nodes).queryByRole('option', { name: 'Offline box' })).not.toBeInTheDocument();
    await user.selectOptions(nodes, 'Buenos Aires 1');
    await user.selectOptions(await screen.findByLabelText('Game'), 'Pulsar test server');
    // A game that needs nothing to be created goes straight to its ports: its options come once it exists.
    expect(screen.getAllByRole('listitem').map((step) => step.textContent)).toEqual(['1. Game and node', '2. Ports']);
    await user.click(await screen.findByRole('button', { name: 'Next' }));
    expect(await screen.findByText('This game does not listen on any port.')).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Create' }));

    expect(await screen.findByRole('heading', { name: 'Fresh' })).toBeInTheDocument();
    // On its console, which shows the install.
    expect(router.state.location.pathname).toBe(`/servers/${installing.id}`);
    expect(router.state.location.search).toBe('?tab=console');
    expect(body).toEqual({
      name: 'Fresh',
      description: null,
      nodeId: installedOffline.nodeId,
      templateId: installedOffline.templateId,
      variables: {},
      ports: {},
    });
  });

  it('says when the chosen game cannot be loaded, and tries again', async () => {
    let fail = true;
    const game = {
      id: installedOffline.templateId,
      key: 'pulsar-test',
      version: '1.0.0',
      name: 'Pulsar test server',
      description: null,
      isTestGame: true,
      source: 'bundled',
      platforms: ['windows-x64'],
    };
    fakeApi({
      'GET /api/v1/auth/session': session(operator),
      'GET /api/v1/servers': () => json([]),
      'GET /api/v1/nodes': () =>
        json([
          {
            id: installedOffline.nodeId,
            name: 'Buenos Aires 1',
            connected: true,
            status: 'active',
            platform: 'windows-x64',
          },
        ]),
      'GET /api/v1/templates': () => json([game]),
      [`GET /api/v1/templates/${installedOffline.templateId}`]: () =>
        fail
          ? problem(500, 'unexpected')
          : json({
              template: game,
              minDiskGb: null,
              minMemoryMb: null,
              variables: [],
              ports: [],
              allowExtraArguments: false,
              canUpdate: false,
              capabilities: { executable: 'x.exe', steamAppIds: [], configFiles: [], consoleMode: 'pty' },
            }),
    });
    renderAt('/servers');
    const user = userEvent.setup();

    await user.click(await screen.findByRole('button', { name: 'Create server' }));
    await user.type(screen.getByLabelText('Name'), 'Fresh');
    await user.selectOptions(screen.getByLabelText('Node'), 'Buenos Aires 1');
    await user.selectOptions(await screen.findByLabelText('Game'), 'Pulsar test server');

    const dialog = screen.getByRole('dialog');
    expect(await within(dialog).findByRole('alert')).toHaveTextContent('Something went wrong');
    fail = false;
    await user.click(within(dialog).getByRole('button', { name: 'Try again' }));
    await waitFor(() => expect(within(dialog).queryByRole('alert')).not.toBeInTheDocument());
    await user.click(screen.getByRole('button', { name: 'Next' }));
    expect(await screen.findByText('This game does not listen on any port.')).toBeInTheDocument();
  });

  it('does not ask for a port that comes with another one', async () => {
    let body: unknown;
    const template = {
      id: installedOffline.templateId,
      key: 'valheim',
      version: '1.0.0',
      name: 'Valheim',
      description: null,
      isTestGame: false,
      source: 'bundled',
      platforms: ['windows-x64'],
    };
    const allocation = (id: string, port: number) => ({
      id,
      ipAddress: '0.0.0.0',
      port,
      serverId: null,
      serverName: null,
      portName: null,
      notes: null,
    });
    fakeApi({
      'GET /api/v1/auth/session': session(operator),
      'GET /api/v1/servers': () => json([]),
      'GET /api/v1/nodes': () =>
        json([
          {
            id: installedOffline.nodeId,
            name: 'Buenos Aires 1',
            connected: true,
            status: 'active',
            platform: 'windows-x64',
          },
        ]),
      'GET /api/v1/templates': () => json([template]),
      [`GET /api/v1/templates/${installedOffline.templateId}`]: () =>
        json({
          template,
          minDiskGb: null,
          minMemoryMb: null,
          variables: [],
          ports: [
            { name: 'game', label: 'Game', protocols: ['udp'], default: 2456, required: true, description: null },
            {
              name: 'query',
              label: 'Server list query',
              protocols: ['udp'],
              default: 2457,
              required: true,
              description: null,
              follows: 'game',
              offset: 1,
            },
          ],
          allowExtraArguments: false,
          canUpdate: false,
          capabilities: {
            executable: 'valheim_server.exe',
            steamAppIds: [896660],
            configFiles: [],
            consoleMode: 'pty',
          },
        }),
      [`GET /api/v1/nodes/${installedOffline.nodeId}/allocations`]: () =>
        json([
          allocation('0192f1a0-0000-7000-8000-0000000000c1', 2456),
          allocation('0192f1a0-0000-7000-8000-0000000000c2', 2457),
        ]),
      'POST /api/v1/servers': async (request) => {
        body = await request.json();
        return json(details(installing, [installOperation]), 201);
      },
      [`GET /api/v1/servers/${installing.id}`]: () => json(details(installing, [installOperation])),
    });
    renderAt('/servers');
    const user = userEvent.setup();

    await user.click(await screen.findByRole('button', { name: 'Create server' }));
    await user.type(screen.getByLabelText('Name'), 'Viking');
    await user.selectOptions(screen.getByLabelText('Node'), 'Buenos Aires 1');
    await user.selectOptions(await screen.findByLabelText('Game'), 'Valheim');
    await user.click(await screen.findByRole('button', { name: 'Next' }));
    await user.selectOptions(await screen.findByLabelText('Game *'), '0.0.0.0:2456');

    expect(screen.getByText('comes with Game: its port + 1.')).toBeInTheDocument();
    expect(screen.queryByLabelText(/Server list query/)).not.toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Create' }));
    await screen.findByRole('heading', { name: 'Fresh' });
    expect(body).toMatchObject({ name: 'Viking', ports: { game: '0192f1a0-0000-7000-8000-0000000000c1' } });
  });

  it('does not offer to create servers to users who can only view them', async () => {
    fakeApi({
      'GET /api/v1/auth/session': session(viewer),
      'GET /api/v1/servers': () => json([running]),
    });

    renderAt('/servers');

    expect(await screen.findByRole('list', { name: 'Servers' })).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Create server' })).not.toBeInTheDocument();
  });
});

describe('server cards', () => {
  it('restores inventory filters from the URL and keeps sort and search changes there', async () => {
    const another = {
      ...installedOffline,
      id: 'another',
      nodeId: 'other-node',
      nodeName: 'Other node',
      templateId: 'another-game',
      templateKey: 'another-game',
      templateName: 'Another game',
      name: 'All Stars',
      gameUpdateAvailable: true,
      suspension: { at: '2026-11-01T00:00:00Z', reason: null, by: null },
    };
    fakeApi({
      'GET /api/v1/auth/session': session(viewer),
      'GET /api/v1/servers': () => json([running, installedOffline, another]),
    });
    const router = renderAt('/servers?node=other-node&status=update&sort=newest');
    const user = userEvent.setup();
    const list = await screen.findByRole('list', { name: 'Servers' });
    expect(within(list).getAllByRole('listitem')).toHaveLength(1);
    expect(list).toHaveTextContent('All Stars');
    expect(screen.getByRole('combobox', { name: 'Node' })).toHaveValue('other-node');
    await user.selectOptions(screen.getByRole('combobox', { name: 'Node' }), '');
    await user.selectOptions(screen.getByRole('combobox', { name: 'Status' }), '');
    await user.selectOptions(screen.getByRole('combobox', { name: 'Sort servers' }), 'nameDesc');
    expect(within(list).getAllByRole('listitem')[0]).toHaveTextContent('Surf');
    await user.selectOptions(screen.getByRole('combobox', { name: 'Game' }), 'another-game');
    expect(within(list).getAllByRole('listitem')).toHaveLength(1);
    expect(router.state.location.search).toContain('game=another-game');
    expect(router.state.location.search).toContain('sort=nameDesc');
    await user.selectOptions(screen.getByRole('combobox', { name: 'Game' }), '');
    expect(within(list).getAllByRole('listitem')).toHaveLength(3);
    const search = screen.getByRole('searchbox', { name: 'Search servers' });
    await user.type(search, 'all');
    expect(search).toHaveValue('all');
    expect(new URLSearchParams(router.state.location.search).get('q')).toBe('all');
    expect(within(list).getAllByRole('listitem')).toHaveLength(1);
    expect(list).toHaveTextContent('All Stars');
    await user.clear(search);
    await user.type(search, 'missing');
    expect(screen.getByText('No server matches.')).toBeInTheDocument();
    expect(router.state.location.search).toContain('q=missing');
  });

  it('filters the cards by name and by whether the server runs', async () => {
    fakeApi({
      'GET /api/v1/auth/session': session(operator),
      'GET /api/v1/servers': () => json([running, installedOffline]),
    });
    renderAt('/servers');
    const user = userEvent.setup();

    const list = await screen.findByRole('list', { name: 'Servers' });
    expect(within(list).getAllByRole('listitem')).toHaveLength(2);
    await user.type(screen.getByRole('searchbox', { name: 'Search servers' }), 'ret');
    expect(within(list).getAllByRole('listitem')).toHaveLength(1);
    expect(list).toHaveTextContent('Retakes');

    await user.clear(screen.getByRole('searchbox', { name: 'Search servers' }));
    const runningOnly = screen.getByRole('button', { name: 'Running 1' });
    await user.click(runningOnly);
    expect(runningOnly).toHaveAttribute('aria-pressed', 'true');
    expect(within(list).getAllByRole('listitem')).toHaveLength(1);
    expect(list).toHaveTextContent('Surf');

    await user.type(screen.getByRole('searchbox', { name: 'Search servers' }), 'nothing like it');
    expect(screen.getByText('No server matches.')).toBeInTheDocument();
  });

  it('lists the servers without pictures when the panel shows no game artwork', async () => {
    const start = vi.fn(() => json({ status: 'accepted', errorCode: null }));
    fakeApi({
      'GET /api/v1/auth/session': session(operator),
      'GET /api/v1/appearance': () => json({ steamArtwork: false }),
      'GET /api/v1/servers': () => json([{ ...installedOffline, templateKey: 'valheim' }, running]),
      [`POST /api/v1/servers/${installedOffline.id}/start`]: start,
    });
    renderAt('/servers');
    const user = userEvent.setup();

    const rows = within(await screen.findByRole('list', { name: 'Servers' })).getAllByRole('listitem');
    expect(rows).toHaveLength(2);
    const row = rows[0] as HTMLElement;
    // The card's contents, without its picture or a drawn tile in its place.
    expect(within(row).getByRole('link', { name: 'Retakes' })).toHaveAttribute(
      'href',
      `/servers/${installedOffline.id}`,
    );
    expect(row.querySelector('img')).toBeNull();
    expect(row.querySelector('.bg-linear-to-br')).toBeNull();
    await user.click(within(row).getByRole('button', { name: 'Start Retakes' }));
    expect(start).toHaveBeenCalledOnce();
  });

  it('starts a server from its card, shows its game and copies where players connect', async () => {
    const start = vi.fn(() => json({ status: 'accepted', errorCode: null }));
    const valheim = {
      ...installedOffline,
      templateKey: 'valheim',
      gameAddress: { ipAddress: '192.168.1.50', port: 2456 },
      gameUpdateAvailable: false,
    };
    const everywhere = { ...running, gameAddress: { ipAddress: '0.0.0.0', port: 28015 } };
    fakeApi({
      'GET /api/v1/auth/session': session(operator),
      'GET /api/v1/servers': () => json([valheim, everywhere]),
      [`POST /api/v1/servers/${valheim.id}/start`]: start,
    });
    renderAt('/servers');
    const user = userEvent.setup();

    const cards = within(await screen.findByRole('list', { name: 'Servers' })).getAllByRole('listitem');
    const card = cards[0] as HTMLElement;
    const other = cards[1] as HTMLElement;
    // Only what applies now, as icons named by their action.
    expect(within(card).queryByRole('button', { name: 'Stop Retakes' })).not.toBeInTheDocument();
    await user.click(within(card).getByRole('button', { name: 'Start Retakes' }));
    expect(start).toHaveBeenCalledOnce();

    // Steam's artwork for the game, asked for without a referrer.
    await vi.waitFor(() => expect(card.querySelector('img')).not.toBeNull());
    const art = card.querySelector('img');
    expect(art).toHaveAttribute(
      'src',
      'https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/892970/header.jpg',
    );
    expect(art).toHaveAttribute('referrerpolicy', 'no-referrer');

    await user.click(within(card).getByRole('button', { name: 'Copy the address 192.168.1.50:2456' }));
    expect(await navigator.clipboard.readText()).toBe('192.168.1.50:2456');
    // Listening on every address: the port alone.
    await user.click(within(other).getByRole('button', { name: 'Copy the address Port 28015' }));
    expect(await navigator.clipboard.readText()).toBe('28015');
    // A browser that refuses the clipboard (plain HTTP, no permission) says so.
    vi.spyOn(navigator.clipboard, 'writeText').mockRejectedValue(new Error('denied'));
    await user.click(within(card).getByRole('button', { name: 'Copy the address 192.168.1.50:2456' }));
    expect(await within(card).findByRole('status')).toHaveTextContent('The browser did not allow copying.');
  });
});

describe('server card buttons', () => {
  it('offers restart and stop on a running card, never kill, and says why a running server is odd', async () => {
    const odd = { ...running, lastStateReason: 'readinessTimedOut' as const };
    fakeApi({
      'GET /api/v1/auth/session': session(operator),
      'GET /api/v1/servers': () => json([odd]),
    });
    renderAt('/servers');

    const card = within(await screen.findByRole('list', { name: 'Servers' })).getByRole('listitem');
    const actions = within(card).getByRole('group', { name: 'Actions for Surf' });
    expect(
      within(actions)
        .getAllByRole('button')
        .map((button) => button.getAttribute('aria-label')),
    ).toEqual(['Restart Surf', 'Stop Surf']);
    expect(card).toHaveTextContent('Running, but it never reported it was ready.');
  });

  it('shows no buttons to a user who may only view the server', async () => {
    fakeApi({
      'GET /api/v1/auth/session': session(viewer),
      'GET /api/v1/servers': () => json([running, installedOffline]),
    });
    renderAt('/servers');

    const list = await screen.findByRole('list', { name: 'Servers' });
    expect(within(list).queryAllByRole('button', { name: /Start|Stop|Restart|Kill/ })).toHaveLength(0);
    expect(within(list).queryByRole('group')).not.toBeInTheDocument();
  });

  it('shows where players connect at the top of the server page', async () => {
    const addressed = { ...installedOffline, gameAddress: { ipAddress: '192.168.1.50', port: 2456 } };
    fakeApi({
      'GET /api/v1/auth/session': session(operator),
      [`GET /api/v1/servers/${addressed.id}`]: () => json(details(addressed)),
    });
    renderAt(`/servers/${addressed.id}`);

    const title = await screen.findByRole('heading', { level: 1, name: 'Retakes' });
    const hero = title.closest('header') as HTMLElement;
    expect(within(hero).getByRole('button', { name: 'Copy the address 192.168.1.50:2456' })).toBeInTheDocument();
  });
});

describe('actions on several servers', () => {
  const arena = { ...installedOffline, id: '0192f1a0-0000-7000-8000-0000000000e4', name: 'Arena' };

  it('asks each server it applies to, and says why the others were skipped', async () => {
    const api = fakeApi({
      'GET /api/v1/auth/session': session(operator),
      'GET /api/v1/servers': () => json([installedOffline, running, crashLoop]),
      [`POST /api/v1/servers/${installedOffline.id}/start`]: () => json({ status: 'accepted' }),
    });
    renderAt('/servers');
    const user = userEvent.setup();

    await user.click(await screen.findByRole('button', { name: 'Select' }));
    await user.click(screen.getByRole('button', { name: 'Select shown (3)' }));
    const bar = screen.getByRole('region', { name: 'Actions on the selected servers' });
    expect(bar).toHaveTextContent('Selected: 3');
    // Retakes is stopped; Surf runs; Zombies' node is offline.
    expect(within(bar).getByRole('button', { name: 'Stop (1)' })).toBeEnabled();
    await user.click(within(bar).getByRole('button', { name: 'Start (1)' }));

    const results = await screen.findByRole('dialog', { name: 'Starting servers' });
    const rows = within(results).getAllByRole('listitem');
    expect(rows.map((row) => row.textContent)).toEqual([
      'RetakesAsked',
      'SurfIt is not stopped, or is busy.Skipped',
      'ZombiesIts node is offline.Skipped',
    ]);
    const posts = api.mock.calls.map(([request]) => request as Request).filter((request) => request.method === 'POST');
    expect(posts.map((request) => new URL(request.url).pathname)).toEqual([
      `/api/v1/servers/${installedOffline.id}/start`,
    ]);
  });

  it("goes by each server's own permissions, and says what the panel refused", async () => {
    // A role on Retakes only: Arena is listed (seen through another role) but not this user's to start.
    const friend = {
      ...adminUser,
      permissions: [],
      serverPermissions: [
        { id: installedOffline.id, permissions: ['server.view', 'server.start'] },
        { id: arena.id, permissions: ['server.view'] },
      ],
    };
    fakeApi({
      'GET /api/v1/auth/session': session(friend),
      'GET /api/v1/servers': () => json([installedOffline, arena]),
      [`POST /api/v1/servers/${installedOffline.id}/start`]: () =>
        json({ status: 'rejected', errorCode: 'server.must_be_installed' }),
    });
    renderAt('/servers');
    const user = userEvent.setup();

    await user.click(await screen.findByRole('button', { name: 'Select' }));
    await user.click(screen.getByRole('checkbox', { name: 'Select Retakes' }));
    await user.click(screen.getByRole('checkbox', { name: 'Select Arena' }));
    const bar = screen.getByRole('region', { name: 'Actions on the selected servers' });
    expect(within(bar).getByRole('button', { name: 'Stop (0)' })).toBeDisabled();
    await user.click(within(bar).getByRole('button', { name: 'Start (1)' }));

    const results = await screen.findByRole('dialog', { name: 'Starting servers' });
    const [other, retakes] = within(results).getAllByRole('listitem');
    expect(retakes).toHaveTextContent('Failed');
    expect(other).toHaveTextContent('You do not have the permission on this server.');
  });

  it('acts only on the picked servers the list shows, and says which failed', async () => {
    const api = fakeApi({
      'GET /api/v1/auth/session': session(operator),
      'GET /api/v1/servers': () => json([running, { ...running, id: arena.id, name: 'Arena' }]),
      [`POST /api/v1/servers/${running.id}/stop`]: () =>
        problem(503, 'node.not_connected', 'The node is not connected.'),
    });
    vi.spyOn(window, 'confirm').mockReturnValue(true);
    renderAt('/servers');
    const user = userEvent.setup();

    await user.click(await screen.findByRole('button', { name: 'Select' }));
    await user.click(screen.getByRole('button', { name: 'Select shown (2)' }));
    // Arena is picked, then hidden by the search: it is not stopped unseen.
    await user.type(screen.getByRole('searchbox', { name: 'Search servers' }), 'Surf');
    const bar = screen.getByRole('region', { name: 'Actions on the selected servers' });
    expect(bar).toHaveTextContent('Selected: 1');
    await user.click(within(bar).getByRole('button', { name: 'Stop (1)' }));

    const results = await screen.findByRole('dialog', { name: 'Stopping servers' });
    expect(
      within(results)
        .getAllByRole('listitem')
        .map((row) => row.textContent),
    ).toEqual(["SurfThe node's agent is not connected.Failed"]);
    const posts = api.mock.calls.map(([request]) => request as Request).filter((request) => request.method === 'POST');
    expect(posts.map((request) => new URL(request.url).pathname)).toEqual([`/api/v1/servers/${running.id}/stop`]);
  });

  it('says when a node refused the backup or the update it was asked for', async () => {
    const backingUp = { ...installedOffline, id: arena.id, name: 'Arena' };
    fakeApi({
      'GET /api/v1/auth/session': session(operator),
      'GET /api/v1/servers': () => json([installedOffline, backingUp]),
      [`POST /api/v1/servers/${installedOffline.id}/update`]: () =>
        json(
          details(installedOffline, [
            { ...installOperation, type: 'serverUpdate', status: 'failed', errorCode: null, errorMessage: 'Disk full' },
          ]),
        ),
      [`POST /api/v1/servers/${backingUp.id}/update`]: () => json(details(backingUp)),
    });
    vi.spyOn(window, 'confirm').mockReturnValue(true);
    renderAt('/servers');
    const user = userEvent.setup();

    await user.click(await screen.findByRole('button', { name: 'Select' }));
    await user.click(screen.getByRole('button', { name: 'Select shown (2)' }));
    await user.click(screen.getByRole('button', { name: 'Update game (2)' }));

    const results = await screen.findByRole('dialog', { name: 'Updating servers' });
    expect(
      within(results)
        .getAllByRole('listitem')
        .map((row) => row.textContent),
    ).toEqual(['ArenaAsked', 'RetakesDisk fullFailed']);
  });

  it('keeps showing the outcomes of a run whose servers left the filter', async () => {
    let started = false;
    fakeApi({
      'GET /api/v1/auth/session': session(operator),
      // Once started, the server is no longer a stopped one: the Stopped filter hides it.
      'GET /api/v1/servers': () => json([started ? running : { ...running, runtimeState: 'offline' }]),
      [`POST /api/v1/servers/${running.id}/start`]: () => {
        started = true;
        return json({ status: 'accepted' });
      },
    });
    renderAt('/servers');
    const user = userEvent.setup();

    await user.click(await screen.findByRole('button', { name: /^Stopped/ }));
    await user.click(screen.getByRole('button', { name: 'Select' }));
    await user.click(screen.getByRole('checkbox', { name: 'Select Surf' }));
    await user.click(screen.getByRole('button', { name: 'Start (1)' }));

    const results = await screen.findByRole('dialog', { name: 'Starting servers' });
    await waitFor(() => expect(screen.queryByRole('checkbox', { name: 'Select Surf' })).not.toBeInTheDocument());
    expect(results).toBeInTheDocument();
    expect(within(results).getByRole('listitem')).toHaveTextContent('SurfAsked');
  });

  it('asks before stopping them, and stops none when told not to', async () => {
    const api = fakeApi({
      'GET /api/v1/auth/session': session(operator),
      'GET /api/v1/servers': () => json([running]),
    });
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(false);
    renderAt('/servers');
    const user = userEvent.setup();

    await user.click(await screen.findByRole('button', { name: 'Select' }));
    await user.click(screen.getByRole('checkbox', { name: 'Select Surf' }));
    await user.click(screen.getByRole('button', { name: 'Stop (1)' }));

    expect(confirm).toHaveBeenCalledWith('Stop this server? Its players are disconnected.');
    expect(api.mock.calls.map(([request]) => (request as Request).method)).not.toContain('POST');
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
  });

  it('is not offered to a user who may only view servers', async () => {
    fakeApi({
      'GET /api/v1/auth/session': session(viewer),
      'GET /api/v1/servers': () => json([running, installedOffline]),
    });
    renderAt('/servers');

    await screen.findByRole('list', { name: 'Servers' });
    expect(screen.queryByRole('button', { name: 'Select' })).not.toBeInTheDocument();
    expect(screen.queryByRole('checkbox')).not.toBeInTheDocument();
  });
});

describe('server page', () => {
  it('clears a game and its confirmation after a refresh removes it from the server options', async () => {
    const win = {
      id: '0192f1a0-0000-7000-8000-0000000000f1',
      key: 'empyrion',
      name: 'Empyrion',
      version: '1.0.0',
      platforms: ['windows-x64'],
      source: 'bundled',
      isTestGame: false,
    };
    const linux = {
      ...win,
      id: '0192f1a0-0000-7000-8000-0000000000f2',
      key: 'openttd',
      name: 'OpenTTD',
      platforms: ['linux-x64'],
    };
    const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    let available = [{ ...win, variables: [] }];
    const posted = vi.fn(() => problem(409, 'server.platform_unsupported'));
    fakeApi({
      'GET /api/v1/auth/session': session(operator),
      [`GET /api/v1/servers/${installedOffline.id}`]: () => json(details(installedOffline)),
      [`GET /api/v1/servers/${installedOffline.id}/game-options`]: () => json(available),
      [`POST /api/v1/servers/${installedOffline.id}/game`]: posted,
    });
    renderAt(`/servers/${installedOffline.id}`, queryClient);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Change game' }));
    const dialog = within(screen.getByRole('dialog', { name: 'Change game' }));
    await user.selectOptions(
      await dialog.findByLabelText('Game'),
      await dialog.findByRole('option', { name: 'Empyrion' }),
    );
    const confirm = dialog.getByLabelText(/I understand that the server's files are deleted/);
    await user.click(confirm);
    available = [{ ...linux, variables: [] }];
    await queryClient.invalidateQueries({ queryKey: ['servers', installedOffline.id, 'game-options'] });
    await waitFor(() => expect(dialog.queryByRole('option', { name: 'Empyrion' })).not.toBeInTheDocument());
    expect(dialog.getByLabelText('Game')).toHaveValue('');
    expect(confirm).not.toBeChecked();
    await user.click(dialog.getByLabelText(/I understand that the server's files are deleted/));
    await user.click(dialog.getByRole('button', { name: 'Delete its files and change game' }));
    expect(posted).not.toHaveBeenCalled();
  });

  it('renames the panel label of a running server without a power action', async () => {
    let server = { ...running };
    let body: unknown;
    const restart = vi.fn();
    fakeApi({
      'GET /api/v1/auth/session': session({
        ...operator,
        permissions: [...operator.permissions, 'server.settings.edit'],
      }),
      [`GET /api/v1/servers/${running.id}`]: () => json(details(server)),
      [`PUT /api/v1/servers/${running.id}/name`]: async (request) => {
        body = await request.json();
        server = { ...server, name: (body as { name: string }).name };
        return json(details(server));
      },
      [`POST /api/v1/servers/${running.id}/restart`]: restart,
    });
    renderAt(`/servers/${running.id}`);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Rename server' }));
    const dialog = screen.getByRole('dialog', { name: 'Rename server' });
    expect(within(dialog).getByLabelText('Name')).toHaveValue(running.name);
    await user.clear(within(dialog).getByLabelText('Name'));
    await user.type(within(dialog).getByLabelText('Name'), '  New panel label  ');
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));

    expect(await screen.findByRole('heading', { level: 1, name: 'New panel label' })).toBeInTheDocument();
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    expect(body).toEqual({ name: 'New panel label' });
    expect(restart).not.toHaveBeenCalled();
  });

  it('keeps an invalid rename out of the API and lets the user cancel it', async () => {
    const rename = vi.fn();
    fakeApi({
      'GET /api/v1/auth/session': session({
        ...operator,
        permissions: [...operator.permissions, 'server.settings.edit'],
      }),
      [`GET /api/v1/servers/${running.id}`]: () => json(details(running)),
      [`PUT /api/v1/servers/${running.id}/name`]: rename,
    });
    renderAt(`/servers/${running.id}`);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Rename server' }));
    const dialog = screen.getByRole('dialog');
    await user.clear(within(dialog).getByLabelText('Name'));
    await user.type(within(dialog).getByLabelText('Name'), '   ');
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));
    expect(within(dialog).getByLabelText('Name')).toHaveAttribute('aria-invalid', 'true');
    await user.click(within(dialog).getByRole('button', { name: 'Cancel' }));
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(rename).not.toHaveBeenCalled();
  });

  it('preserves the entered name when the API refuses a rename', async () => {
    fakeApi({
      'GET /api/v1/auth/session': session({
        ...operator,
        permissions: [...operator.permissions, 'server.settings.edit'],
      }),
      [`GET /api/v1/servers/${running.id}`]: () => json(details(running)),
      [`PUT /api/v1/servers/${running.id}/name`]: () => problem(400, 'server.name_invalid'),
    });
    renderAt(`/servers/${running.id}`);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Rename server' }));
    const dialog = screen.getByRole('dialog');
    await user.clear(within(dialog).getByLabelText('Name'));
    await user.type(within(dialog).getByLabelText('Name'), 'Fix this name');
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));
    expect(await within(dialog).findByRole('alert')).toBeInTheDocument();
    expect(within(dialog).getByLabelText('Name')).toHaveValue('Fix this name');
  });

  it('has no rename action for a server viewer', async () => {
    fakeApi({
      'GET /api/v1/auth/session': session(viewer),
      [`GET /api/v1/servers/${running.id}`]: () => json(details(running)),
    });
    renderAt(`/servers/${running.id}`);
    await screen.findByRole('heading', { level: 1, name: running.name });
    expect(screen.queryByRole('button', { name: 'Rename server' })).not.toBeInTheDocument();
  });

  it('changes the game only once the user says the files go, with what the new game needs', async () => {
    let body: unknown;
    const scpsl = {
      id: '0192f1a0-0000-7000-8000-0000000000f9',
      key: 'scpsl',
      version: '1.4.1',
      name: 'SCP: Secret Laboratory',
      description: null,
      isTestGame: false,
      source: 'bundled',
      platforms: ['windows-x64'],
    };
    fakeApi({
      'GET /api/v1/auth/session': session(operator),
      [`GET /api/v1/servers/${installedOffline.id}`]: () => json(details(installedOffline)),
      [`GET /api/v1/servers/${installedOffline.id}/game-options`]: () =>
        json([
          {
            ...scpsl,
            minDiskGb: null,
            minMemoryMb: null,
            variables: [
              {
                key: 'eula',
                label: 'EULA',
                type: 'enum',
                required: true,
                default: null,
                secret: false,
                options: [{ value: 'accepted', label: 'I accept it' }],
              },
              {
                key: 'allowPvp',
                label: 'PvP',
                type: 'boolean',
                required: true,
                default: null,
                secret: false,
                options: [],
              },
              {
                key: 'serverName',
                label: 'Server name',
                type: 'string',
                required: false,
                default: 'x',
                secret: false,
                options: [],
              },
            ],
            ports: [],
            allowExtraArguments: false,
            canUpdate: true,
            capabilities: { executable: 'LocalAdmin.exe', steamAppIds: [996560], configFiles: [], consoleMode: 'pty' },
          },
        ]),
      [`POST /api/v1/servers/${installedOffline.id}/game`]: async (request) => {
        body = await request.json();
        return json(details(installedOffline));
      },
    });
    renderAt(`/servers/${installedOffline.id}`);
    const user = userEvent.setup();

    await user.click(await screen.findByRole('button', { name: 'Change game' }));
    const dialog = screen.getByRole('dialog', { name: 'Change game' });
    expect(within(dialog).getByText(/All its files are deleted, with no backup/)).toBeInTheDocument();
    await user.selectOptions(await within(dialog).findByLabelText('Game'), 'SCP: Secret Laboratory');
    // Only what the new game cannot do without.
    await user.selectOptions(await within(dialog).findByLabelText(/EULA/), 'accepted');
    expect(within(dialog).queryByLabelText(/Server name/)).not.toBeInTheDocument();

    await user.click(within(dialog).getByRole('button', { name: 'Delete its files and change game' }));
    expect(within(dialog).getByText('Confirm that you understand the files are deleted.')).toBeInTheDocument();
    expect(body).toBeUndefined();

    await user.click(within(dialog).getByLabelText(/I understand that the server's files are deleted/));
    await user.click(within(dialog).getByRole('button', { name: 'Delete its files and change game' }));
    await waitFor(() =>
      expect(body).toEqual({ templateId: scpsl.id, variables: { eula: 'accepted', allowPvp: 'false' } }),
    );
  });

  it('lets an owner choose a compatible version without the global template or node lists', async () => {
    const owner = {
      ...viewer,
      permissions: [],
      serverPermissions: [{ id: installedOffline.id, permissions: ['server.view', 'server.install', 'server.delete'] }],
    };
    const globalList = vi.fn(() => problem(403, 'access.denied'));
    const posted = vi.fn(() => json(details(installedOffline)));
    fakeApi({
      'GET /api/v1/auth/session': session(owner),
      [`GET /api/v1/servers/${installedOffline.id}`]: () => json(details(installedOffline)),
      'GET /api/v1/nodes': globalList,
      'GET /api/v1/templates': globalList,
      [`GET /api/v1/servers/${installedOffline.id}/game-options`]: () =>
        json([{ id: 'older', key: 'mygame', name: 'My game', version: '1.5.0', variables: [] }]),
      [`POST /api/v1/servers/${installedOffline.id}/game`]: posted,
    });
    renderAt(`/servers/${installedOffline.id}`);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Change game' }));
    const dialog = within(await screen.findByRole('dialog', { name: 'Change game' }));
    await user.selectOptions(dialog.getByLabelText('Game'), await dialog.findByRole('option', { name: 'My game' }));
    await user.click(dialog.getByLabelText(/I understand that the server's files are deleted/));
    await user.click(dialog.getByRole('button', { name: 'Delete its files and change game' }));
    await waitFor(() => expect(posted).toHaveBeenCalledTimes(1));
    expect(globalList).not.toHaveBeenCalled();
  });

  it('blocks unverified games while loading and after a failed lookup', async () => {
    let resolve!: (r: Response) => void;
    const pending = new Promise<Response>((done) => {
      resolve = done;
    });
    const posted = vi.fn(() => json(details(installedOffline)));
    fakeApi({
      'GET /api/v1/auth/session': session(operator),
      [`GET /api/v1/servers/${installedOffline.id}`]: () => json(details(installedOffline)),
      [`GET /api/v1/servers/${installedOffline.id}/game-options`]: () => pending,
      [`POST /api/v1/servers/${installedOffline.id}/game`]: posted,
    });
    renderAt(`/servers/${installedOffline.id}`);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Change game' }));
    const dialog = within(screen.getByRole('dialog', { name: 'Change game' }));
    const submit = dialog.getByRole('button', { name: 'Delete its files and change game' });
    expect(submit).toBeDisabled();
    resolve(problem(403, 'access.denied'));
    await dialog.findByRole('button', { name: /retry|try again/i });
    expect(dialog.getByLabelText('Game')).toBeDisabled();
    expect(submit).toBeDisabled();
    expect(posted).not.toHaveBeenCalled();
  });

  it('clones the server onto a node the user may create servers on, and says how the copy goes', async () => {
    let body: unknown;
    const clone = {
      ...installedOffline,
      id: '0192f1a0-0000-7000-8000-0000000000e9',
      name: 'Retakes (copy)',
      installState: 'installing' as const,
    };
    fakeApi({
      'GET /api/v1/auth/session': session({
        ...operator,
        permissions: [...operator.permissions, 'server.backups.create', 'server.files.view'],
      }),
      [`GET /api/v1/servers/${installedOffline.id}`]: () => json(details(installedOffline)),
      'GET /api/v1/nodes': () =>
        json([
          {
            id: installedOffline.nodeId,
            name: 'Buenos Aires 1',
            connected: true,
            status: 'active',
            platform: 'windows-x64',
          },
          {
            id: '0192f1a0-0000-7000-8000-0000000000a2',
            name: 'Córdoba 1',
            connected: true,
            status: 'active',
            platform: 'windows-x64',
          },
        ]),
      [`POST /api/v1/servers/${installedOffline.id}/clone`]: async (request) => {
        body = await request.json();
        return json(details(clone));
      },
      [`GET /api/v1/servers/${clone.id}`]: () =>
        json({
          ...details(clone),
          copy: {
            sourceId: installedOffline.id,
            sourceName: 'Retakes',
            status: 'failed',
            errorCode: 'server.not_installed',
            message: 'x',
          },
        }),
    });
    renderAt(`/servers/${installedOffline.id}`);
    const user = userEvent.setup();

    await user.click(await screen.findByRole('button', { name: 'Clone' }));
    const dialog = screen.getByRole('dialog', { name: 'Clone' });
    expect(within(dialog).getByLabelText('Name')).toHaveValue('Retakes (copy)');
    await user.selectOptions(await within(dialog).findByLabelText('Node'), 'Córdoba 1');
    await user.click(within(dialog).getByRole('button', { name: 'Clone' }));

    await waitFor(() =>
      expect(body).toEqual({ nodeId: '0192f1a0-0000-7000-8000-0000000000a2', name: 'Retakes (copy)' }),
    );
    // The clone's page says the copy failed, and why.
    expect(await screen.findByText(/The files of Retakes could not be copied into this server/)).toBeInTheDocument();
  });

  it('moves the server to another node and says it is moving', async () => {
    let body: unknown;
    let moving = false;
    const mover = {
      ...operator,
      permissions: [...operator.permissions, 'server.backups.create', 'server.files.view'],
    };
    fakeApi({
      'GET /api/v1/auth/session': session(mover),
      [`GET /api/v1/servers/${installedOffline.id}`]: () =>
        json({
          ...details(installedOffline),
          copy: moving
            ? {
                sourceId: null,
                sourceName: null,
                status: 'running',
                errorCode: null,
                message: null,
                transfer: true,
                targetNodeName: 'Córdoba 1',
              }
            : null,
        }),
      'GET /api/v1/nodes': () =>
        json([
          {
            id: installedOffline.nodeId,
            name: 'Buenos Aires 1',
            connected: true,
            status: 'active',
            platform: 'windows-x64',
          },
          {
            id: '0192f1a0-0000-7000-8000-0000000000a2',
            name: 'Córdoba 1',
            connected: true,
            status: 'active',
            platform: 'windows-x64',
          },
        ]),
      [`POST /api/v1/servers/${installedOffline.id}/transfer`]: async (request) => {
        body = await request.json();
        moving = true;
        return json(details(installedOffline));
      },
    });
    renderAt(`/servers/${installedOffline.id}`);
    const user = userEvent.setup();

    await user.click(await screen.findByRole('button', { name: 'Transfer' }));
    const dialog = screen.getByRole('dialog', { name: 'Transfer' });
    // Only the other nodes.
    const node = await within(dialog).findByLabelText('Node');
    expect(within(node).queryByRole('option', { name: 'Buenos Aires 1' })).not.toBeInTheDocument();
    await user.selectOptions(node, 'Córdoba 1');
    await user.click(within(dialog).getByRole('button', { name: 'Transfer' }));

    await waitFor(() => expect(body).toEqual({ nodeId: '0192f1a0-0000-7000-8000-0000000000a2' }));
    expect(await screen.findByText(/Moving this server to Córdoba 1/)).toBeInTheDocument();
  });

  it('starts a stopped server', async () => {
    const start = vi.fn(() => json({ status: 'accepted', errorCode: null }));
    fakeApi({
      'GET /api/v1/auth/session': session(operator),
      [`GET /api/v1/servers/${installedOffline.id}`]: () => json(details(installedOffline)),
      [`POST /api/v1/servers/${installedOffline.id}/start`]: start,
    });
    renderAt(`/servers/${installedOffline.id}`);
    const user = userEvent.setup();

    const actions = await screen.findByRole('region', { name: 'Server actions' });
    expect(within(actions).getByRole('button', { name: 'Stop' })).toBeDisabled();
    await user.click(within(actions).getByRole('button', { name: 'Start' }));

    expect(start).toHaveBeenCalledOnce();
  });

  it('moves between its sections with the arrow keys, as tabs do', async () => {
    fakeApi({
      'GET /api/v1/auth/session': session(operator),
      [`GET /api/v1/servers/${installedOffline.id}`]: () => json(details(installedOffline)),
    });
    renderAt(`/servers/${installedOffline.id}`);
    const user = userEvent.setup();

    const tabs = await screen.findByRole('tablist', { name: 'Server sections' });
    const overview = within(tabs).getByRole('tab', { name: 'Overview' });
    const second = within(tabs).getByRole('tab', { name: 'Settings' });
    // Only the open section is in the Tab order; the arrows move between them.
    expect(overview).toHaveAttribute('tabindex', '0');
    expect(second).toHaveAttribute('tabindex', '-1');
    overview.focus();

    await user.keyboard('{ArrowRight}');
    expect(second).toHaveFocus();
    expect(second).toHaveAttribute('aria-selected', 'true');
    expect(screen.getByRole('tabpanel')).toHaveAttribute('aria-labelledby', second.id);

    await user.keyboard('{End}');
    expect(within(tabs).getAllByRole('tab').at(-1)).toHaveFocus();
    await user.keyboard('{ArrowRight}');
    expect(overview).toHaveFocus();
    expect(overview).toHaveAttribute('aria-selected', 'true');
  });

  it('moves on from the focused tab, even when the open section did not change (a blocked leave)', async () => {
    const editor = { ...adminUser, permissions: ['server.view', 'server.files.view', 'server.files.edit'] };
    fakeApi({
      'GET /api/v1/auth/session': session(editor),
      [`GET /api/v1/servers/${installedOffline.id}`]: () => json(details(installedOffline)),
      [`GET /api/v1/servers/${installedOffline.id}/files/content`]: () =>
        new Response('sv_cheats 0', { headers: { ETag: '"v1"' } }),
    });
    // Unsaved changes in the editor: leaving asks first, and the user stays.
    const stay = vi.spyOn(window, 'confirm').mockReturnValue(false);
    renderAt(`/servers/${installedOffline.id}?tab=files&file=server.cfg`);
    const user = userEvent.setup();

    await user.type(await screen.findByLabelText('Contents of server.cfg'), ' // edited');
    const tabs = screen.getByRole('tablist', { name: 'Server sections' });
    const [files, settings, network] = ['Files', 'Settings', 'Network'].map((name) =>
      within(tabs).getByRole('tab', { name }),
    );
    files?.focus();

    await user.keyboard('{ArrowRight}');
    await waitFor(() => expect(stay).toHaveBeenCalledTimes(1));
    // Refused: Files is still the open section, but focus moved on to the next tab...
    expect(settings).toHaveFocus();
    expect(files).toHaveAttribute('aria-selected', 'true');

    // ...and the next arrow goes on from there, not back to the one after the open section.
    await user.keyboard('{ArrowRight}');
    await waitFor(() => expect(stay).toHaveBeenCalledTimes(2));
    expect(network).toHaveFocus();
    expect(files).toHaveAttribute('aria-selected', 'true');
    expect(screen.getByLabelText('Contents of server.cfg')).toHaveValue('sv_cheats 0 // edited');
  });

  it('leaves arrow keys with a modifier to the browser (Alt+Left goes back)', async () => {
    fakeApi({
      'GET /api/v1/auth/session': session(operator),
      [`GET /api/v1/servers/${installedOffline.id}`]: () => json(details(installedOffline)),
    });
    renderAt(`/servers/${installedOffline.id}`);
    const user = userEvent.setup();

    const tabs = await screen.findByRole('tablist', { name: 'Server sections' });
    const overview = within(tabs).getByRole('tab', { name: 'Overview' });
    overview.focus();

    await user.keyboard('{Alt>}{ArrowRight}{/Alt}');
    await user.keyboard('{Control>}{End}{/Control}');
    expect(overview).toHaveFocus();
    expect(overview).toHaveAttribute('aria-selected', 'true');
  });

  it('shows what a role on this server allows, and only that', async () => {
    // No global permission: a role on this one server.
    const friend = {
      ...adminUser,
      permissions: [],
      serverPermissions: [
        { id: installedOffline.id, permissions: ['server.view', 'server.start', 'server.console.view'] },
      ],
    };
    fakeApi({
      'GET /api/v1/auth/session': session(friend),
      [`GET /api/v1/servers/${installedOffline.id}`]: () => json(details(installedOffline)),
    });
    renderAt(`/servers/${installedOffline.id}`);

    const actions = await screen.findByRole('region', { name: 'Server actions' });
    expect(within(actions).getByRole('button', { name: 'Start' })).toBeEnabled();
    expect(within(actions).queryByRole('button', { name: 'Kill' })).not.toBeInTheDocument();
    const tabs = screen.getByRole('tablist', { name: 'Server sections' });
    expect(within(tabs).getByRole('tab', { name: 'Console' })).toBeInTheDocument();
    expect(within(tabs).queryByRole('tab', { name: 'Files' })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Delete server' })).not.toBeInTheDocument();
    const navigation = screen.getByRole('navigation');
    expect(within(navigation).getByRole('link', { name: 'Servers' })).toBeInTheDocument();
    expect(within(navigation).queryByRole('link', { name: 'Nodes' })).not.toBeInTheDocument();
  });

  it('asks before killing and reports a command the node refused', async () => {
    vi.spyOn(window, 'confirm').mockReturnValue(true);
    fakeApi({
      'GET /api/v1/auth/session': session(operator),
      [`GET /api/v1/servers/${running.id}`]: () => json(details(running)),
      [`POST /api/v1/servers/${running.id}/kill`]: () => json({ status: 'busy', errorCode: 'server.busy' }),
    });
    renderAt(`/servers/${running.id}`);
    const user = userEvent.setup();

    await user.click(await screen.findByRole('button', { name: 'Kill' }));

    expect(window.confirm).toHaveBeenCalledWith('Kill Surf now? Its processes end without saving.');
    expect(await screen.findByRole('status')).toHaveTextContent(
      'Another operation is running on this server. Wait for it to finish.',
    );
  });

  it('says why the agent refused a command, or which code it gave', async () => {
    fakeApi({
      'GET /api/v1/auth/session': session(operator),
      [`GET /api/v1/servers/${running.id}`]: () => json(details(running)),
      [`POST /api/v1/servers/${running.id}/restart`]: () =>
        json({ status: 'rejected', errorCode: 'server.host_incompatible' }),
      [`POST /api/v1/servers/${running.id}/stop`]: () =>
        json({ status: 'unsupportedCommand', errorCode: 'server.something_new' }),
    });
    renderAt(`/servers/${running.id}`);
    const user = userEvent.setup();

    await user.click(await screen.findByRole('button', { name: 'Restart' }));
    expect(await screen.findByRole('status')).toHaveTextContent(
      "The server's game still runs under an earlier version of the agent, which cannot manage it. Stop or start the server to end that game (it is killed, without saving).",
    );

    await user.click(screen.getByRole('button', { name: 'Stop' }));
    await waitFor(() =>
      expect(screen.getByRole('status')).toHaveTextContent(
        'The node did not accept the command (unknown command server.something_new).',
      ),
    );
  });

  it('shows the operations and why one failed, in the user language', async () => {
    const failed: Schemas['OperationView'] = {
      ...installOperation,
      status: 'failed',
      errorCode: 'install.test_game_unavailable',
      errorMessage: 'This agent was not started with the test game server.',
      completedAt: '2026-10-02T12:01:00Z',
    };
    const interrupted: Schemas['OperationView'] = {
      ...installOperation,
      id: '0192f1a0-0000-7000-8000-0000000000b2',
      type: 'serverUpdate',
      status: 'interrupted',
      errorCode: 'operation.interrupted',
      errorMessage: 'The agent restarted or lost the operation.',
      completedAt: '2026-10-02T12:02:00Z',
    };
    const unknown: Schemas['OperationView'] = {
      ...failed,
      id: '0192f1a0-0000-7000-8000-0000000000b3',
      errorCode: 'install.something_new',
      errorMessage: 'Something new went wrong.',
    };
    fakeApi({
      'GET /api/v1/auth/session': session(operator),
      [`GET /api/v1/servers/${installedOffline.id}`]: () =>
        json(details({ ...installedOffline, installState: 'failed' }, [failed, interrupted, unknown])),
    });

    renderAt(`/servers/${installedOffline.id}`);

    const operations = await screen.findByRole('table', { name: 'Recent operations' });
    expect(operations).toHaveTextContent('Install');
    expect(operations).toHaveTextContent('Failed');
    // The code's translation, the code itself only as a tooltip.
    const reason = within(operations).getByText(
      "The node's agent was not started with the test game, so it cannot install it.",
    );
    expect(reason).toHaveAttribute('title', 'install.test_game_unavailable');
    expect(operations).not.toHaveTextContent('This agent was not started with the test game server.');
    expect(operations).not.toHaveTextContent('(install.test_game_unavailable)');
    expect(operations).toHaveTextContent("The node's agent restarted or lost the operation before it ended.");
    // A code without a translation: the agent's own words.
    expect(within(operations).getByText('Something new went wrong.')).toHaveAttribute('title', 'install.something_new');
    expect(screen.getAllByText('Install failed').length).toBeGreaterThan(0);
  });

  it('keeps showing the server when a refresh fails', async () => {
    let fail = false;
    fakeApi({
      'GET /api/v1/auth/session': session(operator),
      [`GET /api/v1/servers/${running.id}`]: () => (fail ? problem(500, 'unexpected') : json(details(running))),
    });
    const before = connections.length;
    renderAt(`/servers/${running.id}?tab=overview`);
    const live = await openedConnection(before);
    expect(await screen.findByRole('heading', { name: 'Surf' })).toBeInTheDocument();

    fail = true;
    live.emit('ServersChanged', [running.id]);

    expect(
      await screen.findByText(/This page could not be refreshed and shows what was loaded last/),
    ).toBeInTheDocument();
    expect(screen.getByRole('heading', { name: 'Surf' })).toBeInTheDocument();
    expect(screen.getByRole('tablist', { name: 'Server sections' })).toBeInTheDocument();
  });

  it.each([
    ['deleted meanwhile', 404, 'server.not_found'],
    ['no longer allowed', 403, 'auth.forbidden'],
  ])('says the server is gone when a refresh finds it %s', async (_, status, code) => {
    let gone = false;
    fakeApi({
      'GET /api/v1/auth/session': session(operator),
      [`GET /api/v1/servers/${running.id}`]: () => (gone ? problem(status, code) : json(details(running))),
    });
    const before = connections.length;
    renderAt(`/servers/${running.id}?tab=overview`);
    const live = await openedConnection(before);
    expect(await screen.findByRole('heading', { name: 'Surf' })).toBeInTheDocument();

    gone = true;
    live.emit('ServersChanged', [running.id]);

    expect(await screen.findByRole('heading', { name: 'This server does not exist.' })).toBeInTheDocument();
    expect(screen.queryByRole('tablist', { name: 'Server sections' })).not.toBeInTheDocument();
    expect(screen.queryByRole('region', { name: 'Server actions' })).not.toBeInTheDocument();
  });

  it('explains a node conflict when deleting', async () => {
    vi.spyOn(window, 'confirm').mockReturnValue(true);
    fakeApi({
      'GET /api/v1/auth/session': session(operator),
      [`GET /api/v1/servers/${installedOffline.id}`]: () => json(details(installedOffline)),
      [`DELETE /api/v1/servers/${installedOffline.id}`]: () => problem(409, 'node.not_connected'),
    });
    renderAt(`/servers/${installedOffline.id}`);
    const user = userEvent.setup();

    await user.click(await screen.findByRole('button', { name: 'Delete' }));

    expect(await screen.findByRole('alert')).toHaveTextContent("The node's agent is not connected.");
  });

  it('hides the actions a viewer cannot use', async () => {
    fakeApi({
      'GET /api/v1/auth/session': session(viewer),
      [`GET /api/v1/servers/${running.id}`]: () => json(details(running)),
    });

    renderAt(`/servers/${running.id}`);

    expect(await screen.findByRole('heading', { name: 'Surf' })).toBeInTheDocument();
    expect(screen.queryByRole('region', { name: 'Server actions' })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Delete' })).not.toBeInTheDocument();
  });
});
