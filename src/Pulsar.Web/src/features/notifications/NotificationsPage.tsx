import { Bell } from 'lucide-react';
import { useState, type FormEvent } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, Spinner } from '../../components/ui/Button';
import { Dialog } from '../../components/ui/Dialog';
import { Alert, Badge, Card, EmptyState, PageHeader, Table, Td, Th } from '../../components/ui/Display';
import { Checkbox, Field, Input, Select } from '../../components/ui/Form';
import { errorMessage } from '../../lib/errors';
import { useFormatDate } from '../../lib/format';
import { languageNames, resolveLanguage, supportedLanguages, type SupportedLanguage } from '../../app/i18n';
import { useServers } from '../servers/api';
import {
  notificationEvents,
  useCreateChannel,
  useDeleteChannel,
  useNotificationChannels,
  useNotificationDeliveries,
  useNotificationSettings,
  useTestChannel,
  useUpdateChannel,
  useUpdateNotificationSettings,
  type NotificationChannel,
  type NotificationEvent,
  type NotificationKind,
  type NotificationSettings,
  type SmtpSecurity,
} from './api';

const notificationKinds: NotificationKind[] = [
  'discord',
  'slack',
  'telegram',
  'matrix',
  'ntfy',
  'gotify',
  'webhook',
  'email',
];

type TargetKind = Exclude<NotificationKind, 'discord' | 'email'>;

/** What each chat or push kind asks for: an address (its placeholder), a token, a chat or room. */
const targetFields: Record<
  TargetKind,
  { url: string | null; token: 'required' | 'optional' | 'none'; chat: boolean; chosenHost: boolean }
> = {
  slack: { url: 'https://hooks.slack.com/services/…', token: 'none', chat: false, chosenHost: false },
  telegram: { url: null, token: 'required', chat: true, chosenHost: false },
  ntfy: { url: 'https://ntfy.sh/…', token: 'optional', chat: false, chosenHost: true },
  gotify: { url: 'https://gotify.example.com', token: 'required', chat: false, chosenHost: true },
  matrix: { url: 'https://matrix.example.org', token: 'required', chat: true, chosenHost: true },
  webhook: { url: 'https://example.com/pulsar', token: 'optional', chat: false, chosenHost: true },
};

