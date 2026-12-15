import { useMemo, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { useNavigate } from 'react-router';
import { Button, Spinner } from '../../components/ui/Button';
import { Dialog } from '../../components/ui/Dialog';
import { Alert } from '../../components/ui/Display';
import { Field, Input, Select } from '../../components/ui/Form';
import { errorMessage } from '../../lib/errors';
import { canOnNode, Permission } from '../../lib/permissions';
import { useCurrentUser } from '../auth/api';
import { useWatchNodes } from '../live/hooks';
import { useAllocations, useNodePortsInUse, useNodes } from '../nodes/api';
import { useCreateServer, useTemplate, useTemplates, type TemplateDetails, type TemplateVariable } from './api';
import { useGameText } from './gameText';
import { PortNumberFields } from './PortFields';
import {
  checkPorts,
  chosenPorts,
  parsePort,
  portsReady,
  suggestAllocations,
  suggestNumbers,
  type NodeAllocation,
  type PortInUse,
} from './portChoices';
import { newestFor, newestOfEachGame, runsOn } from './templateVersions';
import { VariableFields } from './VariableFields';
import { initialValue, useUnreadableNumbers, variableError, type VariableValues } from './variables';
import { own } from '../../lib/own';

const allSteps = ['basics', 'settings', 'ports'] as const;
type Step = (typeof allSteps)[number];

/**
 * What the game cannot be created without: a required value the template has none of its own for (an EULA to accept,
 * an admin password). Everything else (its name, map, slots, the game's options) starts as the template says and is
 * changed in the server's Settings tab once it exists.
 */
const neededToCreate = (variable: TemplateVariable) => variable.required && variable.default == null;

/**
 * Creating a server (docs/architecture/07): name, node and game; then what the game cannot do without, when it has
 * any; then its ports, which start on the game's own (or the next free ones): whoever manages the node types any
 * number, added to the node's allocations when it has none; others choose among its free allocations. The panel then
 * provisions and installs it, and the server's console shows the install. `templateId` starts it with that game
 * chosen (the Games page's cards).
 */
export function CreateServerDialog({
  onClose,
  templateId: initialTemplate,
}: {
  onClose: () => void;
  templateId?: string;
}) {
  const { t } = useTranslation();
  const navigate = useNavigate();
  const create = useCreateServer();
  const nodes = useNodes();
  // Nodes that connect or drop while the dialog is open come and go from the list.
  useWatchNodes();
  const templates = useTemplates();
  const [reachedStep, setReachedStep] = useState<Step>('basics');
  const [name, setName] = useState('');
  const [description, setDescription] = useState('');
  const [pickedNode, setPickedNode] = useState('');
  // The game chosen, by its key: null until the user picks (the card's game, if any, meanwhile), '' for none.
  const [pickedGame, setPickedGame] = useState<string | null>(null);
  const [values, setValues] = useState<VariableValues>({});
  // Null until the user changes one: the suggestion follows the node's allocations meanwhile.
  const [ports, setPorts] = useState<Record<string, string> | null>(null);
  const [showErrors, setShowErrors] = useState(false);
  // The template the settings and ports typed belong to ('' while nothing was typed): another version is not theirs.
  const [typedFor, setTypedFor] = useState('');
  // What happened to the form on its own (the node dropped, the game's version changed): said until the user acts.
  const [notice, setNotice] = useState<{ nodeLost: boolean; cleared: boolean } | null>(null);
  const unreadable = useUnreadableNumbers();
  const me = useCurrentUser();
  // A game runs only on the platforms its template names (a Windows game on no Linux node), and its versions may differ
  // in them. The user chooses a game, not a version: the server is made from the newest version that runs on its node
  // (the newest of all while no node is chosen), so what the form shows is always what will be created, in any order.
  const initialGame = templates.data?.find((option) => option.id === initialTemplate)?.key;
  const gameKey = pickedGame ?? initialGame ?? '';
  const gameVersions = (templates.data ?? []).filter((option) => option.key === gameKey);
  // The nodes listed include those the user only sees: they may create servers on some of them. Once a game is chosen
  // only nodes some version of it runs on are offered.
  const connected =
    nodes.data?.filter(
      (node) =>
        node.connected &&
        (gameVersions.length === 0 || gameVersions.some((version) => runsOn(version, node.platform))) &&
        canOnNode(me, node.id, Permission.ServerCreate),
    ) ?? [];
  // A node that is gone from the list (it dropped) is not chosen any longer: nothing hidden stays selected.
  const chosenNode = connected.find((node) => node.id === pickedNode);
  const nodeId = chosenNode?.id ?? '';
  const chosenVersion = newestFor(gameVersions, chosenNode?.platform);
  const newestVersion = newestFor(gameVersions);
  // Until the templates arrive, the card's own template (its details load meanwhile).
  const templateId = chosenVersion?.id ?? (pickedGame === null && !templates.data ? (initialTemplate ?? '') : '');
  const template = useTemplate(templateId || undefined);
  const allocations = useAllocations(nodeId || undefined);
  // The game's labels in the reader's language (the template's own English for an imported game).
  const gameText = useGameText(template.data?.template.key);
  const details = useMemo(
    () =>
      template.data && {
        ...template.data,
        variables: gameText.variables(template.data.variables),
        ports: gameText.ports(template.data.ports),
      },
    [template.data, gameText],
  );
  // Whoever manages the node types port numbers (added to its allocations when missing); others choose allocations.
  const canAddPorts = nodeId !== '' && canOnNode(me, nodeId, Permission.NodeManage);
  const nodeAllocations: NodeAllocation[] = useMemo(() => allocations.data ?? [], [allocations.data]);
  // The ports other programs hold on the node's machine: the numbers proposed skip them.
  const portsInUse = useNodePortsInUse(nodeId || undefined, canAddPorts);
  const inUse = useMemo(() => portsInUse.data?.ports ?? [], [portsInUse.data]);
  const suggested = useMemo(
    () =>
      !details
        ? {}
        : canAddPorts
          ? suggestNumbers(details.ports, nodeAllocations, inUse)
          : suggestAllocations(details.ports, nodeAllocations),
    [details, canAddPorts, nodeAllocations, inUse],
  );
  const portValues = ports ?? suggested;

  // The game and the node are chosen together: the version they resolve to may change with either, and what was
  // typed for another version (its settings, its ports) does not carry over.
  const choose = (game: string, node: string) => {
    const platform = nodes.data?.find((option) => option.id === node)?.platform;
    const next =
      newestFor(
        (templates.data ?? []).filter((option) => option.key === game),
        platform,
      )?.id ?? '';
    setPickedGame(game);
    setPickedNode(node);
    setNotice(null);
    if (next !== templateId || node !== nodeId) {
      setPorts(null);
    }
    if (next !== templateId) {
      setValues({});
      unreadable.reset();
      setTypedFor('');
    }
  };

  // What the user typed is for one node and one version: when either changes without the user choosing (the node dropped,
  // a newer version was imported), it is cleared, said, and the user chooses again; never sent for another version.
  const typed = Object.keys(values).length > 0 || ports !== null;
  if (pickedNode !== '' && nodes.data && !chosenNode) {
    // The node is gone from the list (it disconnected): the form goes back to where nodes are chosen. The version that
    // the typed values were for is not known any more, so they go too.
    setPickedNode('');
    setPorts(null);
    setValues({});
    unreadable.reset();
    setTypedFor('');
    setNotice({ nodeLost: true, cleared: typed });
    setReachedStep('basics');
    setShowErrors(false);
  } else if (typedFor !== '' && templateId !== '' && typedFor !== templateId) {
    setPorts(null);
    setValues({});
    unreadable.reset();
    setTypedFor('');
    setNotice({ nodeLost: false, cleared: typed });
  }
  const typeValue = (key: string, value: string) => {
    setValues((current) => ({ ...current, [key]: value }));
    setTypedFor(templateId);
  };
  const typePort = (port: string, value: string) => {
    setPorts({ ...portValues, [port]: value });
    setTypedFor(templateId);
  };

  const valueOf = (variable: TemplateVariable) => own(values, variable.key) ?? initialValue(variable);
  const needed = useMemo(() => (details?.variables ?? []).filter(neededToCreate), [details]);
  const steps = allSteps.filter((s) => s !== 'settings' || needed.length > 0);
  // The step shown is always one of the wizard's: when the game's version changes under the form and the one now chosen
  // needs no settings, the settings step is gone and the form is at the first step (the indicator and Next follow it).
  const step = steps.includes(reachedStep) ? reachedStep : 'basics';
  if (step !== reachedStep && details?.template.id === templateId) {
    // Settled only once the new version's details are in: while they load, the steps are not known yet.
    setReachedStep(step);
    setShowErrors(false);
  }
  const basicsErrors = {
    name: name.trim() === '' ? 'validation.required' : name.trim().length > 64 ? 'validation.tooLong' : null,
    node: nodeId === '' ? 'validation.required' : null,
    template: templateId === '' ? 'validation.required' : null,
    description: description.trim().length > 512 ? 'validation.tooLong' : null,
  };
  const settingsErrors = Object.fromEntries(
    needed.map((v) => [v.key, variableError(v, valueOf(v), false, unreadable.keys.has(v.key))]),
  ) as Record<string, string | null>;
  const portsValid =
    !!details &&
    (canAddPorts
      ? portsReady(checkPorts(details.ports, portValues, nodeAllocations, true, undefined, inUse))
      : chosenPorts(details.ports).every((port) => !port.required || (own(portValues, port.name) ?? '') !== ''));
  // A server is made with a node that is there now and the version that runs on it: the details the next steps and the
  // request use are those of the version this node resolves to, not of one left from another choice.
  const versionFitsNode =
    !!chosenNode &&
    !!chosenVersion &&
    runsOn(chosenVersion, chosenNode.platform) &&
    details?.template.id === chosenVersion.id &&
    chosenVersion.id === templateId;
  const stepValid = (current: Step) =>
    current === 'basics'
      ? Object.values(basicsErrors).every((e) => e === null) && !!details && versionFitsNode
      : current === 'settings'
        ? Object.values(settingsErrors).every((e) => e === null)
        : portsValid;

  const next = () => {
    if (!stepValid(step)) {
      setShowErrors(true);
      return;
    }
    setShowErrors(false);
    setNotice(null);
    setReachedStep(steps[steps.indexOf(step) + 1] ?? step);
  };

  const submit = () => {
    // Every step is checked, not only the last: the first that is not valid is shown, with what is missing.
    const invalid = steps.find((s) => !stepValid(s));
    if (!details || invalid) {
      if (invalid) {
        setReachedStep(invalid);
      }
      setShowErrors(true);
      return;
    }
    // Only what was asked for: the rest stays as the template says (a later default applies on reinstall).
    const variables = Object.fromEntries(
      needed.filter((v) => valueOf(v) !== '' && valueOf(v) !== initialValue(v)).map((v) => [v.key, valueOf(v)]),
    );
    // Numbers for whoever manages the node (null: an optional port off), allocations for the others.
    const portChoice = canAddPorts
      ? {
          portNumbers: Object.fromEntries(
            chosenPorts(details.ports).map((port) => [port.name, parsePort(own(portValues, port.name) ?? '')]),
          ),
        }
      : {
          ports: Object.fromEntries(
            chosenPorts(details.ports)
              .map((port) => [port.name, own(portValues, port.name) ?? ''] as const)
              .filter(([, value]) => value !== ''),
          ),
        };
    create.mutate(
      { name: name.trim(), description: description.trim() || null, nodeId, templateId, variables, ...portChoice },
      // To its console, which shows the install as it runs (the overview for whoever may not see the console).
      { onSuccess: (created) => void navigate(`/servers/${created.server.id}?tab=console`) },
    );
  };

  return (
    <Dialog open onOpenChange={(open) => !open && onClose()} title={t('servers.create')} size="lg">
      <ol className="mb-6 flex gap-2 text-xs" aria-label={t('servers.wizard.steps')}>
        {steps.map((s, index) => (
          <li
            key={s}
            aria-current={s === step ? 'step' : undefined}
            className={`flex-1 rounded-md border px-2 py-1.5 ${s === step ? 'border-accent text-accent' : 'border-border text-muted'}`}
          >
            {index + 1}. {t(`servers.wizard.${s}`)}
          </li>
        ))}
      </ol>
      <div className="space-y-4">
        {create.isError && <Alert>{errorMessage(t, create.error)}</Alert>}
        {(nodes.isError || templates.isError) && <Alert>{errorMessage(t, nodes.error ?? templates.error)}</Alert>}
        {notice && (notice.nodeLost || notice.cleared) && (
          <Alert>
            {notice.nodeLost && <p>{t('servers.wizard.nodeLost')}</p>}
            {notice.cleared && <p>{t('servers.wizard.inputsCleared')}</p>}
          </Alert>
        )}

        {step === 'basics' && (
          <>
            <Field label={t('servers.name')} error={showErrors && basicsErrors.name ? t(basicsErrors.name) : undefined}>
              {(ids) => <Input {...ids} value={name} onChange={(e) => setName(e.target.value)} autoComplete="off" />}
            </Field>
            <Field
              label={t('servers.node')}
              hint={t('servers.nodeHint')}
              error={showErrors && basicsErrors.node ? t(basicsErrors.node) : undefined}
            >
              {(ids) => (
                <Select {...ids} value={nodeId} onChange={(e) => choose(gameKey, e.target.value)}>
                  <option value="">{t('servers.chooseNode')}</option>
                  {connected.map((node) => (
                    <option key={node.id} value={node.id}>
                      {node.name}
                    </option>
                  ))}
                </Select>
              )}
            </Field>
            <Field
              label={t('servers.game')}
              error={showErrors && basicsErrors.template ? t(basicsErrors.template) : undefined}
            >
              {(ids) => (
                <Select {...ids} value={gameKey} onChange={(e) => choose(e.target.value, nodeId)}>
                  <option value="">{t('servers.chooseGame')}</option>
                  {/* One entry per game, by its name alone: a template's version read as the game's. Two games of
                      one name (imported under another key) say which template they are. Once a node is chosen, only
                      games with a version for its platform, shown at that version. */}
                  {newestOfEachGame(
                    (templates.data ?? []).filter((option) => !chosenNode || runsOn(option, chosenNode.platform)),
                  ).map((option, _, all) => (
                    <option key={option.key} value={option.key}>
                      {all.some((other) => other.id !== option.id && other.name === option.name)
                        ? t('servers.gameWithTemplateVersion', { name: option.name, version: option.version })
                        : option.name}
                    </option>
                  ))}
                </Select>
              )}
            </Field>
            {chosenNode && chosenVersion && newestVersion && chosenVersion.id !== newestVersion.id && (
              <p role="status" className="text-xs text-muted">
                {t('servers.versionForNode', {
                  name: chosenVersion.name,
                  version: chosenVersion.version,
                  node: chosenNode.name,
                })}
              </p>
            )}
            {template.isPending && templateId && <Spinner label={t('common.loading')} />}
            {/* Without the game's details there is no next step: say why, and let the user ask again. */}
            {template.isError && (
              <Alert>
                <p>{errorMessage(t, template.error)}</p>
                <Button
                  variant="secondary"
                  size="sm"
                  className="mt-2"
                  busy={template.isFetching}
                  onClick={() => void template.refetch()}
                >
                  {t('actions.retry')}
                </Button>
              </Alert>
            )}
            {details && <Requirements details={details} />}
            <Field
              label={t('servers.descriptionLabel')}
              error={showErrors && basicsErrors.description ? t(basicsErrors.description) : undefined}
            >
              {(ids) => (
                <Input
                  {...ids}
                  value={description}
                  onChange={(e) => setDescription(e.target.value)}
                  autoComplete="off"
                />
              )}
            </Field>
          </>
        )}

        {step === 'settings' && details && (
          <>
            <p className="text-sm text-muted">{t('servers.wizard.neededHint')}</p>
            <VariableFields
              variables={needed}
              values={Object.fromEntries(needed.map((v) => [v.key, valueOf(v)]))}
              onChange={typeValue}
              errors={showErrors ? settingsErrors : undefined}
              onUnreadable={unreadable.mark}
            />
          </>
        )}

        {step === 'ports' && details && (
          <PortsStep
            details={details}
            canAdd={canAddPorts}
            allocations={nodeAllocations}
            inUse={inUse}
            loading={allocations.isPending || (canAddPorts && portsInUse.isPending)}
            error={allocations.error}
            ports={portValues}
            showErrors={showErrors}
            onChange={typePort}
          />
        )}
        {step === 'ports' && details && details.variables.length > needed.length && (
          <p className="rounded-md border border-border bg-bg px-3 py-2 text-xs text-muted">
            {t('servers.wizard.settingsLater')}
          </p>
        )}

        <div className="flex justify-between gap-2 pt-2">
          <Button
            variant="secondary"
            onClick={() => (step === 'basics' ? onClose() : setReachedStep(steps[steps.indexOf(step) - 1] ?? 'basics'))}
          >
            {step === 'basics' ? t('actions.cancel') : t('servers.wizard.back')}
          </Button>
          {step === 'ports' ? (
            <Button busy={create.isPending} onClick={submit}>
              {t('actions.create')}
            </Button>
          ) : (
            // The next steps come from the chosen game's details: wait for them instead of ignoring the click.
            <Button onClick={next} busy={!!templateId && template.isPending}>
              {t('servers.wizard.next')}
            </Button>
          )}
        </div>
      </div>
    </Dialog>
  );
}

function Requirements({ details }: { details: TemplateDetails }) {
  const { t } = useTranslation();
  if (details.minDiskGb == null && details.minMemoryMb == null) {
    return null;
  }
  return (
    <p className="rounded-md border border-border bg-bg px-3 py-2 text-xs text-muted">
      {t('servers.wizard.requirements', {
        disk: details.minDiskGb ?? '—',
        memory: details.minMemoryMb != null ? Math.round(details.minMemoryMb / 1024) : '—',
      })}
    </p>
  );
}

interface PortsStepProps {
  details: TemplateDetails;
  canAdd: boolean;
  allocations: NodeAllocation[];
  inUse: PortInUse[];
  loading: boolean;
  error: Error | null;
  ports: Record<string, string>;
  showErrors: boolean;
  onChange: (port: string, value: string) => void;
}

function PortsStep({
  details,
  canAdd,
  allocations,
  inUse,
  loading,
  error,
  ports,
  showErrors,
  onChange,
}: PortsStepProps) {
  const { t } = useTranslation();
  if (details.ports.length === 0) {
    return <p className="text-sm text-muted">{t('servers.wizard.noPorts')}</p>;
  }
  if (error) {
    return <Alert>{errorMessage(t, error)}</Alert>;
  }
  if (loading) {
    return <Spinner label={t('common.loading')} />;
  }
  if (canAdd) {
    return (
      <PortNumberFields
        ports={details.ports}
        values={ports}
        onChange={onChange}
        allocations={allocations}
        inUse={inUse}
      />
    );
  }

  const free = allocations.filter((a) => !a.inUse);
  return (
    <div className="space-y-4">
      <p className="text-sm text-muted">{t('servers.ports.fromAllocations')}</p>
      {free.length === 0 && <Alert>{t('servers.wizard.noAllocations')}</Alert>}
      {details.ports.map((port) =>
        port.follows ? (
          <p key={port.name} className="text-sm">
            <span className="font-medium">{port.label}</span>{' '}
            <span className="text-muted">
              {t('servers.wizard.followsPort', {
                port: details.ports.find((p) => p.name === port.follows)?.label ?? port.follows,
                offset: port.offset ?? 1,
              })}
            </span>
          </p>
        ) : (
          <Field
            key={port.name}
            label={port.required ? `${port.label} *` : port.label}
            error={
              showErrors && port.required && (own(ports, port.name) ?? '') === '' ? t('validation.required') : undefined
            }
            hint={[
              port.description,
              t('servers.wizard.portDefault', {
                port: port.default,
                protocols: port.protocols.join('/').toUpperCase(),
              }),
            ]
              .filter(Boolean)
              .join(' ')}
          >
            {(ids) => (
              <Select
                {...ids}
                value={own(ports, port.name) ?? ''}
                onChange={(e) => onChange(port.name, e.target.value)}
              >
                <option value="">{port.required ? '—' : t('servers.wizard.noPort')}</option>
                {free.map((allocation) => (
                  <option key={allocation.id} value={allocation.id}>
                    {allocation.ipAddress}:{allocation.port}
                  </option>
                ))}
              </Select>
            )}
          </Field>
        ),
      )}
    </div>
  );
}
