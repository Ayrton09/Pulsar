import { Search, Upload } from 'lucide-react';
import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, Spinner } from '../../components/ui/Button';
import { Dialog } from '../../components/ui/Dialog';
import { Alert, Card, PageHeader } from '../../components/ui/Display';
import { Field } from '../../components/ui/Form';
import { errorMessage } from '../../lib/errors';
import { can, canAnywhere, Permission } from '../../lib/permissions';
import { useCurrentUser } from '../auth/api';
import { useConvertEgg, useImportTemplate, useTemplatePreview, useTemplates } from './api';
import { CreateServerDialog } from './CreateServerDialog';
import { GameCard, GameRow } from './GameCard';
import { newestOfEachGame } from './templateVersions';
import { useArtworkShown } from '../games/api';
import { ArtworkSetting } from '../games/ArtworkSetting';
import { CurseForgeKeySetting } from '../mods/CurseForgeKeySetting';

/**
 * Game templates (docs/architecture/04): the ones shipped with Pulsar and the ones administrators imported, the newest
 * version of each game (older ones stay for the servers made from them, which their overview offers to move).
 */
export function TemplatesPage() {
  const { t } = useTranslation();
  const me = useCurrentUser();
  const templates = useTemplates();
  const artwork = useArtworkShown();
  const [importing, setImporting] = useState(false);
  const canImport = can(me, Permission.TemplateManage);
  const canCreateServer = canAnywhere(me, Permission.ServerCreate);
  // The game a server is being created with, from its card.
  const [creatingWith, setCreatingWith] = useState<string | null>(null);
  const [search, setSearch] = useState('');
  const words = search.trim().toLocaleLowerCase();
  const games = templates.data
    ? newestOfEachGame(templates.data).filter(
        (template) =>
          words === '' || [template.name, template.key].some((text) => text.toLocaleLowerCase().includes(words)),
      )
    : [];

  return (
    <>
      <PageHeader
        title={t('templates.title')}
        description={t('templates.description')}
        actions={
          canImport && (
            <Button icon={Upload} onClick={() => setImporting(true)}>
              {t('templates.import')}
            </Button>
          )
        }
      />
      {can(me, Permission.SettingsManage) && <ArtworkSetting />}
      {can(me, Permission.SettingsManage) && <CurseForgeKeySetting />}
      {templates.isPending && <Spinner label={t('common.loading')} />}
      {templates.isError && <Alert>{errorMessage(t, templates.error)}</Alert>}
      {templates.data && artwork === undefined && <Spinner label={t('common.loading')} />}
      {templates.data && artwork !== undefined && (
        <label className="relative mb-5 block w-full sm:w-72">
          <span className="sr-only">{t('templates.search')}</span>
          <Search
            aria-hidden="true"
            className="pointer-events-none absolute top-1/2 left-3 size-4 -translate-y-1/2 text-muted"
          />
          <input
            type="search"
            value={search}
            onChange={(event) => setSearch(event.target.value)}
            placeholder={t('templates.search')}
            className="h-10 w-full rounded-lg border border-border bg-surface pr-3 pl-9 text-sm placeholder:text-muted focus-visible:border-accent focus-visible:outline-none"
          />
        </label>
      )}
      {templates.data && artwork !== undefined && games.length === 0 && (
        <p className="py-10 text-center text-sm text-muted">{t('templates.noMatch')}</p>
      )}
      {/* Cards with each game's picture; without game artwork, a list without pictures. */}
      {templates.data && artwork === false && games.length > 0 && (
        <ul
          aria-label={t('templates.title')}
          className="divide-y divide-border overflow-hidden rounded-2xl border border-border bg-surface/90 shadow-lg shadow-black/20"
        >
          {games.map((template) => (
            <li key={template.id}>
              <GameRow
                template={template}
                onCreate={canCreateServer ? () => setCreatingWith(template.id) : undefined}
              />
            </li>
          ))}
        </ul>
      )}
      {templates.data && artwork === true && games.length > 0 && (
        <ul
          aria-label={t('templates.title')}
          className="grid grid-cols-1 gap-5 sm:grid-cols-2 xl:grid-cols-3 2xl:grid-cols-4"
        >
          {games.map((template) => (
            <li key={template.id} className="flex min-w-0">
              <GameCard
                template={template}
                onCreate={canCreateServer ? () => setCreatingWith(template.id) : undefined}
              />
            </li>
          ))}
        </ul>
      )}
      {importing && <ImportDialog onClose={() => setImporting(false)} />}
      {creatingWith && <CreateServerDialog templateId={creatingWith} onClose={() => setCreatingWith(null)} />}
    </>
  );
}

