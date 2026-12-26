using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Pulsar.Application.Abstractions;
using Pulsar.Application.Access;
using Pulsar.Application.Audit;
using Pulsar.Application.Nodes;
using Pulsar.Contracts;
using Pulsar.Domain.Access;
using Pulsar.Domain.Audit;
using Pulsar.Domain.Common;
using Pulsar.Domain.Databases;
using Pulsar.Domain.Nodes;
using Pulsar.Domain.Scheduling;
using Pulsar.Domain.Servers;
using Pulsar.Manifests;

namespace Pulsar.Application.Servers;

public sealed record OperationView(
    Guid Id,
    OperationType Type,
    OperationStatus Status,
    string? Stage,
    decimal? Percent,
    string? ErrorCode,
    string? ErrorMessage,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt,
    bool Cancellable,
    bool CancelRequested);

public sealed record ServerSummary(
    Guid Id,
    string ShortId,
    string Name,
    Guid NodeId,
    string NodeName,
    bool NodeConnected,
    Guid TemplateId,
    string TemplateName,
    InstallState InstallState,
    ServerRuntimeState RuntimeState,
    DesiredState DesiredState,
    ServerStateReason? LastStateReason,
    int? LastExitCode,
    DateTimeOffset? LastStartedAt,
    DateTimeOffset? LastStoppedAt,
    OperationView? ActiveOperation,
    DateTimeOffset CreatedAt,
    string TemplateKey,
    ServerAddressView? GameAddress,
    bool GameUpdateAvailable = false,
    ServerSuspensionView? Suspension = null,
    Guid? OwnerId = null,
    string? ExternalId = null);

/// <summary>The server is suspended (Pulsar 1.0.24): since when, and why when someone said.</summary>
public sealed record ServerSuspensionView(DateTimeOffset At, string? Reason);

/// <summary>
/// A server a user creates within their quota (Pulsar 1.0.24): <paramref name="Owner"/>'s, with these caps;
/// <paramref name="WithinQuota"/> checks it fits once the user's row is locked.
/// </summary>
public sealed record OwnedServer(UserId Owner, int CpuPercent, int MemoryMb, Func<CancellationToken, Task<Result>> WithinQuota);

/// <summary>Where players connect: the allocation of the server's <c>game</c> port (0.0.0.0 when it listens on every address).</summary>
public sealed record ServerAddressView(string IpAddress, int Port);

/// <summary>A manifest port of the server and the allocation it has (none for an unassigned optional port).</summary>
/// <param name="Follows">The port this one comes with: it is not chosen on its own.</param>
/// <param name="Offset">How far above the port it follows it is.</param>
/// <param name="Default">The game's usual port; Protocols and Description as the template says.</param>
public sealed record ServerPortView(string Name, string Label, bool Required, Guid? AllocationId, string? IpAddress, int? Port, string? Follows = null,
    int? Offset = null, int Default = 0, IReadOnlyList<PortProtocol>? Protocols = null, string? Description = null);

public sealed record ServerDetails(
    ServerSummary Server,
    string? Description,
    bool AutoStart,
    bool RestartOnCrash,
    string TemplateKey,
    string TemplateVersion,
    bool CanUpdate,
    IReadOnlyList<ServerPortView> Ports,
    IReadOnlyList<OperationView> RecentOperations,
    ServerLimitsView Limits,
    TemplateUpgradeView? TemplateUpgrade = null,
    bool HasAddons = false,
    ServerSteamView? Steam = null,
    bool HasMods = false,
    string? GameVersion = null,
    ServerPlayersView? Players = null,
    ServerCopyView? Copy = null);

/// <summary>
/// The last copy of files into this server (Pulsar 1.0.16): a clone's, from which visible server, or a
/// transfer's, to which node; and how it goes.
/// </summary>
/// <param name="Transfer">A move of this server to another node, rather than a clone's copy.</param>
public sealed record ServerCopyView(Guid? SourceId, string? SourceName, Domain.Scheduling.SequenceStatus Status, string? ErrorCode, string? Message,
    bool Transfer = false, string? TargetNodeName = null);

/// <summary>The Steam account a server's SteamCMD signs in with (Phase 13).</summary>
/// <param name="Required">Its game's dedicated server can only be downloaded with an account.</param>
/// <param name="AccountId">Null: anonymous.</param>
public sealed record ServerSteamView(bool Required, Guid? AccountId, string? AccountName);

/// <summary>The newest version of the server's game template, when it is newer than the one the server runs.</summary>
public sealed record TemplateUpgradeView(Guid TemplateId, string Version);

/// <summary>Caps on the server's CPU (share of its node, %) and memory (MiB); null fields are not capped.</summary>
/// <param name="Databases">How many MySQL/MariaDB databases the server may have.</param>
public sealed record ServerLimitsView(int? CpuPercent, int? MemoryMb, int Databases);

/// <summary>A variable of the server: its definition and value. Secret values are never returned, only whether one is set.</summary>
public sealed record ServerVariableView(TemplateVariable Definition, string? Value, bool HasValue);

/// <summary>The server's startup settings (docs/architecture/05): variables, extra arguments and restart policy.</summary>
/// <param name="HasRcon">The game has an RCON console, so an RCON password (1.0.29).</param>
/// <param name="RconPasswordChosen">An RCON password was chosen for it (never returned); otherwise its agent makes one.</param>
public sealed record ServerSettings(
    IReadOnlyList<ServerVariableView> Variables,
    IReadOnlyList<string> ExtraArguments,
    bool AllowExtraArguments,
    bool AutoStart,
    bool RestartOnCrash,
    bool HasRcon = false,
    bool RconPasswordChosen = false);

