import { useMutation, useQuery, useQueryClient, type Query, type QueryClient } from '@tanstack/react-query';
import { api, unwrap, type Schemas } from '../../api/client';
import { invalidateAfterChange } from '../../lib/queries';
import { adminKeys } from '../admin/api';

export type ServerSummary = Schemas['ServerSummary'];
export type ServerDetails = Schemas['ServerDetails'];
export type OperationView = Schemas['OperationView'];
export type TemplateView = Schemas['TemplateView'];
export type TemplateDetails = Schemas['TemplateDetails'];
export type TemplateVariable = Schemas['TemplateVariable'];
export type ServerSettings = Schemas['ServerSettings'];

export const serverKeys = {
  all: ['servers'] as const,
  detail: (id: string) => ['servers', id] as const,
  settings: (id: string) => ['servers', id, 'settings'] as const,
  templates: ['templates'] as const,
  template: (id: string) => ['templates', id] as const,
};

/** Kept fresh by the live channel (useWatchServers), not by polling. */
export function useServers(enabled = true) {
  return useQuery({
    queryKey: serverKeys.all,
    queryFn: () => unwrap(api.GET('/api/v1/servers')),
    enabled,
  });
}

/** Kept fresh by the live channel (useWatchServers), not by polling. */
export function useServer(id: string) {
  return useQuery({
    queryKey: serverKeys.detail(id),
    queryFn: () => unwrap(api.GET('/api/v1/servers/{id}', { params: { path: { id } } })),
  });
}

/** Sends a line to the server's console (its output shows up in the console stream). */
export function useConsoleCommand() {
  return useMutation({
    mutationFn: ({ id, command }: { id: string; command: string }) =>
      unwrap(api.POST('/api/v1/servers/{id}/console', { params: { path: { id } }, body: { command } })),
  });
}

/** Scoped to the server, including its agent's capabilities and the caller's editable inputs. */
export function useGameOptions(id: string) {
  return useQuery({
    queryKey: [...serverKeys.detail(id), 'game-options'],
    queryFn: () => unwrap(api.GET('/api/v1/servers/{id}/game-options', { params: { path: { id } } })),
    staleTime: 0,
  });
}

export function useTemplates(enabled = true) {
  return useQuery({
    queryKey: serverKeys.templates,
    queryFn: () => unwrap(api.GET('/api/v1/templates')),
    enabled,
  });
}

/** Variables, ports and requirements of a game: what the creation form asks for. */
export function useTemplate(id: string | undefined) {
  return useQuery({
    queryKey: serverKeys.template(id ?? ''),
    queryFn: () => unwrap(api.GET('/api/v1/templates/{id}', { params: { path: { id: id ?? '' } } })),
    enabled: !!id,
  });
}

export function useServerSettings(id: string) {
  return useQuery({
    queryKey: serverKeys.settings(id),
    queryFn: () => unwrap(api.GET('/api/v1/servers/{id}/settings', { params: { path: { id } } })),
  });
}

/** A server's settings change only when someone saves them: refetching them would drop what an admin is editing. */
const notSettings = (query: Query) => query.queryKey[2] !== 'settings';

/**
 * Refreshes the server's page and everything under it (its backups, addons, schedules…) but its settings, as live
 * notices do (LiveProvider).
 */
export function invalidateServer(queryClient: QueryClient, id: string) {
  return queryClient.invalidateQueries({ queryKey: serverKeys.detail(id), predicate: notSettings });
}

/** Server changes show up in the list, the server page and the audit log (not in the settings: see invalidateServer). */
export function useServersChanged() {
  const queryClient = useQueryClient();
  return () =>
    invalidateAfterChange(
      queryClient,
      { queryKey: serverKeys.all, predicate: notSettings },
      { queryKey: adminKeys.audit },
    );
}

export function useCreateServer() {
  const changed = useServersChanged();
  return useMutation({
    mutationFn: (body: Schemas['CreateServerRequest']) => unwrap(api.POST('/api/v1/servers', { body })),
    onSuccess: changed,
  });
}

/** Changes the panel's display name and refreshes the list, detail and audit log. */
export function useRenameServer() {
  const changed = useServersChanged();
  return useMutation({
    mutationFn: ({ id, name }: { id: string; name: string }) =>
      unwrap(api.PUT('/api/v1/servers/{id}/name', { params: { path: { id } }, body: { name } })),
    onSuccess: changed,
  });
}

/** A new server like this one on a node of the user's choosing, with a copy of its files (copied after it installs). */
export function useCloneServer() {
  const changed = useServersChanged();
  return useMutation({
    mutationFn: ({ id, ...body }: { id: string } & Schemas['CloneServerRequest']) =>
      unwrap(api.POST('/api/v1/servers/{id}/clone', { params: { path: { id } }, body })),
    onSuccess: changed,
  });
}

/** Moves the stopped server to another node, as the same server, with its files (copied after it installs there). */
export function useTransferServer() {
  const changed = useServersChanged();
  return useMutation({
    mutationFn: ({ id, ...body }: { id: string } & Schemas['TransferServerRequest']) =>
      unwrap(api.POST('/api/v1/servers/{id}/transfer', { params: { path: { id } }, body })),
    onSuccess: changed,
  });
}

export type ServerCommand = 'start' | 'stop' | 'restart' | 'kill';

export function useServerCommand() {
  const changed = useServersChanged();
  return useMutation({
    mutationFn: ({ id, command }: { id: string; command: ServerCommand }) => {
      const options = { params: { path: { id } } };
      switch (command) {
        case 'start':
          return unwrap(api.POST('/api/v1/servers/{id}/start', options));
        case 'stop':
          return unwrap(api.POST('/api/v1/servers/{id}/stop', options));
        case 'restart':
          return unwrap(api.POST('/api/v1/servers/{id}/restart', options));
        case 'kill':
          return unwrap(api.POST('/api/v1/servers/{id}/kill', options));
      }
    },
    onSuccess: changed,
  });
}