/** Notification channels, settings and recent messages (docs/architecture/07, "Notifications"); settings managers only. */
export function NotificationsPage() {
  const { t } = useTranslation();
  const channels = useNotificationChannels();
  const settings = useNotificationSettings();
  const servers = useServers();
  const test = useTestChannel();
  const [editing, setEditing] = useState<NotificationChannel | 'new' | null>(null);
  const [tested, setTested] = useState<{ name: string; sent: boolean; error?: string | null } | null>(null);
  const serverNames = new Map((servers.data ?? []).map((s) => [s.id, s.name]));

  return (
    <>
      <PageHeader
        title={t('notifications.title')}
        description={t('notifications.description')}
        actions={<Button onClick={() => setEditing('new')}>{t('notifications.addChannel')}</Button>}
      />
      <section aria-labelledby="channels-title" className="space-y-3">
        <h2 id="channels-title" className="text-lg font-semibold">
          {t('notifications.channels')}
        </h2>
        {tested && (
          <div role="status">
            {tested.sent ? (
              <p className="text-sm text-success">{t('notifications.testSent', { name: tested.name })}</p>
            ) : (
              <Alert>{t('notifications.testFailed', { name: tested.name, error: tested.error })}</Alert>
            )}
          </div>
        )}
        {test.isError && <Alert>{errorMessage(t, test.error)}</Alert>}
        {channels.isPending && <Spinner label={t('common.loading')} />}
        {channels.isError && <Alert>{errorMessage(t, channels.error)}</Alert>}
        {channels.data && channels.data.channels.length === 0 && (
          <EmptyState icon={Bell}>{t('notifications.noChannels')}</EmptyState>
        )}
        {channels.data && channels.data.channels.length > 0 && (
          <Table label={t('notifications.channels')}>
            <thead>
              <tr>
                <Th>{t('notifications.name')}</Th>
                <Th>{t('notifications.events')}</Th>
                <Th>{t('notifications.servers')}</Th>
                <Th>
                  <span className="sr-only">{t('common.actions')}</span>
                </Th>
              </tr>
            </thead>
            <tbody>
              {channels.data.channels.map((channel) => (
                <tr key={channel.id}>
                  <Td>
                    <div className="flex flex-wrap items-center gap-2 font-medium">
                      {channel.name}
                      <Badge tone="accent">{t(`notifications.kinds.${channel.kind}`)}</Badge>
                      {!channel.enabled && <Badge>{t('notifications.off')}</Badge>}
                    </div>
                    <p className="mt-0.5 text-xs text-muted">
                      {channel.kind === 'discord'
                        ? t('notifications.webhook', { id: channel.webhook ?? '?' })
                        : channel.kind === 'email'
                          ? channel.recipients.join(', ')
                          : (channel.target ?? '?')}
                      {' · '}
                      {languageNames[channel.language as SupportedLanguage] ?? channel.language}
                    </p>
                  </Td>
                  <Td>
                    <ul className="space-y-0.5 text-sm">
                      {channel.events.map((event) => (
                        <li key={event}>{t(`notifications.eventNames.${event}`)}</li>
                      ))}
                    </ul>
                  </Td>
                  <Td>
                    {channel.serverIds == null
                      ? t('notifications.allServers')
                      : channel.serverIds.length === 0
                        ? t('notifications.noServers')
                        : channel.serverIds.map((id) => serverNames.get(id) ?? id).join(', ')}
                  </Td>
                  <Td className="whitespace-nowrap text-right">
                    <Button
                      variant="ghost"
                      size="sm"
                      disabled={test.isPending}
                      onClick={() => {
                        setTested(null);
                        test.mutate(channel.id, {
                          onSuccess: (result) =>
                            setTested({ name: channel.name, sent: result.sent, error: result.error }),
                        });
                      }}
                    >
                      {t('notifications.test')}
                    </Button>
                    <Button variant="ghost" size="sm" onClick={() => setEditing(channel)}>
                      {t('actions.edit')}
                    </Button>
                  </Td>
                </tr>
              ))}
            </tbody>
          </Table>
        )}
      </section>

      <section aria-labelledby="notification-settings-title" className="mt-8 space-y-3">
        <h2 id="notification-settings-title" className="text-lg font-semibold">
          {t('notifications.settings')}
        </h2>
        {settings.isPending && <Spinner label={t('common.loading')} />}
        {settings.isError && <Alert>{errorMessage(t, settings.error)}</Alert>}
        {settings.data && <SettingsForm settings={settings.data} />}
      </section>

      <Deliveries />

      {editing && (
        <ChannelDialog
          channel={editing === 'new' ? null : editing}
          emailConfigured={settings.data?.smtp != null}
          onClose={() => setEditing(null)}
        />
      )}
    </>
  );
}

function Deliveries() {
  const { t } = useTranslation();
  const deliveries = useNotificationDeliveries();
  const formatDate = useFormatDate();
  const tones = { sent: 'success', pending: 'neutral', failed: 'danger' } as const;
  return (
    <section aria-labelledby="deliveries-title" className="mt-8 space-y-3">
      <h2 id="deliveries-title" className="text-lg font-semibold">
        {t('notifications.deliveries')}
      </h2>
      {deliveries.isPending && <Spinner label={t('common.loading')} />}
      {deliveries.isError && <Alert>{errorMessage(t, deliveries.error)}</Alert>}
      {deliveries.data && deliveries.data.deliveries.length === 0 && (
        <p className="text-sm text-muted">{t('notifications.noDeliveries')}</p>
      )}
      {deliveries.data && deliveries.data.deliveries.length > 0 && (
        <Table label={t('notifications.deliveries')}>
          <thead>
            <tr>
              <Th>{t('notifications.when')}</Th>
              <Th>{t('notifications.channel')}</Th>
              <Th>{t('notifications.message')}</Th>
              <Th>{t('notifications.status')}</Th>
            </tr>
          </thead>
          <tbody>
            {deliveries.data.deliveries.map((delivery) => (
              <tr key={delivery.id}>
                <Td className="whitespace-nowrap">{formatDate(delivery.createdAt)}</Td>
                <Td>{delivery.channelName}</Td>
                <Td>{delivery.title}</Td>
                <Td>
                  <Badge tone={tones[delivery.status]}>{t(`notifications.statuses.${delivery.status}`)}</Badge>
                  {delivery.attempts > 1 && (
                    <span className="ml-2 text-xs text-muted">
                      {t('notifications.attempts')}: {delivery.attempts}
                    </span>
                  )}
                  {delivery.lastError && <p className="mt-1 text-xs text-danger">{delivery.lastError}</p>}
                  {delivery.nextAttemptAt && (
                    <p className="mt-1 text-xs text-muted">
                      {t('notifications.nextTry', { when: formatDate(delivery.nextAttemptAt) })}
                    </p>
                  )}
                </Td>
              </tr>
            ))}
          </tbody>
        </Table>
      )}
    </section>
  );
}