/** A node platform (`windows-x64`, `linux-x64`) as the operating system's name. */
const platformName = (platform: string) =>
  platform.startsWith('windows') ? 'Windows' : platform.startsWith('linux') ? 'Linux' : platform;

/**
 * Importing a manifest is installing software on every node: it is checked first, and the preview shows what it would
 * run and download before anything is stored.
 */
function ImportDialog({ onClose }: { onClose: () => void }) {
  const { t } = useTranslation();
  const [content, setContent] = useState('');
  const preview = useTemplatePreview();
  const importTemplate = useImportTemplate();
  const convertEgg = useConvertEgg();
  const conversion = convertEgg.data;
  const result = preview.data;
  const details = result?.details;

  return (
    <Dialog
      open
      onOpenChange={(open) => !open && onClose()}
      title={t('templates.import')}
      description={t('templates.importHint')}
      size="lg"
    >
      <div className="space-y-4">
        <Field label={t('templates.manifest')}>
          {(ids) => (
            <textarea
              {...ids}
              rows={10}
              value={content}
              spellCheck={false}
              onChange={(e) => {
                setContent(e.target.value);
                preview.reset();
                convertEgg.reset();
              }}
              className="w-full rounded-md border border-border bg-bg px-3 py-2 font-mono text-xs"
            />
          )}
        </Field>
        {convertEgg.isError && <Alert>{errorMessage(t, convertEgg.error)}</Alert>}
        {conversion && (conversion.error || conversion.notes.length > 0) && (
          <EggNotesBox error={conversion.error ?? null} notes={conversion.notes} />
        )}
        {preview.isError && <Alert>{errorMessage(t, preview.error)}</Alert>}
        {importTemplate.isError && <Alert>{errorMessage(t, importTemplate.error)}</Alert>}
        {result && !result.valid && (
          <Alert>
            <p className="font-medium">{t('templates.invalid')}</p>
            <ul className="mt-2 list-disc pl-5 text-xs">
              {result.errors.map((error) => (
                <li key={`${error.path}:${error.message}`}>
                  <code>{error.path}</code>: {error.message}
                </li>
              ))}
            </ul>
          </Alert>
        )}
        {details && (
          <Card className="space-y-2 p-4 text-sm">
            <p className="font-medium">
              {details.template.name} <code className="text-muted">{details.template.key}</code>{' '}
              {details.template.version}
            </p>
            {result.alreadyImported && <p className="text-danger">{t('templates.alreadyImported')}</p>}
            {/* A version already registered is never imported: only how it differs from the registered copy, as information. */}
            {result.alreadyImported && result.previousVersion && (
              <p className="text-muted">
                {result.changedSections.length > 0
                  ? t('templates.duplicateDiffers', { sections: result.changedSections.join(', ') })
                  : t('templates.duplicateSame')}
              </p>
            )}
            {/* Which version new servers get depends on the node's platform: said for each one the import runs on. */}
            {!result.alreadyImported && result.platforms.length > 0 && (
              <ul className="list-disc pl-5">
                {result.platforms.map((offer) => {
                  const platform = platformName(offer.platform);
                  return (
                    <li key={offer.platform}>
                      {offer.offeredNow === null
                        ? t('templates.platformFirst', { platform })
                        : offer.becomesOffered
                          ? t('templates.platformReplaces', { platform, version: offer.offeredNow })
                          : t('templates.platformKeeps', { platform, version: offer.offeredNow })}
                    </li>
                  );
                })}
              </ul>
            )}
            {!result.alreadyImported && result.previousVersion && (
              <p>
                {t('templates.comparedWith', { version: result.previousVersion })}{' '}
                {result.changedSections.length > 0
                  ? t('templates.changed', { sections: result.changedSections.join(', ') })
                  : t('templates.unchanged')}
              </p>
            )}
            <dl className="grid grid-cols-[minmax(8rem,auto)_1fr] gap-x-4 gap-y-1">
              <dt className="text-muted">{t('templates.executable')}</dt>
              <dd>
                <code>{(details.capabilities.programs ?? [details.capabilities.executable]).join(', ')}</code>
              </dd>
              <dt className="text-muted">{t('templates.downloads')}</dt>
              <dd>
                {details.capabilities.downloads?.length ? details.capabilities.downloads.join(', ') : t('common.none')}
              </dd>
              <dt className="text-muted">{t('templates.steamApps')}</dt>
              <dd>
                {details.capabilities.steamAppIds.length > 0
                  ? details.capabilities.steamAppIds.join(', ')
                  : t('common.none')}
              </dd>
              <dt className="text-muted">{t('templates.addonSources')}</dt>
              <dd>
                {details.capabilities.addonSources?.length
                  ? details.capabilities.addonSources.join(', ')
                  : t('common.none')}
              </dd>
              <dt className="text-muted">{t('templates.configFiles')}</dt>
              <dd>
                {details.capabilities.configFiles.length > 0
                  ? details.capabilities.configFiles.join(', ')
                  : t('common.none')}
              </dd>
              <dt className="text-muted">{t('templates.commands')}</dt>
              <dd>
                {details.capabilities.commands?.length || details.capabilities.repeatedCommands?.length ? (
                  <ul>
                    {details.capabilities.commands?.map((command) => (
                      <li key={command}>
                        <code className="break-all">{command}</code>
                      </li>
                    ))}
                    {details.capabilities.repeatedCommands?.map((repeated) => (
                      <li key={`repeated:${repeated.command}`}>
                        <code className="break-all">{repeated.command}</code>{' '}
                        <span className="text-muted">
                          ({t('templates.repeatedCommand', { seconds: repeated.everySeconds })})
                        </span>
                      </li>
                    ))}
                  </ul>
                ) : (
                  t('common.none')
                )}
              </dd>
              {!!details.capabilities.privatePaths?.length && (
                <>
                  <dt className="text-muted">{t('templates.privatePaths')}</dt>
                  <dd>{details.capabilities.privatePaths.join(', ')}</dd>
                </>
              )}
              {!!details.capabilities.httpPorts?.length && (
                <>
                  <dt className="text-muted">{t('templates.httpPorts')}</dt>
                  <dd>{details.capabilities.httpPorts.join(', ')}</dd>
                </>
              )}
              <dt className="text-muted">{t('templates.ports')}</dt>
              <dd>
                {details.ports.length > 0
                  ? details.ports.map((p) => `${p.label} ${p.default}/${p.protocols.join('+')}`).join(', ')
                  : t('common.none')}
              </dd>
              <dt className="text-muted">{t('templates.variables')}</dt>
              <dd>{details.variables.map((v) => v.label).join(', ') || t('common.none')}</dd>
            </dl>
          </Card>
        )}
        {importTemplate.isSuccess && (
          <p role="status" className="text-sm text-success">
            {t('templates.imported')}
          </p>
        )}
        <div className="flex justify-end gap-2">
          <Button variant="secondary" onClick={onClose}>
            {importTemplate.isSuccess ? t('actions.close') : t('actions.cancel')}
          </Button>
          {!details && !importTemplate.isSuccess && (
            <Button
              variant="secondary"
              busy={convertEgg.isPending}
              disabled={content.trim() === ''}
              onClick={() =>
                convertEgg.mutate(content, {
                  onSuccess: (converted) => {
                    if (converted.content) {
                      setContent(converted.content);
                      preview.reset();
                    }
                  },
                })
              }
            >
              {t('templates.egg.convert')}
            </Button>
          )}
          {!details || result.alreadyImported || importTemplate.isSuccess ? (
            <Button
              busy={preview.isPending}
              disabled={content.trim() === '' || importTemplate.isSuccess}
              onClick={() => preview.mutate(content)}
            >
              {t('templates.check')}
            </Button>
          ) : (
            <Button busy={importTemplate.isPending} onClick={() => importTemplate.mutate(content)}>
              {t('templates.confirmImport')}
            </Button>
          )}
        </div>
      </div>
    </Dialog>
  );
}

/** What an egg's conversion left out or changed: the administrator reviews the draft with it before checking it. */
function EggNotesBox({ error, notes }: { error: string | null; notes: { code: string; subject?: string | null }[] }) {
  const { t } = useTranslation();
  const list = notes.length > 0 && (
    <ul className="mt-2 list-disc pl-5 text-xs">
      {notes.map((note, index) => (
        <li key={`${note.code}:${note.subject ?? ''}:${index}`}>
          {t(`templates.egg.notes.${note.code}`)}
          {note.subject && (
            <>
              {' '}
              <code className="break-all">{note.subject}</code>
            </>
          )}
        </li>
      ))}
    </ul>
  );
  return error ? (
    <Alert>
      <p className="font-medium">{t(`templates.egg.errors.${error}`)}</p>
      {list}
    </Alert>
  ) : (
    <div role="status">
      <Card className="p-4 text-sm">
        <p className="font-medium">{t('templates.egg.converted')}</p>
        {list}
      </Card>
    </div>
  );
}