export function useReinstallServer() {
  const changed = useServersChanged();
  return useMutation({
    mutationFn: (id: string) => unwrap(api.POST('/api/v1/servers/{id}/install', { params: { path: { id } } })),
    onSuccess: changed,
  });
}

export function useUpdateServerSettings() {
  const changed = useServersChanged();
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: ({ id, body }: { id: string; body: Schemas['UpdateServerSettingsRequest'] }) =>
      unwrap(api.PUT('/api/v1/servers/{id}/settings', { params: { path: { id } }, body })),
    onSuccess: (settings, { id }) => {
      queryClient.setQueryData(serverKeys.settings(id), settings);
      return changed();
    },
  });
}

/** Chooses the server's RCON password (1.0.29), or goes back to one its agent makes (null). */
export function useSetRconPassword() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: ({ id, password }: { id: string; password: string | null }) =>
      unwrap(api.PUT('/api/v1/servers/{id}/rcon-password', { params: { path: { id } }, body: { password } })),
    onSuccess: (settings, { id }) => queryClient.setQueryData(serverKeys.settings(id), settings),
  });
}

/** Moves a stopped server to a newer version of its game's template; it is installed again with it. */
export function useUpgradeTemplate() {
  const changed = useServersChanged();
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: ({ id, templateId }: { id: string; templateId: string }) =>
      unwrap(api.PUT('/api/v1/servers/{id}/template', { params: { path: { id } }, body: { templateId } })),
    // The new template can bring other variables.
    onSuccess: (_, { id }) =>
      Promise.all([changed(), queryClient.invalidateQueries({ queryKey: serverKeys.settings(id) })]),
  });
}

/**
 * Makes a stopped server another game, or its own again from nothing: its files are deleted and the game chosen is
 * installed with the values given (as at its creation).
 */
export function useChangeGame() {
  const changed = useServersChanged();
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: ({ id, ...body }: { id: string } & Schemas['ChangeGameRequest']) =>
      unwrap(api.POST('/api/v1/servers/{id}/game', { params: { path: { id } }, body })),
    // Another game: other variables, ports and tabs.
    onSuccess: (_, { id }) =>
      Promise.all([changed(), queryClient.invalidateQueries({ queryKey: serverKeys.settings(id) })]),
  });
}

/** Sets the server's CPU and memory caps (null removes one); a running server gets them at once. */
export function useSetServerLimits() {
  const changed = useServersChanged();
  return useMutation({
    mutationFn: ({ id, body }: { id: string; body: Schemas['ServerLimitsRequest'] }) =>
      unwrap(api.PUT('/api/v1/servers/{id}/limits', { params: { path: { id } }, body })),
    onSuccess: changed,
  });
}

export function useUpdateServerPorts() {
  const changed = useServersChanged();
  return useMutation({
    mutationFn: ({ id, ...body }: { id: string } & Schemas['UpdateServerPortsRequest']) =>
      unwrap(api.PUT('/api/v1/servers/{id}/ports', { params: { path: { id } }, body })),
    onSuccess: changed,
  });
}

export function useUpdateGame() {
  const changed = useServersChanged();
  return useMutation({
    mutationFn: ({ id, validate }: { id: string; validate: boolean }) =>
      unwrap(api.POST('/api/v1/servers/{id}/update', { params: { path: { id } }, body: { validate } })),
    onSuccess: changed,
  });
}

export function useCancelOperation() {
  const changed = useServersChanged();
  return useMutation({
    mutationFn: ({ id, operationId }: { id: string; operationId: string }) =>
      unwrap(
        api.POST('/api/v1/servers/{id}/operations/{operationId}/cancel', { params: { path: { id, operationId } } }),
      ),
    onSuccess: changed,
  });
}

export function useTemplatePreview() {
  return useMutation({
    mutationFn: (content: string) => unwrap(api.POST('/api/v1/templates/preview', { body: { content } })),
  });
}

/** An egg (Pterodactyl, Pelican) as a draft manifest; nothing is stored, the draft then goes through the preview. */
export function useConvertEgg() {
  return useMutation({
    mutationFn: (content: string) => unwrap(api.POST('/api/v1/templates/convert-egg', { body: { content } })),
  });
}

export function useImportTemplate() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: (content: string) => unwrap(api.POST('/api/v1/templates', { body: { content } })),
    onSuccess: () =>
      Promise.all([
        queryClient.invalidateQueries({ queryKey: serverKeys.templates }),
        queryClient.invalidateQueries({ queryKey: adminKeys.audit }),
      ]),
  });
}

export function useDeleteServer() {
  const changed = useServersChanged();
  return useMutation({
    mutationFn: (id: string) => unwrap(api.DELETE('/api/v1/servers/{id}', { params: { path: { id } } })),
    onSuccess: changed,
  });
}

/** Suspends the server (1.0.24): it is stopped and only those who may suspend it reach it; `reason` is shown to its users. */
export function useSuspendServer() {
  const changed = useServersChanged();
  return useMutation({
    mutationFn: ({ id, reason }: { id: string; reason: string | null }) =>
      unwrap(api.POST('/api/v1/servers/{id}/suspend', { params: { path: { id } }, body: { reason } })),
    onSuccess: changed,
  });
}

export function useUnsuspendServer() {
  const changed = useServersChanged();
  return useMutation({
    mutationFn: (id: string) => unwrap(api.POST('/api/v1/servers/{id}/unsuspend', { params: { path: { id } } })),
    onSuccess: changed,
  });
}