const securities: SmtpSecurity[] = ['startTls', 'tls', 'none'];

function SettingsForm({ settings }: { settings: NotificationSettings }) {
  const { t } = useTranslation();
  const save = useUpdateNotificationSettings();
  const [panelUrl, setPanelUrl] = useState(settings.panelUrl ?? '');
  const [diskLow, setDiskLow] = useState(String(settings.diskLowPercent));
  const [offline, setOffline] = useState(String(settings.nodeOfflineMinutes));
  const [cpuHigh, setCpuHigh] = useState(String(settings.cpuHighPercent));
  const [memoryHigh, setMemoryHigh] = useState(String(settings.memoryHighPercent));
  const [resourceMinutes, setResourceMinutes] = useState(String(settings.resourceHighMinutes));
  const [host, setHost] = useState(settings.smtp?.host ?? '');
  const [port, setPort] = useState(String(settings.smtp?.port ?? 587));
  const [security, setSecurity] = useState<SmtpSecurity>(settings.smtp?.security ?? 'startTls');
  const [user, setUser] = useState(settings.smtp?.userName ?? '');
  const [password, setPassword] = useState('');
  const [clearPassword, setClearPassword] = useState(false);
  const [fromAddress, setFromAddress] = useState(settings.smtp?.fromAddress ?? '');
  const [fromName, setFromName] = useState(settings.smtp?.fromName ?? '');
  const [saved, setSaved] = useState(false);

  const submit = (event: FormEvent) => {
    event.preventDefault();
    setSaved(false);
    save.mutate(
      {
        panelUrl: panelUrl.trim() || null,
        diskLowPercent: Number(diskLow),
        nodeOfflineMinutes: Number(offline),
        cpuHighPercent: Number(cpuHigh),
        memoryHighPercent: Number(memoryHigh),
        resourceHighMinutes: Number(resourceMinutes),
        smtpHost: host.trim() || null,
        smtpPort: Number(port),
        smtpSecurity: security,
        smtpUserName: user.trim() || null,
        smtpPassword: password || null,
        clearSmtpPassword: clearPassword,
        fromAddress: fromAddress.trim() || null,
        fromName: fromName.trim() || null,
      },
      {
        onSuccess: () => {
          // The password went in; it is never shown again (nor kept in the mutation's variables).
          setPassword('');
          save.reset();
          setClearPassword(false);
          setSaved(true);
        },
      },
    );
  };

  return (
    <Card className="p-6">
      <form className="space-y-4" onSubmit={submit} noValidate>
        <Field label={t('notifications.panelUrl')} hint={t('notifications.panelUrlHint')}>
          {(control) => (
            <Input {...control} type="url" value={panelUrl} onChange={(e) => setPanelUrl(e.target.value)} />
          )}
        </Field>
        <div className="grid gap-4 sm:grid-cols-2">
          <Field label={t('notifications.diskLow')}>
            {(control) => (
              <Input
                {...control}
                type="number"
                min={1}
                max={50}
                value={diskLow}
                onChange={(e) => setDiskLow(e.target.value)}
              />
            )}
          </Field>
          <Field label={t('notifications.nodeOffline')}>
            {(control) => (
              <Input
                {...control}
                type="number"
                min={1}
                max={1440}
                value={offline}
                onChange={(e) => setOffline(e.target.value)}
              />
            )}
          </Field>
        </div>
        <div className="space-y-2">
          <div className="grid gap-4 sm:grid-cols-3">
            <Field label={t('notifications.cpuHigh')}>
              {(control) => (
                <Input
                  {...control}
                  type="number"
                  min={50}
                  max={100}
                  value={cpuHigh}
                  onChange={(e) => setCpuHigh(e.target.value)}
                />
              )}
            </Field>
            <Field label={t('notifications.memoryHigh')}>
              {(control) => (
                <Input
                  {...control}
                  type="number"
                  min={50}
                  max={100}
                  value={memoryHigh}
                  onChange={(e) => setMemoryHigh(e.target.value)}
                />
              )}
            </Field>
            <Field label={t('notifications.resourceMinutes')}>
              {(control) => (
                <Input
                  {...control}
                  type="number"
                  min={1}
                  max={1440}
                  value={resourceMinutes}
                  onChange={(e) => setResourceMinutes(e.target.value)}
                />
              )}
            </Field>
          </div>
          <p className="text-xs text-muted">{t('notifications.resourceHint')}</p>
        </div>
        <fieldset className="space-y-4">
          <legend className="text-sm font-semibold">{t('notifications.email')}</legend>
          {!settings.smtp && <p className="text-sm text-muted">{t('notifications.emailOff')}</p>}
          <div className="grid gap-4 sm:grid-cols-[1fr_8rem_16rem]">
            <Field label={t('notifications.smtpHost')} hint={t('notifications.smtpHostHint')}>
              {(control) => <Input {...control} value={host} onChange={(e) => setHost(e.target.value)} />}
            </Field>
            <Field label={t('notifications.smtpPort')}>
              {(control) => (
                <Input
                  {...control}
                  type="number"
                  min={1}
                  max={65535}
                  value={port}
                  onChange={(e) => setPort(e.target.value)}
                />
              )}
            </Field>
            <Field label={t('notifications.smtpSecurity')}>
              {(control) => (
                <Select {...control} value={security} onChange={(e) => setSecurity(e.target.value as SmtpSecurity)}>
                  {securities.map((s) => (
                    <option key={s} value={s}>
                      {t(`notifications.securities.${s}`)}
                    </option>
                  ))}
                </Select>
              )}
            </Field>
          </div>
          <div className="grid gap-4 sm:grid-cols-2">
            <Field label={t('notifications.smtpUser')}>
              {(control) => (
                <Input {...control} autoComplete="off" value={user} onChange={(e) => setUser(e.target.value)} />
              )}
            </Field>
            <Field
              label={t('notifications.smtpPassword')}
              hint={settings.smtp?.hasPassword ? t('notifications.smtpPasswordKeep') : undefined}
            >
              {(control) => (
                <Input
                  {...control}
                  type="password"
                  autoComplete="new-password"
                  value={password}
                  onChange={(e) => setPassword(e.target.value)}
                />
              )}
            </Field>
          </div>
          {settings.smtp?.hasPassword && (
            <Checkbox
              label={t('notifications.clearPassword')}
              checked={clearPassword}
              onChange={(e) => setClearPassword(e.target.checked)}
            />
          )}
          <div className="grid gap-4 sm:grid-cols-2">
            <Field label={t('notifications.fromAddress')}>
              {(control) => (
                <Input {...control} type="email" value={fromAddress} onChange={(e) => setFromAddress(e.target.value)} />
              )}
            </Field>
            <Field label={t('notifications.fromName')}>
              {(control) => <Input {...control} value={fromName} onChange={(e) => setFromName(e.target.value)} />}
            </Field>
          </div>
        </fieldset>
        {save.isError && <Alert>{errorMessage(t, save.error)}</Alert>}
        <div className="flex items-center gap-3">
          <Button type="submit" disabled={save.isPending}>
            {t('notifications.save')}
          </Button>
          {saved && (
            <p role="status" className="text-sm text-success">
              {t('notifications.saved')}
            </p>
          )}
        </div>
      </form>
    </Card>
  );
}

