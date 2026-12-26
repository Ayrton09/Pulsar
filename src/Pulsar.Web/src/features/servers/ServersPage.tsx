import { ListChecks, Plus, Search } from 'lucide-react';
import { useMemo, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { useSearchParams } from 'react-router';
import { Button, Spinner } from '../../components/ui/Button';
import { Alert, Card, PageHeader } from '../../components/ui/Display';
import { RefreshFailed } from '../../components/ui/RefreshFailed';
import { Select } from '../../components/ui/Form';
import { errorMessage } from '../../lib/errors';
import { canAnywhere, Permission } from '../../lib/permissions';
import { useCurrentUser } from '../auth/api';
import { useWatchServers } from '../live/hooks';
import { useServers, type ServerSummary } from './api';
import { BulkBar } from './BulkBar';
import { CreateServerDialog } from './CreateServerDialog';
import { useMyQuota } from '../quotas/api';
import { OwnedServerDialog, QuotaSummary } from '../quotas/OwnedServerDialog';
import { ServerCollection, type ServerSelection } from './ServerCard';

const filters = ['all', 'online', 'offline'] as const;
type Filter = (typeof filters)[number];

const alive = (server: ServerSummary) => server.runtimeState === 'running' || server.runtimeState === 'starting';

export function ServersPage() {
  const { t } = useTranslation();
  const me = useCurrentUser();
  // A user with a quota and no server yet sees none: the list is not asked for.
  const canView = canAnywhere(me, Permission.ServerView);
  const servers = useServers(canView);
  useWatchServers(canView);
  const [creating, setCreating] = useState(false);
  const [params, setParams] = useSearchParams();
  const search = params.get('q') ?? '';
  const state = params.get('state');
  const filter: Filter = filters.includes(state as Filter) ? (state as Filter) : 'all';
  const nodeFilter = params.get('node') ?? '';
  const gameFilter = params.get('game') ?? '';
  const status = params.get('status') ?? '';
  const sort = params.get('sort') ?? 'name';
  const changeFilter = (key: string, value: string) =>
    setParams(
      (current) => {
        const next = new URLSearchParams(current);
        const reset = !value || (key === 'state' && value === 'all') || (key === 'sort' && value === 'name');
        if (!reset) next.set(key, value);
        else next.delete(key);
        return next;
      },
      { replace: true },
    );
  const canCreate = canAnywhere(me, Permission.ServerCreate);
  // 1.0.24: a user with a quota creates their own servers within it, on its nodes, whatever they may create elsewhere.
  const myQuota = useMyQuota(me.hasQuota === true);
  const quota = myQuota.data ?? null;
  const [creatingOwned, setCreatingOwned] = useState(false);
  // Picking servers for an action on all of them, for whoever may do one of those somewhere.
  const canBulk = canAnywhere(
    me,
    Permission.ServerStart,
    Permission.ServerRestart,
    Permission.ServerStop,
    Permission.ServerBackupsCreate,
    Permission.ServerInstall,
  );
  const [selecting, setSelecting] = useState(false);
  // An action running on the picked servers: leaving selection would drop its outcomes.
  const [bulkBusy, setBulkBusy] = useState(false);
  const [picked, setPicked] = useState<ReadonlySet<string>>(new Set());
  const selection = useMemo<ServerSelection>(
    () => ({
      selected: picked,
      toggle: (id) =>
        setPicked((current) => {
          const next = new Set(current);
          if (!next.delete(id)) {
            next.add(id);
          }
          return next;
        }),
    }),
    [picked],
  );

  const all = (canView ? servers.data : []) ?? [];
  const words = search.trim().toLocaleLowerCase();
  // Options come only from the authorized inventory returned by the API.
  const nodes = [...new Map(all.map((s) => [s.nodeId, s.nodeName])).entries()].sort((a, b) => a[1].localeCompare(b[1]));
  // A bookmark can outlive its node or its last copy of a game version. Only apply a visible option.
  const node = nodes.some(([id]) => id === nodeFilter) ? nodeFilter : '';
  const gameKey = all.find((s) => s.templateId === gameFilter)?.templateKey ?? gameFilter;
  const games = [...new Map(all.map((s) => [s.templateKey, s.templateName])).entries()].sort((a, b) =>
    a[1].localeCompare(b[1]),
  );
  const game = games.some(([key]) => key === gameKey) ? gameKey : '';
  const shown = all
    .filter(
      (server) =>
        (filter === 'all' || (filter === 'online') === alive(server)) &&
        (!node || server.nodeId === node) &&
        (!game || server.templateKey === game) &&
        (status !== 'suspended' || !!server.suspension) &&
        (status !== 'active' || !server.suspension) &&
        (status !== 'update' || server.gameUpdateAvailable) &&
        (words === '' ||
          [server.name, server.templateName, server.nodeName].some((text) => text.toLocaleLowerCase().includes(words))),
    )
    .sort((a, b) => {
      const byName = a.name.localeCompare(b.name, undefined, { numeric: true });
      if (sort === 'newest') return b.createdAt.localeCompare(a.createdAt) || byName || a.id.localeCompare(b.id);
      if (sort === 'node') return a.nodeName.localeCompare(b.nodeName) || byName || a.id.localeCompare(b.id);
      if (sort === 'game') return a.templateName.localeCompare(b.templateName) || byName || a.id.localeCompare(b.id);
      return (sort === 'nameDesc' ? -byName : byName) || a.id.localeCompare(b.id);
    });
  // Those picked that the list shows now, in its order: a server the search or a filter hides (or that was deleted)
  // is never acted on unseen.
  const selected = shown.filter((server) => picked.has(server.id));
  const stopSelecting = () => {
    setSelecting(false);
    setPicked(new Set());
  };
  const counts: Record<Filter, number> = {
    all: all.length,
    online: all.filter(alive).length,
    offline: all.filter((server) => !alive(server)).length,
  };

  return (
    <>
      <PageHeader
        title={t('servers.title')}
        description={t('servers.description')}
        actions={
          (canCreate || quota) && (
            <div className="flex flex-wrap gap-2">
              {canCreate && (
                <Button icon={Plus} onClick={() => setCreating(true)}>
                  {t('servers.create')}
                </Button>
              )}
              {quota && (
                <Button
                  icon={Plus}
                  variant={canCreate ? 'secondary' : 'primary'}
                  onClick={() => setCreatingOwned(true)}
                >
                  {canCreate ? t('quotas.createOwn') : t('quotas.create')}
                </Button>
              )}
            </div>
          )
        }
      />
      {/* Never taken for no quota: the page says it could not be read, and reads it again on request. */}
      {myQuota.isError &&
        (quota ? (
          <RefreshFailed error={myQuota.error} retry={() => void myQuota.refetch()} />
        ) : (
          <div className="mb-6 flex flex-wrap items-center gap-3">
            <Alert>{errorMessage(t, myQuota.error)}</Alert>
            <Button variant="secondary" size="sm" busy={myQuota.isFetching} onClick={() => void myQuota.refetch()}>
              {t('actions.retry')}
            </Button>
          </div>
        ))}
      {quota && (
        <section aria-label={t('quotas.title')} className="mb-6">
          <QuotaSummary quota={quota} />
        </section>
      )}
      {canView && servers.isPending && <Spinner label={t('common.loading')} />}
      {servers.isError && <Alert>{errorMessage(t, servers.error)}</Alert>}
      {(!canView || servers.data?.length === 0) && (
        <Card className="p-6">
          <p className="text-sm text-muted">{canCreate ? t('servers.emptyCreate') : t('servers.empty')}</p>
        </Card>
      )}
      {all.length > 0 && (
        <>
          <div className="mb-5 flex flex-wrap items-center gap-3">
            <label className="relative w-full sm:w-72">
              <span className="sr-only">{t('servers.search')}</span>
              <Search
                aria-hidden="true"
                className="pointer-events-none absolute top-1/2 left-3 size-4 -translate-y-1/2 text-muted"
              />
              <input
                type="search"
                value={search}
                onChange={(event) => changeFilter('q', event.target.value)}
                placeholder={t('servers.search')}
                className="h-10 w-full rounded-lg border border-border bg-surface pr-3 pl-9 text-sm placeholder:text-muted focus-visible:border-accent focus-visible:outline-none"
              />
            </label>
            <div
              role="group"
              aria-label={t('servers.filters.label')}
              className="flex h-10 rounded-lg border border-border bg-surface p-1"
            >
              {filters.map((name) => (
                <button
                  key={name}
                  type="button"
                  aria-pressed={filter === name}
                  onClick={() => changeFilter('state', name)}
                  className={`inline-flex items-center gap-1 rounded-md px-3 text-sm transition-colors focus-visible:outline-2 focus-visible:outline-accent ${
                    filter === name ? 'bg-surface-raised font-medium text-text' : 'text-muted hover:text-text'
                  }`}
                >
                  {t(`servers.filters.${name}`)} <span className="text-muted tabular-nums">{counts[name]}</span>
                </button>
              ))}
            </div>
            <div className="grid w-full gap-3 sm:grid-cols-2 xl:grid-cols-4">
              <Select
                aria-label={t('servers.inventory.node')}
                value={node}
                onChange={(e) => changeFilter('node', e.target.value)}
              >
                <option value="">{t('servers.inventory.allNodes')}</option>
                {nodes.map(([id, name]) => (
                  <option key={id} value={id}>
                    {name}
                  </option>
                ))}
              </Select>
              <Select
                aria-label={t('servers.inventory.game')}
                value={game}
                onChange={(e) => changeFilter('game', e.target.value)}
              >
                <option value="">{t('servers.inventory.allGames')}</option>
                {games.map(([id, name]) => (
                  <option key={id} value={id}>
                    {name}
                  </option>
                ))}
              </Select>
              <Select
                aria-label={t('servers.inventory.status')}
                value={status}
                onChange={(e) => changeFilter('status', e.target.value)}
              >
                <option value="">{t('servers.inventory.allStatuses')}</option>
                {['active', 'suspended', 'update'].map((value) => (
                  <option key={value} value={value}>
                    {t(`servers.inventory.${value}`)}
                  </option>
                ))}
              </Select>
              <Select
                aria-label={t('servers.inventory.sort')}
                value={sort}
                onChange={(e) => changeFilter('sort', e.target.value)}
              >
                {['name', 'nameDesc', 'newest', 'node', 'game'].map((value) => (
                  <option key={value} value={value}>
                    {t(`servers.inventory.sort_${value}`)}
                  </option>
                ))}
              </Select>
            </div>
            {canBulk &&
              (selecting ? (
                <>
                  <Button
                    variant="secondary"
                    onClick={() => setPicked(new Set([...picked, ...shown.map((server) => server.id)]))}
                  >
                    {t('servers.bulk.selectShown', { count: shown.length })}
                  </Button>
                  <Button variant="ghost" disabled={bulkBusy} onClick={stopSelecting}>
                    {t('servers.bulk.done')}
                  </Button>
                </>
              ) : (
                <Button variant="secondary" icon={ListChecks} onClick={() => setSelecting(true)}>
                  {t('servers.bulk.start')}
                </Button>
              ))}
          </div>
          {shown.length === 0 ? (
            <p className="py-10 text-center text-sm text-muted">{t('servers.noMatch')}</p>
          ) : (
            <ServerCollection
              servers={shown}
              label={t('servers.title')}
              gridClassName="sm:grid-cols-2 xl:grid-cols-3 2xl:grid-cols-4"
              selection={selecting ? selection : undefined}
            />
          )}
          {/* Mounted while selecting, whatever is picked now: a run and its outcomes survive servers leaving the list. */}
          {selecting && <BulkBar selected={selected} onClear={() => setPicked(new Set())} onBusyChange={setBulkBusy} />}
        </>
      )}
      {creating && <CreateServerDialog onClose={() => setCreating(false)} />}
      {creatingOwned && quota && <OwnedServerDialog quota={quota} onClose={() => setCreatingOwned(false)} />}
    </>
  );
}