/// <summary>Servers for the REST API (docs/architecture/05): queries, lifecycle commands and their operations.</summary>
public sealed partial class ServerManagement(
    IPulsarDbContext db,
    IAgentConnections connections,
    AgentSessionStore sessions,
    TemplateCatalog templates,
    ServerSpecs specs,
    ServerOperations operations,
    SteamAccounts steamAccounts,
    SteamGuardCodes guardCodes,
    OperationProgressCache progress,
    IPermissionEvaluator permissions,
    VisibleResources visible,
    IAuditLog audit,
    IRequestContext request,
    IRowLocks locks,
    CommandTurns<ServerId> specTurns,
    TimeProvider clock,
    ILogger<ServerManagement> logger)
{
    private const int RecentOperations = 10;

    /// <summary>The manifest port players connect to, by the manifests' convention.</summary>
    private const string GamePortName = "game";

    /// <param name="externalId">
    /// Only the server another system calls so (1.0.24), among those whose id the caller sees: one who does not would
    /// otherwise learn it by trying.
    /// </param>
    public async Task<IReadOnlyList<ServerSummary>> ListAsync(Guid? nodeId, CancellationToken cancellationToken, string? externalId = null)
    {
        var query = db.Servers.AsNoTracking();
        if (nodeId is { } node)
        {
            query = query.Where(s => s.NodeId == new NodeId(node));
        }

        if (externalId is not null)
        {
            query = query.Where(s => s.ExternalId == externalId);
        }

        var servers = await query.OrderBy(s => s.Name).ToListAsync(cancellationToken);
        if (await visible.ServersAsync(cancellationToken) is { } sees)
        {
            servers = [.. servers.Where(s => sees(s.Id, s.NodeId))];
        }

        if (externalId is not null)
        {
            var hosts = await HostsAsync(cancellationToken);
            servers = [.. servers.Where(hosts)];
        }

        return await SummariesAsync(servers, cancellationToken);
    }

    public async Task<Result<ServerDetails>> GetAsync(ServerId id, CancellationToken cancellationToken)
    {
        var server = await db.Servers.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        return server is null ? ServerErrors.NotFound : await DetailsAsync(server, cancellationToken);
    }

    /// <summary>
    /// Creates the server and starts provisioning it on its node (directory, Windows account), followed by its install.
    /// The node must be connected: there is nothing useful to create on a node that cannot hear about it.
    /// </summary>
    /// <param name="ports">Allocation per port; a required port left out gets a free one.</param>
    /// <param name="portNumbers">Port number per port, the other way to choose one (see <see cref="ResolvePortsAsync"/>).</param>
    /// <param name="owned">A server a user creates within their quota (1.0.24): theirs, with these caps, checked by the quota.</param>
    public async Task<Result<ServerDetails>> CreateAsync(NodeId nodeId, Guid templateId, string name, string? description,
        IReadOnlyDictionary<string, string?>? variables, IReadOnlyDictionary<string, Guid?>? ports, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, int?>? portNumbers = null, OwnedServer? owned = null, string? externalId = null)
    {
        if (externalId is not null && !ExternalIds.IsValid(externalId))
        {
            return ExternalIds.Invalid;
        }

        if (!await db.Nodes.AnyAsync(n => n.Id == nodeId, cancellationToken))
        {
            return NodeErrors.NotFound;
        }

        if (owned is null && request.UserId is { } user)
        {
            var granted = await permissions.GetAsync(user, cancellationToken);
            if (!granted.Has(Permissions.Server.Create, AccessTarget.ForNode(nodeId)))
            {
                // A node the user cannot see is one that does not exist, for them.
                return ResourceVisibility.Node.Any(p => granted.Has(p, AccessTarget.ForNode(nodeId))) ? ServerErrors.CreateForbidden : NodeErrors.NotFound;
            }
        }

        // Told only to whoever may create the server: another system's id of a server says nothing to the rest.
        if (externalId is not null && await db.Servers.AnyAsync(s => s.ExternalId == externalId, cancellationToken))
        {
            return ServerErrors.ExternalIdTaken;
        }

        var template = await templates.FindOfferedAsync(templateId, cancellationToken);
        if (template is null)
        {
            return ServerErrors.TemplateNotFound;
        }

        if (Connection(nodeId) is not { } connection)
        {
            return NodeErrors.NotConnected;
        }

        if (template.Key == ManifestValidator.TestGameKey && !connection.Capabilities.Contains(AgentCapabilities.TestGame, StringComparer.Ordinal))
        {
            return ServerErrors.TemplateUnsupported;
        }

        string shortId;
        do
        {
            shortId = Server.NewShortId();
        }
        while (await db.Servers.AnyAsync(s => s.ShortId == shortId, cancellationToken));

        var now = clock.GetUtcNow();
        var created = Server.Create(nodeId, template.Id, name, description, shortId, now);
        if (!created.IsSuccess)
        {
            return created.Error!;
        }

        var server = created.Value;
        var manifest = ServerSpecs.Parse(template);
        var platform = await specs.PlatformOfAsync(nodeId, cancellationToken);
        if (!manifest.RunsOn(platform))
        {
            return ServerErrors.PlatformUnsupported;
        }

        if (!AgentReads(connection, manifest, platform))
        {
            return ServerErrors.TemplateUnsupported;
        }

        // Whoever can create a server sets its first values, protected variables included.
        var configured = specs.SetVariables(server, manifest, variables ?? new Dictionary<string, string?>(), canEditProtected: true, request.UserId, now);
        if (!configured.IsSuccess)
        {
            return configured.Error!;
        }

        server.SetExternalId(externalId, now);
        if (owned is not null)
        {
            // Its caps are what the quota counts: a node that cannot enforce them gets no server of a quota.
            if (!Announces(connection, AgentCapabilities.Limits))
            {
                return ServerErrors.LimitsUnsupported;
            }

            var capped = server.SetLimits(owned.CpuPercent, owned.MemoryMb, now);
            if (!capped.IsSuccess)
            {
                return capped.Error!;
            }

            server.OwnedBy(owned.Owner, now);
        }

        db.Servers.Add(server);
        await using var transaction = portNumbers is { Count: > 0 } || owned is not null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        if (owned is not null)
        {
            // The user's servers are counted with their row locked: two creations at once cannot both take the last place.
            await locks.LockUserAsync(owned.Owner, cancellationToken);
            var fits = await owned.WithinQuota(cancellationToken);
            if (!fits.IsSuccess)
            {
                return fits.Error!;
            }
        }

        var resolved = await ResolvePortsAsync(server, manifest, ports, portNumbers, cancellationToken);
        if (!resolved.IsSuccess)
        {
            return resolved.Error!;
        }

        var assigned = await specs.AssignPortsAsync(server, manifest, resolved.Value.Ports, cancellationToken);
        if (!assigned.IsSuccess)
        {
            return assigned.Error!;
        }

        var valid = await specs.CheckAsync(server, manifest, [.. db.NodeAllocations.Local.Where(a => a.ServerId == server.Id && a.NodeId == server.NodeId)], cancellationToken: cancellationToken);
        if (!valid.IsSuccess)
        {
            return valid.Error!;
        }

        audit.Record(AuditActions.Server.Created, metadata: new { server.Name, template = $"{template.Key}@{template.Version}", owner = owned?.Owner.Value })
            .WithServer(server.Id, nodeId);
        RecordAddedAllocations(server, resolved.Value.Added);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken);
            }
        }
        catch (DbUpdateException)
        {
            // An allocation was taken by another server meanwhile (version check or unique index), or its external id.
            return externalId is not null && await db.Servers.AsNoTracking().AnyAsync(s => s.ExternalId == externalId, CancellationToken.None)
                ? ServerErrors.ExternalIdTaken
                : ServerErrors.AllocationUnavailable;
        }

        if (owned is not null)
        {
            permissions.Invalidate(owned.Owner); // theirs from now on
        }

        await RunOperationAsync(server, OperationType.ServerProvision,
            new ProvisionServerCommand(server.Id.Value, await specs.BuildAsync(server, template, cancellationToken)), request.UserId, OperationRequester.User,
            cancellationToken);
        return await DetailsAsync(server, cancellationToken);
    }

    /// <summary>Provisions and installs again (repairs a failed install; Phase 4 adds game updates).</summary>
    /// <param name="steamGuardCode">The code Steam asked for when the last install signed in (Phase 13).</param>
    public async Task<Result<ServerDetails>> ReinstallAsync(ServerId id, CancellationToken cancellationToken, string? steamGuardCode = null)
    {
        var code = SteamAccounts.GuardCode(steamGuardCode);
        if (!code.IsSuccess)
        {
            return code.Error!;
        }

        var server = await db.Servers.Include(s => s.Variables).SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (server is null)
        {
            return ServerErrors.NotFound;
        }

        if (await TransferringAsync(server.Id, cancellationToken))
        {
            return ServerErrors.Transferring;
        }

        if (Connection(server.NodeId) is null)
        {
            return NodeErrors.NotConnected;
        }

        if (server.RuntimeState is not (ServerRuntimeState.Offline or ServerRuntimeState.Crashed))
        {
            return ServerErrors.MustBeStopped;
        }

        // An agent that would ignore the game's database would start it on its own files (1.0.37).
        if (server.GameDatabaseId is not null && !Announces(Connection(server.NodeId), AgentCapabilities.GameDatabase))
        {
            return ServerErrors.GameDatabaseUnsupported;
        }

        var template = await db.GameTemplates.AsNoTracking().SingleAsync(t => t.Id == server.TemplateId, cancellationToken);
        // The install follows the provisioning: what it would refuse is refused now, while someone is there to read it.
        if (await steamAccounts.LoginForAsync(server, ServerSpecs.Parse(template), Connection(server.NodeId), null, cancellationToken) is { IsSuccess: false } login)
        {
            return login.Error!;
        }

        if (code.Value is { } guard)
        {
            guardCodes.Hold(server.Id, guard);
        }

        var result = await RunOperationAsync(server, OperationType.ServerProvision,
            new ProvisionServerCommand(server.Id.Value, await specs.BuildAsync(server, template, cancellationToken)), request.UserId,
            OperationRequester.User, cancellationToken);
        if (!result.IsSuccess)
        {
            guardCodes.Take(server.Id);
            return result.Error!;
        }

        audit.Record(AuditActions.Server.InstallRequested).WithServer(server.Id, server.NodeId);
        await db.SaveChangesAsync(cancellationToken);
        return await DetailsAsync(server, cancellationToken);
    }

    /// <summary>
    /// Moves a stopped server to a newer version of its game's template (docs/architecture/02, "Template upgrades"):
    /// its values are checked against the new version (values of removed variables are dropped, new required ports get
    /// an allocation), then the server is provisioned and installed again with it, its files kept.
    /// </summary>
    public async Task<Result<ServerDetails>> UpgradeTemplateAsync(ServerId id, Guid templateId, CancellationToken cancellationToken)
    {
        var upgraded = await UpgradeTemplateAsync(id, templateId, OperationRequester.User, attempt: 0, cancellationToken);
        return upgraded.IsSuccess ? await DetailsAsync(upgraded.Value.Server, cancellationToken) : upgraded.Error!;
    }

    /// <summary>
    /// <see cref="UpgradeTemplateAsync(ServerId, Guid, CancellationToken)"/> for the template updates' sequence (1.0.10):
    /// the provisioning it starts, whose install follows.
    /// </summary>
    /// <param name="recorded">Called with the operation's id just before the move is saved, with it: what follows it is saved with them.</param>
    public Task<Result<(Server Server, Operation Operation)>> RequestTemplateUpgradeAsync(ServerId id, Guid templateId, OperationRequester via,
        CancellationToken cancellationToken, Action<OperationId>? recorded = null) =>
        UpgradeTemplateAsync(id, templateId, via, attempt: 0, cancellationToken, recorded);

    /// <summary>
    /// Whether the server could move to the template now, but for being stopped: the move's own checks (its node reads the
    /// version, a Steam account if it needs one, the values and ports it would have), on a copy nothing saves. 1.0.10's
    /// template updates make it before they warn and stop anyone. Everything the context tracked is let go.
    /// </summary>
    public async Task<Result> RehearseTemplateUpgradeAsync(ServerId id, Guid templateId, CancellationToken cancellationToken)
    {
        try
        {
            var prepared = await PrepareTemplateUpgradeAsync(id, templateId, rehearsal: true, cancellationToken);
            return prepared.IsSuccess ? Result.Success() : prepared.Error!;
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    private async Task<Result<(Server Server, Operation Operation)>> UpgradeTemplateAsync(ServerId id, Guid templateId, OperationRequester via,
        int attempt, CancellationToken cancellationToken, Action<OperationId>? recorded = null)
    {
        var prepared = await PrepareTemplateUpgradeAsync(id, templateId, rehearsal: false, cancellationToken);
        if (!prepared.IsSuccess)
        {
            return prepared.Error!;
        }

        var (server, current, next) = prepared.Value;
        audit.Record(AuditActions.Server.TemplateChanged, metadata: new { key = next.Key, from = current.Version, to = next.Version })
            .WithServer(server.Id, server.NodeId);
        // The move is saved with its provisioning (and a sequence's step with both): never one without the other.
        var operation = Operation.Create(OperationType.ServerProvision, server.NodeId, server.Id, via == OperationRequester.User ? request.UserId : null,
            via, clock.GetUtcNow());
        var command = new ProvisionServerCommand(server.Id.Value, await specs.BuildAsync(server, next, cancellationToken));
        Result<Operation> run;
        try
        {
            run = await operations.RunAsync(server, operation, command, () => recorded?.Invoke(operation.Id), cancellationToken);
        }
        catch (DbUpdateConcurrencyException ex) when (attempt < 2 && ex.Entries.Any(e => e.Entity is Server))
        {
            // The agent reported a state change in between: upgrade the fresh row (its checks run again). A sequence acting
            // through this context stays tracked: it is saved after its step.
            foreach (var entry in db.ChangeTracker.Entries().Where(e => e.Entity is not ServerSequence).ToList())
            {
                entry.State = EntityState.Detached;
            }

            return await UpgradeTemplateAsync(id, templateId, via, attempt + 1, cancellationToken, recorded);
        }
        catch (DbUpdateException ex) when (ex is not DbUpdateConcurrencyException)
        {
            // An allocation was taken by another server meanwhile (version check or unique index).
            return ServerErrors.AllocationUnavailable;
        }

        return run.IsSuccess ? (server, run.Value) : run.Error!;
    }

    /// <summary>The move made on the tracked server (not saved): its checks, the template switched, its values and ports as the new version needs them.</summary>
    private async Task<Result<(Server Server, GameTemplate Current, GameTemplate Next)>> PrepareTemplateUpgradeAsync(ServerId id, Guid templateId,
        bool rehearsal, CancellationToken cancellationToken)
    {
        var server = await db.Servers.Include(s => s.Variables).SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (server is null)
        {
            return ServerErrors.NotFound;
        }

        if (await TransferringAsync(server.Id, cancellationToken))
        {
            return ServerErrors.Transferring;
        }

        if (Connection(server.NodeId) is null)
        {
            return NodeErrors.NotConnected;
        }

        var current = await db.GameTemplates.AsNoTracking().SingleAsync(t => t.Id == server.TemplateId, cancellationToken);
        if (await templates.FindOfferedAsync(templateId, cancellationToken) is not { } next)
        {
            return ServerErrors.TemplateNotFound;
        }

        var manifest = ServerSpecs.Parse(next);
        var platform = await specs.PlatformOfAsync(server.NodeId, cancellationToken);
        if (!manifest.RunsOn(platform))
        {
            return ServerErrors.PlatformUnsupported;
        }

        if (!AgentReads(Connection(server.NodeId), manifest, platform))
        {
            return ServerErrors.TemplateUnsupported;
        }

        if (await steamAccounts.LoginForAsync(server, manifest, Connection(server.NodeId), null, cancellationToken) is { IsSuccess: false } login)
        {
            return login.Error!;
        }

        var now = clock.GetUtcNow();
        var changed = server.ChangeTemplate(current, next, [.. manifest.VariableList.Select(v => v.Key)], now, rehearsal);
        if (!changed.IsSuccess)
        {
            return changed.Error!;
        }

        // A version that takes no database of its kind (1.0.37) runs the game on its own files: the database stays among the server's.
        if (server.GameDatabaseId is { } gameDatabase
            && manifest.Database?.Engine != await db.ServerDatabases.AsNoTracking().Where(d => d.Id == gameDatabase)
                .Join(db.DatabaseHosts.AsNoTracking(), d => d.HostId, h => h.Id, (d, h) => h.Engine).Select(e => e == DatabaseEngine.Postgres ? "postgres" : "mysql")
                .SingleAsync(cancellationToken))
        {
            server.SetGameDatabase(null, now);
        }

        // No new values: the stored ones (and the new version's defaults) must make a valid whole.
        var values = specs.SetVariables(server, manifest, new Dictionary<string, string?>(), canEditProtected: true, request.UserId, now);
        if (!values.IsSuccess)
        {
            return values.Error!;
        }

        var ports = await specs.AssignPortsAsync(server, manifest, requested: null, cancellationToken);
        if (!ports.IsSuccess)
        {
            return ports.Error!;
        }

        var valid = await specs.CheckAsync(server, manifest, [.. db.NodeAllocations.Local.Where(a => a.ServerId == server.Id && a.NodeId == server.NodeId)], cancellationToken: cancellationToken);
        return valid.IsSuccess ? (server, current, next) : valid.Error!;
    }

    /// <summary>The install that follows a successful provisioning (started by the panel itself).</summary>
    public async Task ContinueInstallAsync(ServerId id, UserId? requestedBy, CancellationToken cancellationToken)
    {
        // Taken once: a try made again still has the code.
        var guardCode = guardCodes.Take(id);
        Server? server;
        for (var attempt = 1; ; attempt++)
        {
            server = await db.Servers.SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
            if (server is null)
            {
                return;
            }

            var template = await db.GameTemplates.AsNoTracking().SingleAsync(t => t.Id == server.TemplateId, cancellationToken);
            var login = await steamAccounts.LoginForAsync(server, ServerSpecs.Parse(template), Connection(server.NodeId), guardCode, cancellationToken);
            try
            {
                if (!login.IsSuccess)
                {
                    // Nobody waits for this one: the failed install says why on the server's page (a new server's game needs an account).
                    await operations.FailAsync(server, Operation.Create(OperationType.ServerInstall, server.NodeId, server.Id, requestedBy,
                        OperationRequester.System, clock.GetUtcNow()), login.Error!, cancellationToken);
                }
                else
                {
                    await RunOperationAsync(server, OperationType.ServerInstall, new InstallServerCommand(server.Id.Value, login.Value), requestedBy,
                        OperationRequester.System, cancellationToken);
                }

                break;
            }
            catch (DbUpdateConcurrencyException) when (attempt < 3)
            {
                // Something else saved the server meanwhile (a transfer's step, a game update check): nothing was recorded or
                // sent, so it is read again and the install begun on what it is now, rather than never.
                db.ChangeTracker.Clear();
            }
        }

        // The install could not even begin (the server was busy, or started meanwhile): it failed, rather than installing for
        // ever. Something else saving the server meanwhile (its agent's report) only means it is read again and looked at
        // as it is now.
        for (var attempt = 1; server.InstallAbandoned(clock.GetUtcNow()); attempt++)
        {
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return;
            }
            catch (DbUpdateConcurrencyException) when (attempt < 3)
            {
                db.ChangeTracker.Clear();
                server = await db.Servers.SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
                if (server is null)
                {
                    return;
                }
            }
        }
    }

    public async Task<Result<AgentCommandResult>> StartAsync(ServerId id, CancellationToken cancellationToken) =>
        await SyncSpecAsync(id, cancellationToken) is { IsSuccess: false } sync
            ? sync.Error!
            : await ControlAsync(id, AuditActions.Server.Started, s => s.RequestStart(clock.GetUtcNow()), new StartServerCommand(id.Value), cancellationToken);

    public async Task<Result<AgentCommandResult>> RestartAsync(ServerId id, CancellationToken cancellationToken) =>
        await SyncSpecAsync(id, cancellationToken) is { IsSuccess: false } sync
            ? sync.Error!
            : await ControlAsync(id, AuditActions.Server.Restarted, s => s.RequestRestart(clock.GetUtcNow()), new RestartServerCommand(id.Value),
                cancellationToken);

    /// <summary>The server's startup settings, with the manifest's definitions (secret values withheld).</summary>
    public async Task<Result<ServerSettings>> GetSettingsAsync(ServerId id, CancellationToken cancellationToken)
    {
        var server = await db.Servers.AsNoTracking().Include(s => s.Variables).SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (server is null)
        {
            return ServerErrors.NotFound;
        }

        var manifest = ServerSpecs.Parse(await db.GameTemplates.AsNoTracking().SingleAsync(t => t.Id == server.TemplateId, cancellationToken));
        return Settings(server, manifest);
    }

    /// <summary>
    /// Changes variables (only the given keys; null or empty goes back to the default), extra arguments and the restart
    /// policy. They apply at the next start: the panel sends the spec to the agent before every start.
    /// </summary>
    public Task<Result<ServerSettings>> UpdateSettingsAsync(ServerId id, IReadOnlyDictionary<string, string?> variables,
        IReadOnlyList<string> extraArguments, bool autoStart, bool restartOnCrash, CancellationToken cancellationToken) =>
        UpdateSettingsAsync(id, variables, extraArguments, autoStart, restartOnCrash, attempt: 0, cancellationToken);

    private async Task<Result<ServerSettings>> UpdateSettingsAsync(ServerId id, IReadOnlyDictionary<string, string?> variables,
        IReadOnlyList<string> extraArguments, bool autoStart, bool restartOnCrash, int attempt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(variables);
        var server = await db.Servers.Include(s => s.Variables).SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (server is null)
        {
            return ServerErrors.NotFound;
        }

        var manifest = ServerSpecs.Parse(await db.GameTemplates.AsNoTracking().SingleAsync(t => t.Id == server.TemplateId, cancellationToken));
        var now = clock.GetUtcNow();
        var canEditProtected = request.UserId is { } user
            && await permissions.HasAsync(user, Permissions.Server.SettingsEdit, AccessTarget.ForServer(server.Id, server.NodeId), cancellationToken);
        var changed = specs.SetVariables(server, manifest, variables, canEditProtected, request.UserId, now);
        if (!changed.IsSuccess)
        {
            return changed.Error!;
        }

        var startup = server.SetStartup(extraArguments, autoStart, restartOnCrash, now);
        if (!startup.IsSuccess)
        {
            return startup.Error!;
        }

        var valid = await specs.CheckAsync(server, manifest, await specs.AllocationsOf(server, cancellationToken), cancellationToken: cancellationToken);
        if (!valid.IsSuccess)
        {
            return valid.Error!;
        }

        // Keys only: values may be secrets.
        audit.Record(AuditActions.Server.SettingsChanged, metadata: new { variables = variables.Keys.Order(StringComparer.Ordinal).ToList(), autoStart, restartOnCrash })
            .WithServer(server.Id, server.NodeId);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException ex) when (attempt < 2 && ex.Entries.Any(e => e.Entity is Server))
        {
            // The agent reported a state change in between: apply the settings to the fresh row (its checks run again).
            db.ChangeTracker.Clear();
            return await UpdateSettingsAsync(id, variables, extraArguments, autoStart, restartOnCrash, attempt + 1, cancellationToken);
        }

        await SyncSpecAsync(id, cancellationToken); // best effort now; it is sent again before the next start anyway
        return Settings(server, manifest);
    }

    /// <summary>
    /// Sets the caps on the server's CPU and memory (null removes one). They reach a running game at once through its
    /// agent, and every later start; an agent that cannot enforce them refuses nothing silently: the change is refused.
    /// </summary>
    /// <param name="databaseLimit">Null keeps the current database limit.</param>
    public async Task<Result<ServerDetails>> SetLimitsAsync(ServerId id, int? cpuPercent, int? memoryMb, int? databaseLimit,
        CancellationToken cancellationToken)
    {
        var server = await db.Servers.Include(s => s.Variables).SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (server is null)
        {
            return ServerErrors.NotFound;
        }

        if ((cpuPercent is not null || memoryMb is not null)
            && connections.Find(server.NodeId) is { } agent && !agent.Capabilities.Contains(AgentCapabilities.Limits))
        {
            return ServerErrors.LimitsUnsupported;
        }

        Result Apply(Server target)
        {
            var set = target.SetLimits(cpuPercent, memoryMb, clock.GetUtcNow());
            return !set.IsSuccess || databaseLimit is not { } limit ? set : target.SetDatabaseLimit(limit, clock.GetUtcNow());
        }

        var changed = Apply(server);
        if (!changed.IsSuccess)
        {
            return changed.Error!;
        }

        audit.Record(AuditActions.Server.LimitsChanged, metadata: new { cpuPercent, memoryMb, databaseLimit }).WithServer(server.Id, server.NodeId);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // The agent reported a state change in between: set the limits again on the fresh row.
            await db.Entry(server).ReloadAsync(cancellationToken);
            Apply(server);
            await db.SaveChangesAsync(cancellationToken);
        }

        await SyncSpecAsync(id, cancellationToken); // a running game gets them now; the next start gets them anyway
        return await DetailsAsync(server, cancellationToken);
    }

    /// <summary>The Steam account the server's SteamCMD signs in with from its next install or update; null: anonymous.</summary>
    public async Task<Result<ServerDetails>> SetSteamAccountAsync(ServerId id, Guid? accountId, CancellationToken cancellationToken)
    {
        var server = await db.Servers.SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (server is null)
        {
            return ServerErrors.NotFound;
        }

        SteamAccount? account = null;
        if (accountId is { } wanted)
        {
            account = await db.SteamAccounts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == new SteamAccountId(wanted), cancellationToken);
            if (account is null)
            {
                return SteamAccountErrors.NotFound;
            }
        }

        audit.Record(AuditActions.Server.SteamAccountChanged, metadata: new { account = account?.Name }).WithServer(server.Id, server.NodeId);
        for (var attempt = 0; ; attempt++)
        {
            server.SetSteamAccount(account?.Id, clock.GetUtcNow());
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                break;
            }
            catch (DbUpdateConcurrencyException) when (attempt < 2)
            {
                // The agent reported a state change in between: set it again on the fresh row.
                await db.Entry(server).ReloadAsync(cancellationToken);
            }
        }

        return await DetailsAsync(server, cancellationToken);
    }

    /// <summary>Gives the server other allocations of its node (stopped servers only: the game listens on them).</summary>
    /// <param name="ports">Allocation per port; null leaves an optional port out, a port left out keeps its allocation.</param>
    /// <param name="portNumbers">Port number per port, the other way to choose one (see <see cref="ResolvePortsAsync"/>).</param>
    public async Task<Result<ServerDetails>> UpdatePortsAsync(ServerId id, IReadOnlyDictionary<string, Guid?> ports, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, int?>? portNumbers = null)
    {
        ArgumentNullException.ThrowIfNull(ports);
        var server = await db.Servers.Include(s => s.Variables).SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (server is null)
        {
            return ServerErrors.NotFound;
        }

        if (await TransferringAsync(server.Id, cancellationToken))
        {
            return ServerErrors.Transferring;
        }

        if (server.RuntimeState is not (ServerRuntimeState.Offline or ServerRuntimeState.Crashed))
        {
            return ServerErrors.MustBeStopped;
        }

        var manifest = ServerSpecs.Parse(await db.GameTemplates.AsNoTracking().SingleAsync(t => t.Id == server.TemplateId, cancellationToken));
        await using var transaction = portNumbers is { Count: > 0 } ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        var resolved = await ResolvePortsAsync(server, manifest, ports, portNumbers, cancellationToken);
        if (!resolved.IsSuccess)
        {
            return resolved.Error!;
        }

        var assigned = await specs.AssignPortsAsync(server, manifest, resolved.Value.Ports, cancellationToken);
        if (!assigned.IsSuccess)
        {
            return assigned.Error!;
        }

        var valid = await specs.CheckAsync(server, manifest, [.. db.NodeAllocations.Local.Where(a => a.ServerId == server.Id && a.NodeId == server.NodeId)], cancellationToken: cancellationToken);
        if (!valid.IsSuccess)
        {
            return valid.Error!;
        }

        audit.Record(AuditActions.Server.PortsChanged, metadata: new
        {
            ports = db.NodeAllocations.Local.Where(a => a.ServerId == server.Id && a.NodeId == server.NodeId).ToDictionary(a => a.PortName!, a => $"{a.IpAddress}:{a.Port}"),
        }).WithServer(server.Id, server.NodeId);
        RecordAddedAllocations(server, resolved.Value.Added);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken);
            }
        }
        catch (DbUpdateException)
        {
            return ServerErrors.AllocationUnavailable;
        }

        await SyncSpecAsync(id, cancellationToken);
        return await DetailsAsync(server, cancellationToken);
    }

    /// <summary>
    /// The allocation per port of <paramref name="ports"/> and <paramref name="numbers"/> together (a port named in both
    /// is refused). A number without an allocation gets a new one when the user manages the node: that is choosing a port
    /// in the create dialog, without adding it to the node first. The caller opened a transaction when there are numbers:
    /// the node's row stays locked until it saves, as when allocations are added from the node's page.
    /// </summary>
    private async Task<Result<PortNumberAllocations>> ResolvePortsAsync(Server server, GameManifest manifest,
        IReadOnlyDictionary<string, Guid?>? ports, IReadOnlyDictionary<string, int?>? numbers, CancellationToken cancellationToken)
    {
        if (numbers is not { Count: > 0 })
        {
            return new PortNumberAllocations(ports ?? new Dictionary<string, Guid?>(), []);
        }

        if (ports?.Keys.FirstOrDefault(numbers.ContainsKey) is { } both)
        {
            return ServerErrors.InvalidSettings($"Port '{both}' is chosen both by allocation and by number.");
        }

        // A number's answer says whether another server uses it: only for those who may list the node's allocations
        // anyway (as GET /nodes/{id}/allocations), and adding one is managing the node. Without a user, neither.
        var granted = request.UserId is { } user ? await permissions.GetAsync(user, cancellationToken) : null;
        var node = AccessTarget.ForNode(server.NodeId);
        if (granted is null || !new[] { Permissions.Node.View, Permissions.Node.Manage, Permissions.Server.Create }.Any(p => granted.Has(p, node)))
        {
            return ServerErrors.PortNumbersForbidden;
        }

        var canAdd = granted.Has(Permissions.Node.Manage, node);
        await locks.LockNodeAsync(server.NodeId, cancellationToken);
        var resolved = await specs.AllocationsForNumbersAsync(server, manifest, numbers, canAdd, clock.GetUtcNow(), cancellationToken);
        if (!resolved.IsSuccess)
        {
            return resolved.Error!;
        }

        var all = new Dictionary<string, Guid?>(ports ?? new Dictionary<string, Guid?>(), StringComparer.Ordinal);
        foreach (var (name, allocation) in resolved.Value.Ports)
        {
            all[name] = allocation;
        }

        return resolved.Value with { Ports = all };
    }

    /// <summary>
    /// Whether the node's agent reads <paramref name="manifest"/>: game settings need an agent of Pulsar 1.0.5 or newer, the
    /// json and space formats 1.0.7, Minecraft: Bedrock Edition 1.0.8, console commands for the players and Minecraft's
    /// server types 1.0.9, commands for one player 1.0.11, Ctrl+C with pipes, ini sections, user folders, .tar.gz addons, text files, GitHub releases and .NET runtimes 1.0.12, GoldSrc's RCON 1.0.15,
    /// the Steam client's libraries 1.0.25, reserved HTTP URLs and a release's kept files 1.0.35, a game database 1.0.37,
    /// a stop that closes the game's windows 1.2.0. A game a node of <paramref name="platform"/> starts a virtual display for needs a node with Xvfb.
    /// A game a node of <paramref name="platform"/> runs with Wine needs a node with Wine. What it uses is judged on the manifest as
    /// that node reads it (<see cref="GameManifest.ForPlatform"/>): a game that uses a feature only in its other platform's runtime
    /// asks nothing of this agent for it.
    /// </summary>
    private static bool AgentReads(AgentConnectionInfo? connection, GameManifest whole, string platform)
    {
        var manifest = whole.ForPlatform(platform);
        return (!ManifestFeatures.UsesWine(manifest, platform) || Announces(connection, AgentCapabilities.Wine))
        && (!ManifestFeatures.UsesVirtualDisplay(manifest, platform) || Announces(connection, AgentCapabilities.VirtualDisplay))
        && (!ManifestFeatures.UsesCloseWindow(manifest, platform) || Announces(connection, AgentCapabilities.CloseWindow))
        && (!ManifestFeatures.UsesGameSettings(manifest) || Announces(connection, AgentCapabilities.GameSettings))
        && (!ManifestFeatures.UsesMoreConfigFormats(manifest) || Announces(connection, AgentCapabilities.MoreConfigFormats))
        && (!ManifestFeatures.UsesMinecraftBedrock(manifest) || Announces(connection, AgentCapabilities.MinecraftBedrock))
        && (!ManifestFeatures.UsesCommands(manifest) || Announces(connection, AgentCapabilities.ManifestCommands))
        && (!ManifestFeatures.UsesPlayerCommands(manifest) || Announces(connection, AgentCapabilities.PlayerCommands))
        && (!ManifestFeatures.UsesPipesCtrlC(manifest) || Announces(connection, AgentCapabilities.PipesCtrlC))
        && (!ManifestFeatures.UsesIniSections(manifest) || Announces(connection, AgentCapabilities.IniSections))
        && (!ManifestFeatures.UsesLogFileConsole(manifest) || Announces(connection, AgentCapabilities.LogFileConsole))
        && (!ManifestFeatures.UsesUserProfile(manifest) || Announces(connection, AgentCapabilities.UserProfile))
        && (!ManifestFeatures.UsesTarAddons(manifest) || Announces(connection, AgentCapabilities.TarAddons))
        && (!ManifestFeatures.UsesTextConfig(manifest) || Announces(connection, AgentCapabilities.TextConfig))
        && (!ManifestFeatures.UsesLuaConfig(manifest) || Announces(connection, AgentCapabilities.LuaConfig))
        && (!ManifestFeatures.UsesGitHubReleaseInstall(manifest) || Announces(connection, AgentCapabilities.GitHubReleaseInstall))
        && (!ManifestFeatures.UsesDotnetRuntime(manifest) || Announces(connection, AgentCapabilities.DotnetRuntime))
        && (!ManifestFeatures.UsesMinecraftTypes(manifest) || Announces(connection, AgentCapabilities.MinecraftTypes))
        && (!ManifestFeatures.UsesMods(manifest) || Announces(connection, AgentCapabilities.ChangeMods))
        && (!ManifestFeatures.UsesModpacks(manifest) || Announces(connection, AgentCapabilities.InstallModpack))
        && (!ManifestFeatures.UsesUmod(manifest) || Announces(connection, AgentCapabilities.UmodPlugins))
        && (!ManifestFeatures.UsesThunderstore(manifest) || Announces(connection, AgentCapabilities.ThunderstorePackages))
        && (!ManifestFeatures.UsesCatalogLists(manifest) || Announces(connection, AgentCapabilities.CatalogLists))
        && (!ManifestFeatures.UsesPlainLists(manifest) || Announces(connection, AgentCapabilities.PlainLists))
        && (!ManifestFeatures.UsesIniLists(manifest) || Announces(connection, AgentCapabilities.IniLists))
        && (!ManifestFeatures.UsesXmlLists(manifest) || Announces(connection, AgentCapabilities.XmlLists))
        && (!ManifestFeatures.UsesWorkshopDownloads(manifest) || Announces(connection, AgentCapabilities.WorkshopDownloads))
        && (!ManifestFeatures.UsesRequiredWhen(manifest) || Announces(connection, AgentCapabilities.RequiredWhen))
        && (!ManifestFeatures.UsesReadyCommands(manifest) || Announces(connection, AgentCapabilities.ReadyCommands))
        && (!ManifestFeatures.UsesFolia(manifest) || Announces(connection, AgentCapabilities.MinecraftFolia))
        && (!ManifestFeatures.UsesSavePoll(manifest) || Announces(connection, AgentCapabilities.SavePoll))
        && (!ManifestFeatures.UsesListVariables(manifest) || Announces(connection, AgentCapabilities.ListVariables))
        && (!ManifestFeatures.UsesVintageStory(manifest) || Announces(connection, AgentCapabilities.VintageStory))
        && (!ManifestFeatures.UsesFactorio(manifest) || Announces(connection, AgentCapabilities.Factorio))
        && (!ManifestFeatures.UsesJavaRuntime(manifest) || Announces(connection, AgentCapabilities.JavaRuntime))
        && (!ManifestFeatures.UsesGitHubReleaseFile(manifest) || Announces(connection, AgentCapabilities.GitHubReleaseFile))
        && (!ManifestFeatures.UsesDownload(manifest) || Announces(connection, AgentCapabilities.Download))
        && (!ManifestFeatures.UsesSatisfactoryApi(manifest) || Announces(connection, AgentCapabilities.SatisfactoryApi))
        && (!ManifestFeatures.UsesXmlAttributes(manifest) || Announces(connection, AgentCapabilities.XmlAttributes))
        && (!ManifestFeatures.UsesYamlSections(manifest) || Announces(connection, AgentCapabilities.YamlSections))
        && (!ManifestFeatures.UsesPrivatePaths(manifest) || Announces(connection, AgentCapabilities.PrivatePaths))
        && (!ManifestFeatures.UsesCursorAnswers(manifest) || Announces(connection, AgentCapabilities.CursorAnswers))
        && (!ManifestFeatures.UsesAddonKeep(manifest) || Announces(connection, AgentCapabilities.AddonKeep))
        && (!ManifestFeatures.UsesAddonLayouts(manifest) || Announces(connection, AgentCapabilities.AddonLayouts))
        && (!ManifestFeatures.UsesGoldSrcRcon(manifest) || Announces(connection, AgentCapabilities.GoldSrcRcon))
        && (!ManifestFeatures.UsesCoverAoQuery(manifest) || Announces(connection, AgentCapabilities.CoverAoQuery))
        && (!ManifestFeatures.UsesReleaseUpdater(manifest) || Announces(connection, AgentCapabilities.ReleaseUpdater))
        && (!ManifestFeatures.UsesOtherLogFiles(manifest) || Announces(connection, AgentCapabilities.OtherLogFiles))
        && (!ManifestFeatures.UsesSteamClient(manifest) || Announces(connection, AgentCapabilities.SteamClient))
        && (!ManifestFeatures.UsesHttpUrls(manifest) || Announces(connection, AgentCapabilities.HttpUrls))
        && (!ManifestFeatures.UsesReleaseKeep(manifest) || Announces(connection, AgentCapabilities.ReleaseKeep))
        && (!ManifestFeatures.UsesGameDatabase(manifest) || Announces(connection, AgentCapabilities.GameDatabase));
    }

    private static bool Announces(AgentConnectionInfo? connection, string capability) =>
        connection?.Capabilities.Contains(capability, StringComparer.Ordinal) == true;

    /// <summary>Allocations added for a server's port numbers are audited as the node's, as if added from its page.</summary>
    private void RecordAddedAllocations(Server server, IReadOnlyList<NodeAllocation> added)
    {
        foreach (var address in added.GroupBy(a => a.IpAddress))
        {
            var ports = string.Join(',', address.Select(a => a.Port).Order());
            audit.Record(AuditActions.Node.AllocationsCreated, metadata: new { address = address.Key, ports, count = address.Count(), server = server.Name })
                .WithNode(server.NodeId);
        }
    }

    /// <summary>Updates the game (the manifest's update steps: SteamCMD), optionally verifying every file.</summary>
    /// <param name="steamGuardCode">The code Steam asked for when the last update signed in (Phase 13).</param>
    public async Task<Result<ServerDetails>> UpdateGameAsync(ServerId id, bool validate, CancellationToken cancellationToken, string? steamGuardCode = null)
    {
        var code = SteamAccounts.GuardCode(steamGuardCode);
        if (!code.IsSuccess)
        {
            return code.Error!;
        }

        var requested = await RequestUpdateAsync(id, validate, OperationRequester.User, cancellationToken, code.Value);
        return requested.IsSuccess ? await DetailsAsync(requested.Value.Server, cancellationToken) : requested.Error!;
    }

    /// <summary>Starts the update operation; the scheduler follows the operation it returns (failed already when the node refused it).</summary>
    /// <param name="recorded">Called with the operation's id just before it is first saved: what follows it is saved with it.</param>
    public async Task<Result<(Server Server, Operation Operation)>> RequestUpdateAsync(ServerId id, bool validate, OperationRequester via,
        CancellationToken cancellationToken, string? steamGuardCode = null, Action<OperationId>? recorded = null)
    {
        var server = await db.Servers.SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (server is null)
        {
            return ServerErrors.NotFound;
        }

        if (await TransferringAsync(server.Id, cancellationToken))
        {
            return ServerErrors.Transferring;
        }

        var manifest = ServerSpecs.Parse(await db.GameTemplates.AsNoTracking().SingleAsync(t => t.Id == server.TemplateId, cancellationToken));
        if (manifest.Update is null)
        {
            return ServerErrors.UpdateUnsupported;
        }

        if (Connection(server.NodeId) is not { } agent)
        {
            return NodeErrors.NotConnected;
        }

        var login = await steamAccounts.LoginForAsync(server, manifest, agent, steamGuardCode, cancellationToken);
        if (!login.IsSuccess)
        {
            return login.Error!;
        }

        // The Steam branch it follows (1.0.14) is in its spec: the agent has the one chosen last before it updates.
        if (server.SteamBranch is not null)
        {
            if (!agent.Capabilities.Contains(AgentCapabilities.SteamBranches))
            {
                return ServerErrors.SteamBranchAgentTooOld;
            }

            var synced = await SyncSpecAsync(id, cancellationToken);
            if (!synced.IsSuccess)
            {
                return synced.Error!;
            }
        }

        var operation = Operation.Create(OperationType.ServerUpdate, server.NodeId, server.Id, via == OperationRequester.User ? request.UserId : null,
            via, clock.GetUtcNow());
        var run = await operations.RunAsync(server, operation, new UpdateServerCommand(server.Id.Value, validate, login.Value),
            beforeSave: recorded is null ? null : () => recorded(operation.Id), cancellationToken);
        if (!run.IsSuccess)
        {
            return run.Error!;
        }

        audit.Record(AuditActions.Server.UpdateRequested, metadata: new { validate }).WithServer(server.Id, server.NodeId);
        await db.SaveChangesAsync(cancellationToken);
        return (server, run.Value);
    }

    /// <summary>
    /// Asks the agent to cancel a running install, update or backup; it completes as cancelled. Installs and updates
    /// need <c>server.install</c>, backups <c>server.backups.create</c>.
    /// </summary>
    public async Task<Result<ServerDetails>> CancelOperationAsync(ServerId id, Guid operationId, CancellationToken cancellationToken)
    {
        var server = await db.Servers.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        var operation = await db.Operations.SingleOrDefaultAsync(o => o.Id == new OperationId(operationId) && o.ServerId == id, cancellationToken);
        if (server is null || operation is null)
        {
            return server is null ? ServerErrors.NotFound : ServerErrors.OperationNotFound;
        }

        if (!operation.IsCancellable)
        {
            return ServerErrors.OperationNotCancellable;
        }

        var needed = operation.Type switch
        {
            OperationType.BackupCreate => Permissions.Server.BackupsCreate,
            OperationType.FilesCompress or OperationType.FilesExtract => Permissions.Server.FilesEdit,
            _ => Permissions.Server.Install,
        };
        if (request.UserId is not { } user
            || !await permissions.HasAsync(user, needed, AccessTarget.ForServer(server.Id, server.NodeId), cancellationToken))
        {
            return ServerErrors.OperationForbidden;
        }

        if (Connection(server.NodeId) is null)
        {
            return NodeErrors.NotConnected;
        }

        // The node's progress reports change the row too: a cancel that meets one reads it again, and goes on while it runs.
        for (var attempt = 0; ; attempt++)
        {
            operation.RequestCancel(clock.GetUtcNow());
            audit.Record(AuditActions.Server.OperationCancelRequested, metadata: new { operation = operationId, type = operation.Type.ToString() })
                .WithServer(server.Id, server.NodeId);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                break;
            }
            catch (DbUpdateConcurrencyException) when (attempt < 4)
            {
                db.ChangeTracker.Clear();
                operation = await db.Operations.SingleOrDefaultAsync(o => o.Id == new OperationId(operationId) && o.ServerId == id, cancellationToken);
                if (operation is not { IsCancellable: true })
                {
                    return ServerErrors.OperationNotCancellable; // it finished meanwhile
                }
            }
            catch (DbUpdateConcurrencyException)
            {
                return ServerErrors.OperationNotCancellable;
            }
        }

        var ack = await connections.SendAsync(server.NodeId, new CancelOperationCommand(operationId), request.UserId, cancellationToken);
        if (ack is null)
        {
            return NodeErrors.NotConnected;
        }

        return await DetailsAsync(server, cancellationToken);
    }

    /// <summary>
    /// Sends the server's current spec to its agent (values, ports, arguments): changes made in the panel apply at the
    /// next start, even when they were made while the node was disconnected.
    /// </summary>
    /// <summary>Sends the server's spec to its agent now (a running game gets it at its next start); nothing when it is not installed or its node is away.</summary>
    public async Task<Result> SyncSpecAsync(ServerId id, CancellationToken cancellationToken)
    {
        // Provisioning takes this same turn across its save and command. Read only once it is ours: a sync waiting
        // behind a reinstall sends its new settings, including when its manifest did not change.
        using var turn = await specTurns.AcquireAsync(id, cancellationToken);
        return await SyncSpecInTurnAsync(id, cancellationToken);
    }

    private async Task<Result> SyncSpecInTurnAsync(ServerId id, CancellationToken cancellationToken)
    {
        var server = await db.Servers.AsNoTracking().Include(s => s.Variables).SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (server is null || server.InstallState == InstallState.NotInstalled || Connection(server.NodeId) is not { } agent)
        {
            return Result.Success(); // the command that follows reports what is wrong
        }

        // Limits set while the node was disconnected: an agent that cannot enforce them must not start the game uncapped.
        if ((server.CpuLimitPercent is not null || server.MemoryLimitMb is not null) && !agent.Capabilities.Contains(AgentCapabilities.Limits))
        {
            return ServerErrors.LimitsUnsupported;
        }

        // Nor with a password of its own while the one chosen for it is what other programs use.
        if (server.RconPasswordProtected is not null && !agent.Capabilities.Contains(AgentCapabilities.ChosenRconPassword))
        {
            return ServerErrors.RconPasswordUnsupported;
        }

        // Nor on its own files while its data is in a database (1.0.37).
        if (server.GameDatabaseId is not null && !agent.Capabilities.Contains(AgentCapabilities.GameDatabase))
        {
            return ServerErrors.GameDatabaseUnsupported;
        }

        var template = await db.GameTemplates.AsNoTracking().SingleAsync(t => t.Id == server.TemplateId, cancellationToken);
        var ack = await connections.SendAsync(server.NodeId,
            new ApplyServerSpecCommand(server.Id.Value, await specs.BuildAsync(server, template, cancellationToken)), request.UserId, cancellationToken);
        if (ack is null)
        {
            return NodeErrors.NotConnected;
        }

        if (ack.Status is AckStatus.Accepted or AckStatus.AlreadyInState)
        {
            return Result.Success();
        }

        LogSpecRefused(server.Id, ack.ErrorCode, ack.Message);
        return ServerErrors.CommandRejected;
    }

    private static ServerSettings Settings(Server server, GameManifest manifest)
    {
        var values = server.Variables.ToDictionary(v => v.Key);
        return new ServerSettings(
            [
                .. manifest.VariableList.Select(definition =>
                {
                    var stored = values.GetValueOrDefault(definition.Key);
                    return new ServerVariableView(TemplateCatalog.Variable(definition), definition.Secret ? null : stored?.Value, stored is not null);
                }),
            ],
            server.ExtraArguments, manifest.FirstRuntime?.AllowExtraArguments == true, server.AutoStart,
            server.RestartOnCrash, HasRcon(manifest), server.RconPasswordProtected is not null);
    }

    private static bool HasRcon(GameManifest manifest) => manifest.FirstRuntime?.Console.Rcon is not null;

    /// <summary>
    /// Chooses the server's RCON password (1.0.29), or goes back to one its agent makes (null): for programs other than
    /// the panel that use RCON. Only while the server is stopped, on a node whose agent takes it; the new password goes
    /// to the agent (the game and the agent's RCON use it from the next start). Audited, never with the password.
    /// </summary>
    public async Task<Result<ServerSettings>> SetRconPasswordAsync(ServerId id, string? password, CancellationToken cancellationToken)
    {
        if (password is not null && !RconPasswords.IsValid(password))
        {
            return ServerErrors.RconPasswordInvalid;
        }

        var server = await db.Servers.Include(s => s.Variables).SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (server is null)
        {
            return ServerErrors.NotFound;
        }

        var manifest = ServerSpecs.Parse(await db.GameTemplates.AsNoTracking().SingleAsync(t => t.Id == server.TemplateId, cancellationToken));
        // Taking it away is always possible: a game without RCON (one the server was changed to) keeps no use for it.
        if (password is not null && !HasRcon(manifest))
        {
            return ServerErrors.RconUnsupported;
        }

        // Between the steps of a transfer the server is stopped and free, but on its way to a node that may not take it.
        if (await TransferringAsync(server.Id, cancellationToken))
        {
            return ServerErrors.Transferring;
        }

        if (Connection(server.NodeId) is not { } agent)
        {
            return NodeErrors.NotConnected;
        }

        // Going back to one the agent makes needs nothing of it: an agent without the capability (a node the server was
        // moved to) never had the chosen one, and keeps its own.
        if (password is not null && !agent.Capabilities.Contains(AgentCapabilities.ChosenRconPassword))
        {
            return ServerErrors.RconPasswordUnsupported;
        }

        // Written as the game's files and command line take it (an imported template may put it in a file that cannot hold
        // every character a password may have): refused before it is saved, rather than at every start.
        if (password is not null)
        {
            var allocations = await db.NodeAllocations.AsNoTracking().Where(a => a.ServerId == server.Id && a.NodeId == server.NodeId)
                .ToListAsync(cancellationToken);
            if (await specs.CheckAsync(server, manifest, allocations, password, cancellationToken: cancellationToken) is { IsSuccess: false } unreadable)
            {
                return unreadable.Error!;
            }
        }

        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            // Never one already chosen for another server the actor may change: the game's code (a plugin) reads its own
            // server's password, and would get into the others' RCON. Only those: a refusal must not tell whether someone
            // else's server uses it. Checked and saved in turns, so two choices at once cannot both take it.
            await locks.LockRconPasswordsAsync(cancellationToken);
            if (password is not null && await ChosenElsewhereAsync(server, password, cancellationToken))
            {
                return ServerErrors.RconPasswordReused;
            }

            var set = server.SetRconPassword(password is null ? null : specs.Protect(password), clock.GetUtcNow());
            if (!set.IsSuccess)
            {
                return set.Error!;
            }

            audit.Record(password is null ? AuditActions.Server.RconPasswordCleared : AuditActions.Server.RconPasswordChosen)
                .WithServer(server.Id, server.NodeId);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                return ServerErrors.Busy; // started or changed meanwhile: asked again
            }

            await transaction.CommitAsync(cancellationToken);
        }

        // Sent now, and again before every start from the panel. Said when the agent did not take it (the game started
        // meanwhile): until then it keeps the old one, its restarts after a crash too.
        if (await SyncSpecAsync(id, cancellationToken) is { IsSuccess: false })
        {
            return ServerErrors.RconPasswordPending;
        }

        return Settings(server, manifest);
    }

    /// <summary>Whether <paramref name="password"/> is the one chosen for another server the requesting user may change.</summary>
    private async Task<bool> ChosenElsewhereAsync(Server server, string password, CancellationToken cancellationToken)
    {
        var others = await db.Servers.AsNoTracking().Where(s => s.Id != server.Id && s.RconPasswordProtected != null)
            .Select(s => new { s.Id, s.NodeId, s.RconPasswordProtected }).ToListAsync(cancellationToken);
        if (others.Count == 0)
        {
            return false;
        }

        var granted = request.UserId is { } user ? await permissions.GetAsync(user, cancellationToken) : null;
        var typed = System.Text.Encoding.UTF8.GetBytes(password);
        return others.Any(other => (granted is null || granted.Has(Permissions.Server.SettingsEdit, AccessTarget.ForServer(other.Id, other.NodeId)))
            && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(specs.Unprotect(other.RconPasswordProtected!)),
                typed));
    }

    public Task<Result<AgentCommandResult>> StopAsync(ServerId id, CancellationToken cancellationToken) =>
        ControlAsync(id, AuditActions.Server.Stopped, s =>
        {
            s.RequestStop(clock.GetUtcNow());
            return Result.Success();
        }, new StopServerCommand(id.Value), cancellationToken);

    public Task<Result<AgentCommandResult>> KillAsync(ServerId id, CancellationToken cancellationToken) =>
        ControlAsync(id, AuditActions.Server.Killed, s =>
        {
            s.RequestStop(clock.GetUtcNow());
            return Result.Success();
        }, new KillServerCommand(id.Value), cancellationToken);

    /// <summary>Starts deleting the server on its node; the row goes once the agent reports it is gone.</summary>
    public async Task<Result<ServerDetails>> DeleteAsync(ServerId id, CancellationToken cancellationToken)
    {
        var server = await db.Servers.SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (server is null)
        {
            return ServerErrors.NotFound;
        }

        if (await TransferringAsync(server.Id, cancellationToken))
        {
            return ServerErrors.Transferring;
        }

        if (Connection(server.NodeId) is null)
        {
            return NodeErrors.NotConnected;
        }

        var result = await RunOperationAsync(server, OperationType.ServerDelete, new DeleteServerCommand(server.Id.Value), request.UserId,
            OperationRequester.User, cancellationToken);
        if (!result.IsSuccess)
        {
            return result.Error!;
        }

        audit.Record(AuditActions.Server.DeleteRequested, metadata: new { server.Name }).WithServer(server.Id, server.NodeId);
        await db.SaveChangesAsync(cancellationToken);
        return await DetailsAsync(server, cancellationToken);
    }

    private async Task<Result<AgentCommandResult>> ControlAsync(ServerId id, string action, Func<Server, Result> change, AgentCommand command,
        CancellationToken cancellationToken)
    {
        var server = await db.Servers.SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (server is null)
        {
            return ServerErrors.NotFound;
        }

        if (await TransferringAsync(server.Id, cancellationToken))
        {
            return ServerErrors.Transferring;
        }

        if (Connection(server.NodeId) is null)
        {
            return NodeErrors.NotConnected;
        }

        // Checked now, kept only once the node took it: a refused request changes nothing and is audited as refused.
        var observed = (server.StateSequence, server.StateObservedAt);
        var changed = change(server);
        if (!changed.IsSuccess)
        {
            return changed.Error!;
        }

        // Once sent, its answer is waited for (the request given up included): what is saved must follow it.
        var ack = await connections.SendAsync(server.NodeId, command, request.UserId, CancellationToken.None);
        if (ack?.Status is not (AckStatus.Accepted or AckStatus.AlreadyInState))
        {
            await db.Entry(server).ReloadAsync(CancellationToken.None);
            audit.Record(action, AuditOutcome.Failure, new { status = ack?.Status, errorCode = ack?.ErrorCode ?? NodeErrors.NotConnected.Code })
                .WithServer(server.Id, server.NodeId);
            await db.SaveChangesAsync(CancellationToken.None);
            if (ack is null)
            {
                return NodeErrors.NotConnected;
            }

            return new AgentCommandResult(ack.Status, ack.ErrorCode);
        }

        audit.Record(action).WithServer(server.Id, server.NodeId);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await db.SaveChangesAsync(CancellationToken.None);
                break;
            }
            catch (DbUpdateConcurrencyException) when (attempt < 4)
            {
                // The agent reports what the command does meanwhile. A decision it reported since the command was sent
                // (the game could not start, crash-looped or exited by itself) stands; otherwise the request is applied
                // again on the fresh row. The node took it either way, so it is audited.
                await db.Entry(server).ReloadAsync(CancellationToken.None);
                var decided = (server.StateSequence, server.StateObservedAt) != observed && server.LastStateReason is { } reason &&
                    Server.StopsIntent(reason);
                if (!decided && !change(server).IsSuccess)
                {
                    // Only a start or restart is ever refused here. The node took it, so the game is on its way: what the
                    // user wants stays true even if the fresh row (an operation began, the install failed) would refuse it.
                    server.WantsRunning(clock.GetUtcNow());
                    LogIntentKept(server.Id, action);
                }
            }
        }

        return new AgentCommandResult(ack.Status, ack.ErrorCode);
    }

    /// <summary>Creates the operation and runs it (<see cref="ServerOperations"/>).</summary>
    private async Task<Result> RunOperationAsync(Server server, OperationType type, AgentCommand command, UserId? requestedBy,
        OperationRequester requestedVia, CancellationToken cancellationToken)
    {
        var operation = Operation.Create(type, server.NodeId, server.Id, requestedBy, requestedVia, clock.GetUtcNow());
        var run = await operations.RunAsync(server, operation, command, beforeSave: null, cancellationToken);
        return run.IsSuccess ? Result.Success() : run.Error!;
    }

    internal AgentConnectionInfo? Connection(NodeId node) =>
        connections.Find(node) is { } live && sessions.IsActive(live.SessionId) ? live : null;

    private async Task<ServerDetails> DetailsAsync(Server server, CancellationToken cancellationToken)
    {
        var summary = (await SummariesAsync([server], cancellationToken))[0];
        var operations = await db.Operations.AsNoTracking()
            .Where(o => o.ServerId == server.Id)
            .OrderByDescending(o => o.CreatedAt)
            .Take(RecentOperations)
            .ToListAsync(cancellationToken);
        var template = await db.GameTemplates.AsNoTracking().SingleAsync(t => t.Id == server.TemplateId, cancellationToken);
        // As the node's platform reads it (1.1.0): V Rising's addons and mods are Windows nodes' alone.
        var manifest = ServerSpecs.Parse(template).ForPlatform(await specs.PlatformOfAsync(server.NodeId, cancellationToken));
        var allocations = (await db.NodeAllocations.AsNoTracking().Where(a => a.ServerId == server.Id && a.NodeId == server.NodeId).ToListAsync(cancellationToken))
            .ToDictionary(a => a.PortName!);
        var ports = manifest.PortList.Select(p => allocations.GetValueOrDefault(p.Name) is { } a
            ? new ServerPortView(p.Name, p.Label, p.Required, a.Id.Value, a.IpAddress, a.Port, p.Follows?.Port, p.Follows?.Offset, p.Default, p.Protocols, p.Description)
            : new ServerPortView(p.Name, p.Label, p.Required, null, null, null, p.Follows?.Port, p.Follows?.Offset, p.Default, p.Protocols, p.Description)).ToList();
        // Only a version that runs on its node's platform is offered (1.2.0): another would be refused.
        var platform = await specs.PlatformOfAsync(server.NodeId, cancellationToken);
        var newer = (await db.GameTemplates.AsNoTracking().Where(t => t.Key == template.Key).Select(t => new { t.Id, t.Version, t.Platforms })
                .ToListAsync(cancellationToken))
            .Where(t => t.Platforms.Contains(platform) && GameTemplate.CompareVersions(t.Version, template.Version) > 0)
            .OrderByDescending(t => t.Version, Comparer<string>.Create(GameTemplate.CompareVersions))
            .FirstOrDefault();
        return new ServerDetails(summary, server.Description, server.AutoStart, server.RestartOnCrash, template.Key, template.Version,
            manifest.Update is not null, ports, [.. operations.Select(View)], new ServerLimitsView(server.CpuLimitPercent, server.MemoryLimitMb, server.DatabaseLimit),
            newer is null ? null : new TemplateUpgradeView(newer.Id.Value, newer.Version), manifest.AddonList.Count > 0,
            new ServerSteamView(SteamAccounts.NeedsAccount(manifest), server.SteamAccountId?.Value, server.SteamAccountId is { } account
                ? await db.SteamAccounts.AsNoTracking().Where(a => a.Id == account).Select(a => a.Name).SingleOrDefaultAsync(cancellationToken)
                : null), manifest.ModList.Count > 0, server.GameVersion, ServerPlayers.View(manifest), await CopyViewAsync(server.Id, cancellationToken));
    }

    /// <summary>The last copy of files into this server (a clone's, or a transfer's), if any.</summary>
    private async Task<ServerCopyView?> CopyViewAsync(ServerId id, CancellationToken cancellationToken)
    {
        var copy = await db.ServerSequences.AsNoTracking()
            .Where(s => s.ServerId == id && (s.Origin == Domain.Scheduling.SequenceOrigin.Clone || s.Origin == Domain.Scheduling.SequenceOrigin.Transfer))
            .OrderByDescending(s => s.CreatedAt).FirstOrDefaultAsync(cancellationToken);
        if (copy is { Origin: Domain.Scheduling.SequenceOrigin.Transfer, Steps: [{ Text: var move }, ..] }
            && Domain.Scheduling.ServerSequence.TryParseMove(move, out _, out var to))
        {
            // The node's name only for who may see that node, as a clone names its source only for who may see it: a
            // server's viewer does not learn of nodes through it.
            var seesNode = await visible.NodesAsync(cancellationToken);
            var node = seesNode is null || seesNode(new NodeId(to))
                ? await db.Nodes.AsNoTracking().Where(n => n.Id == new NodeId(to)).Select(n => n.Name).SingleOrDefaultAsync(cancellationToken)
                : null;
            return new ServerCopyView(null, null, copy.Status, copy.ErrorCode, copy.Message, Transfer: true, node);
        }

        if (copy is not { Steps: [{ Text: { } text }, ..] } || !Guid.TryParse(text, out var sourceId))
        {
            return null;
        }

        var source = await db.Servers.AsNoTracking().Where(s => s.Id == new ServerId(sourceId))
            .Select(s => new { s.Id, s.NodeId, s.Name }).SingleOrDefaultAsync(cancellationToken);
        var sees = await visible.ServersAsync(cancellationToken);
        var name = source is not null && (sees is null || sees(source.Id, source.NodeId)) ? source.Name : null;
        return new ServerCopyView(name is null ? null : sourceId, name, copy.Status, copy.ErrorCode, copy.Message);
    }

    /// <summary>
    /// Whether the caller sees a server's external id: a billing system's id of a server (a customer's order) is for
    /// whoever hosts it, not its players (1.0.24).
    /// </summary>
    private async Task<Func<Server, bool>> HostsAsync(CancellationToken cancellationToken)
    {
        var granted = request.UserId is { } viewer ? await permissions.GetAsync(viewer, cancellationToken) : null;
        return s => granted is null || granted.HasGlobal(Permissions.User.Manage)
            || granted.Has(Permissions.Server.LimitsEdit, AccessTarget.ForServer(s.Id, s.NodeId));
    }

    private async Task<IReadOnlyList<ServerSummary>> SummariesAsync(IReadOnlyList<Server> servers, CancellationToken cancellationToken)
    {
        var nodeIds = servers.Select(s => s.NodeId).Distinct().ToList();
        var templateIds = servers.Select(s => s.TemplateId).Distinct().ToList();
        var operationIds = servers.Where(s => s.ActiveOperationId is not null).Select(s => s.ActiveOperationId!.Value).ToList();
        var nodes = await db.Nodes.AsNoTracking().Where(n => nodeIds.Contains(n.Id)).ToDictionaryAsync(n => n.Id, n => n.Name, cancellationToken);
        var templates = await db.GameTemplates.AsNoTracking().Where(t => templateIds.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, t => new { t.Name, t.Key }, cancellationToken);
        var serverIds = servers.Select(s => s.Id).ToList();
        var hosts = await HostsAsync(cancellationToken);
        // On its own node only: a server being transferred holds the ports of the node it leaves until it is done.
        var nodeOf = servers.ToDictionary(s => s.Id, s => s.NodeId);
        var gamePorts = (await db.NodeAllocations.AsNoTracking()
                .Where(a => a.ServerId != null && serverIds.Contains(a.ServerId.Value) && a.PortName == GamePortName)
                .ToListAsync(cancellationToken))
            .Where(a => nodeOf[a.ServerId!.Value] == a.NodeId)
            .ToDictionary(a => a.ServerId!.Value, a => new ServerAddressView(a.IpAddress, a.Port));
        var operations = await db.Operations.AsNoTracking().Where(o => operationIds.Contains(o.Id)).ToDictionaryAsync(o => o.Id, cancellationToken);
        // The last check found an update (a server whose updates are off shows none).
        var updatable = (await db.GameUpdateWatches.AsNoTracking()
                .Where(w => serverIds.Contains(w.ServerId) && w.Policy != GameUpdatePolicy.Off && w.Available == true)
                .Select(w => w.ServerId)
                .ToListAsync(cancellationToken))
            .ToHashSet();
        return [.. servers.Select(s => new ServerSummary(s.Id.Value, s.ShortId, s.Name, s.NodeId.Value, nodes.GetValueOrDefault(s.NodeId) ?? "",
            Connection(s.NodeId) is not null, s.TemplateId.Value, templates.GetValueOrDefault(s.TemplateId)?.Name ?? "", s.InstallState, s.RuntimeState,
            s.DesiredState, s.LastStateReason, s.LastExitCode, s.LastStartedAt, s.LastStoppedAt,
            s.ActiveOperationId is { } op && operations.TryGetValue(op, out var operation) ? View(operation) : null, s.CreatedAt,
            templates.GetValueOrDefault(s.TemplateId)?.Key ?? "", gamePorts.GetValueOrDefault(s.Id), updatable.Contains(s.Id),
            s.SuspendedAt is { } suspendedAt ? new ServerSuspensionView(suspendedAt, s.SuspensionReason) : null, s.OwnerId?.Value, hosts(s) ? s.ExternalId : null))];
    }

    /// <summary>The operation with its live progress (the database only gets it now and then).</summary>
    internal OperationView View(Operation o)
    {
        var live = o.IsActive ? progress.Get(o.Id.Value) : null;
        return new(o.Id.Value, o.Type, o.Status, live?.Stage ?? o.ProgressStage, live is { } l ? l.Percent : o.ProgressPercent, o.ErrorCode,
            o.ErrorMessage, o.CreatedAt, o.CompletedAt, o.IsCancellable, o.CancelRequestedAt is not null);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Server {ServerId}: the node took {Action}, but the server changed meanwhile so that it would be refused now")]
    private partial void LogIntentKept(ServerId serverId, string action);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Server {ServerId}: the agent refused its spec: {Code} ({Reason})")]
    private partial void LogSpecRefused(ServerId serverId, string? code, string? reason);
}