function ChannelDialog({
  channel,
  emailConfigured,
  onClose,
}: {
  channel: NotificationChannel | null;
  emailConfigured: boolean;
  onClose: () => void;
}) {
  const { t, i18n } = useTranslation();
  const servers = useServers();
  const create = useCreateChannel();
  const update = useUpdateChannel();
  const remove = useDeleteChannel();
  const [name, setName] = useState(channel?.name ?? '');
  const [kind, setKind] = useState<NotificationKind>(channel?.kind ?? 'discord');
  const [webhookUrl, setWebhookUrl] = useState('');
  const [token, setToken] = useState('');
  const [chat, setChat] = useState('');
  const fields = kind === 'discord' || kind === 'email' ? null : targetFields[kind];
  const [recipients, setRecipients] = useState((channel?.recipients ?? []).join('\n'));
  const [events, setEvents] = useState<Set<NotificationEvent>>(
    new Set(channel?.events ?? ['serverCrashed', 'serverStartFailed', 'backupFailed', 'nodeOffline']),
  );
  const [someServers, setSomeServers] = useState(channel?.serverIds != null);
  const [serverIds, setServerIds] = useState<Set<string>>(new Set(channel?.serverIds ?? []));
  // A new channel starts in the language its author reads the panel in.
  const [language, setLanguage] = useState(channel?.language ?? resolveLanguage(i18n.language));
  const [enabled, setEnabled] = useState(channel?.enabled ?? true);
  const saving = create.isPending || update.isPending;
  const error = create.error ?? update.error ?? remove.error;

  // Another kind's address, token, chat or recipients never carry over: they are that service's secrets.
  const changeKind = (next: NotificationKind) => {
    setKind(next);
    setWebhookUrl('');
    setToken('');
    setChat('');
    setRecipients('');
  };

  const toggle = <T,>(set: Set<T>, value: T, on: boolean) => {
    const next = new Set(set);
    if (on) {
      next.add(value);
    } else {
      next.delete(value);
    }
    return next;
  };

  const submit = (event: FormEvent) => {
    event.preventDefault();
    const body = {
      name: name.trim(),
      kind,
      enabled,
      events: notificationEvents.filter((e) => events.has(e)),
      serverIds: someServers ? [...serverIds] : null,
      language,
      webhookUrl: kind === 'discord' || fields?.url ? webhookUrl.trim() || null : null,
      token: fields && fields.token !== 'none' ? token.trim() || null : null,
      chat: fields?.chat ? chat.trim() || null : null,
      recipients:
        kind === 'email'
          ? recipients
              .split(/[\n,;]/)
              .map((r) => r.trim())
              .filter(Boolean)
          : null,
    };
    if (channel) {
      update.mutate({ id: channel.id, body }, { onSuccess: onClose });
    } else {
      create.mutate(body, { onSuccess: onClose });
    }
  };

  return (
    <Dialog
      open
      onOpenChange={(open) => !open && onClose()}
      title={channel ? t('notifications.editChannel') : t('notifications.addChannel')}
      size="lg"
    >
      <form className="space-y-4" onSubmit={submit} noValidate>
        <Field label={t('notifications.name')}>
          {(control) => <Input {...control} value={name} maxLength={64} onChange={(e) => setName(e.target.value)} />}
        </Field>
        {!channel && (
          <Field label={t('notifications.kind')}>
            {(control) => (
              <Select {...control} value={kind} onChange={(e) => changeKind(e.target.value as NotificationKind)}>
                {notificationKinds.map((k) => (
                  <option key={k} value={k}>
                    {t(`notifications.kinds.${k}`)}
                  </option>
                ))}
              </Select>
            )}
          </Field>
        )}
        {kind === 'discord' ? (
          <Field
            label={t('notifications.webhookUrl')}
            hint={
              channel ? t('notifications.webhookKeep', { id: channel.webhook ?? '?' }) : t('notifications.webhookHint')
            }
          >
            {(control) => (
              <Input
                {...control}
                type="url"
                autoComplete="off"
                placeholder="https://discord.com/api/webhooks/…"
                value={webhookUrl}
                onChange={(e) => setWebhookUrl(e.target.value)}
              />
            )}
          </Field>
        ) : fields ? (
          <>
            {channel && (
              <p className="text-sm text-muted">{t('notifications.targetKeep', { target: channel.target ?? '?' })}</p>
            )}
            {fields.url && (
              <Field label={t(`notifications.targetUrl.${kind}`)} hint={t(`notifications.targetHint.${kind}`)}>
                {(control) => (
                  <Input
                    {...control}
                    type="url"
                    autoComplete="off"
                    placeholder={fields.url ?? undefined}
                    value={webhookUrl}
                    onChange={(e) => setWebhookUrl(e.target.value)}
                  />
                )}
              </Field>
            )}
            {fields.token !== 'none' && (
              <Field
                label={t(`notifications.targetToken.${kind}`)}
                hint={!fields.url ? t(`notifications.targetHint.${kind}`) : undefined}
              >
                {(control) => (
                  <Input
                    {...control}
                    type="password"
                    autoComplete="new-password"
                    value={token}
                    onChange={(e) => setToken(e.target.value)}
                  />
                )}
              </Field>
            )}
            {fields.chat && (
              <Field label={t(`notifications.targetChat.${kind}`)}>
                {(control) => (
                  <Input
                    {...control}
                    autoComplete="off"
                    placeholder={kind === 'matrix' ? '!abc123:example.org' : '-1001234567890'}
                    value={chat}
                    onChange={(e) => setChat(e.target.value)}
                  />
                )}
              </Field>
            )}
            {fields.chosenHost && <p className="text-xs text-muted">{t('notifications.publicOnly')}</p>}
          </>
        ) : (
          <>
            <Field label={t('notifications.recipients')} hint={t('notifications.recipientsHint')}>
              {(control) => (
                <textarea
                  {...control}
                  rows={3}
                  value={recipients}
                  onChange={(e) => setRecipients(e.target.value)}
                  className="w-full rounded-md border border-border bg-bg px-3 py-2 text-sm"
                />
              )}
            </Field>
            {!emailConfigured && <Alert>{t('notifications.emailNeedsSmtp')}</Alert>}
          </>
        )}
        <fieldset className="space-y-2">
          <legend className="text-sm font-medium">{t('notifications.events')}</legend>
          {notificationEvents.map((e) => (
            <Checkbox
              key={e}
              label={t(`notifications.eventNames.${e}`)}
              checked={events.has(e)}
              onChange={(change) => setEvents(toggle(events, e, change.target.checked))}
            />
          ))}
        </fieldset>
        <fieldset className="space-y-2">
          <legend className="text-sm font-medium">{t('notifications.servers')}</legend>
          <Checkbox
            label={t('notifications.onlySomeServers')}
            checked={someServers}
            onChange={(e) => setSomeServers(e.target.checked)}
          />
          {someServers && (
            <div className="ml-6 max-h-40 space-y-1 overflow-y-auto">
              {(servers.data ?? []).map((server) => (
                <Checkbox
                  key={server.id}
                  label={`${server.name} (${server.nodeName})`}
                  checked={serverIds.has(server.id)}
                  onChange={(e) => setServerIds(toggle(serverIds, server.id, e.target.checked))}
                />
              ))}
              {/* Chosen before, but not in the list: deleted, or not visible to this user. Kept until unticked. */}
              {servers.data &&
                (channel?.serverIds ?? [])
                  .filter((id) => !servers.data.some((server) => server.id === id))
                  .map((id) => (
                    <Checkbox
                      key={id}
                      label={t('notifications.missingServer', { id })}
                      checked={serverIds.has(id)}
                      onChange={(e) => setServerIds(toggle(serverIds, id, e.target.checked))}
                    />
                  ))}
            </div>
          )}
          {someServers && serverIds.size === 0 && (
            <p className="text-xs text-warning">{t('notifications.noServersHint')}</p>
          )}
          <p className="text-xs text-muted">{t('notifications.serversHint')}</p>
        </fieldset>
        <div className="grid gap-4 sm:grid-cols-2">
          <Field label={t('notifications.language')}>
            {(control) => (
              <Select {...control} value={language} onChange={(e) => setLanguage(e.target.value)}>
                {supportedLanguages.map((code) => (
                  <option key={code} value={code} lang={code}>
                    {languageNames[code]}
                  </option>
                ))}
              </Select>
            )}
          </Field>
          <div className="flex items-end pb-2">
            <Checkbox
              label={t('notifications.enabled')}
              checked={enabled}
              onChange={(e) => setEnabled(e.target.checked)}
            />
          </div>
        </div>
        {error && <Alert>{errorMessage(t, error)}</Alert>}
        <div className="flex items-center justify-between gap-2">
          {channel ? (
            <Button
              type="button"
              variant="danger"
              disabled={remove.isPending}
              onClick={() =>
                window.confirm(t('notifications.deleteConfirm', { name: channel.name })) &&
                remove.mutate(channel.id, { onSuccess: onClose })
              }
            >
              {t('notifications.deleteChannel')}
            </Button>
          ) : (
            <span />
          )}
          <div className="flex gap-2">
            <Button type="button" variant="ghost" onClick={onClose}>
              {t('actions.cancel')}
            </Button>
            <Button type="submit" disabled={saving}>
              {t('actions.save')}
            </Button>
          </div>
        </div>
      </form>
    </Dialog>
  );
}
