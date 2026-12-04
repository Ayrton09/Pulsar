using Microsoft.EntityFrameworkCore;
using Pulsar.Application.Abstractions;
using Pulsar.Application.Audit;
using Pulsar.Application.Nodes;
using Pulsar.Contracts;
using Pulsar.Domain.Audit;
using Pulsar.Domain.Common;
using Pulsar.Domain.Nodes;
using Pulsar.Domain.Servers;
using Pulsar.Manifests;

namespace Pulsar.Application.Servers;

/// <param name="Source">The catalog it comes from: <c>modrinth</c>, <c>curseforge</c>.</param>
/// <param name="RequiredBy">The installed mods that need it.</param>
public sealed record ServerModView(
    Guid Id,
    string Source,
    string ProjectId,
    string VersionId,
    string Name,
    string VersionNumber,
    string Path,
    long Size,
    bool Dependency,
    ServerModState State,
    DateTimeOffset InstalledAt,
    IReadOnlyList<string> RequiredBy);

/// <summary>What a server takes from a mod catalog, and what it has.</summary>
/// <param name="Supported">The server's game takes files from a catalog (whatever its type).</param>
/// <param name="Catalogs">The catalogs the panel can ask for the server's game, in its manifest's order.</param>
/// <param name="CatalogsNeedingKey">Catalogs the game takes that the panel has no key for (CurseForge's is the administrator's).</param>
/// <param name="ProjectType">What its type takes: <c>mod</c> or <c>plugin</c>; null when its type takes nothing.</param>
/// <param name="GameVersion">The game's version the catalog's files are chosen for; null when not known yet.</param>
/// <param name="Unavailable">Why nothing can be added now (<c>mods.type_unsupported</c>, <c>mods.version_unknown</c>); null when it can.</param>
/// <param name="Modpacks">The catalog's modpacks install on the server's game (whatever its type: a pack sets it).</param>
/// <param name="Modpack">The modpack installed, if any.</param>
/// <param name="ModpackInstalling">The modpack an operation is installing, if any.</param>
/// <param name="WhileRunning">The game picks the catalog's files up while it runs: they change without stopping it (uMod's, Pulsar 1.0.14).</param>
/// <param name="Community">The catalog's name for the game (Thunderstore's <c>valheim</c>), which its pages' addresses take.</param>
public sealed record ModsView(
    bool Supported,
    IReadOnlyList<string> Catalogs,
    IReadOnlyList<string> CatalogsNeedingKey,
    string? ProjectType,
    string? Folder,
    IReadOnlyList<string> Loaders,
    string? GameVersion,
    string? Unavailable,
    IReadOnlyList<ServerModView> Installed,
    bool Modpacks = false,
    ModpackView? Modpack = null,
    ModpackView? ModpackInstalling = null,
    bool WhileRunning = false,
    string? Community = null);

public sealed record ModHitView(string ProjectId, string Slug, string Title, string? Description, string? Author, long Downloads, DateTimeOffset? Updated,
    bool Installed);

public sealed record ModSearchView(IReadOnlyList<ModHitView> Hits, int Total);

public sealed record ModVersionView(string Id, string Name, string VersionNumber, string VersionType, DateTimeOffset Published);

public sealed record ModVersionList(IReadOnlyList<ModVersionView> Versions);

public sealed record ModUpdateView(Guid ModId, string Name, string VersionNumber, string NewVersionId, string NewVersionNumber);

public sealed record ModUpdateList(IReadOnlyList<ModUpdateView> Updates);

/// <summary>
/// A server's mods and plugins from a catalog (Pulsar 1.0.9; docs/architecture/04, "Mods"): Modrinth or CurseForge,
/// filtered by the server's type (the loaders and folder its manifest names for that catalog) and game version. Installing
/// a project installs the newest version for the server, or the one chosen, with the projects it requires from the same
/// catalog; the node downloads the files, checked against the catalog's checksum, while the server is stopped. What is on
/// the server is recorded when the change starts and confirmed or rolled back with its operation.
/// </summary>
public sealed partial class ServerMods(
    IPulsarDbContext db,
    ModCatalogs catalogs,
    IAgentConnections connections,
    AgentSessionStore sessions,
    ServerOperations operations,
    IAuditLog audit,
    IRequestContext request,
    TimeProvider clock)
{
    public const int MaxModsPerServer = 300;
    public const int SearchPageSize = 20;

    /// <summary>Projects one install may bring: the one asked for and those it requires, recursively.</summary>
    public const int MaxProjectsPerInstall = 32;

    /// <param name="GameVersion">The game version the catalog's files are chosen for; null for a catalog whose files are not made per version.</param>
    /// <param name="Provided">Projects the game's addons are (Thunderstore's BepInEx pack): a dependency on one is met.</param>
    private sealed record Target(IModCatalog Catalog, ModSource Source, ModSourceDefinition Definition, ModTargetDefinition Kind, string? GameVersion,
        IReadOnlySet<string> Provided);

    /// <param name="Requires">The projects it requires, those named by a version only too.</param>
    private sealed record Planned(ModSource Source, CatalogVersion Version, CatalogFile File, string Path, bool Dependency, IReadOnlyList<string> Requires,
        string? Layout = null);

    private enum Change
    {
        Install,
        Remove,
        Update,
    }

    public async Task<Result<ModsView>> GetAsync(ServerId id, CancellationToken cancellationToken)
    {
        if (!await db.Servers.AnyAsync(s => s.Id == id, cancellationToken))
        {
            return ServerErrors.NotFound;
        }

        // Settled first: a pack settled now changes the server's type and versions, which the view is made from.
        await SettleAsync(id, cancellationToken);
        await SettleModpacksAsync(id, cancellationToken);

        // The packs before the server: a pack settled between the two reads is then seen installing, never installed on the old type.
        var packs = await db.ServerModpacks.AsNoTracking().Where(p => p.ServerId == id).ToListAsync(cancellationToken);
        var server = await db.Servers.AsNoTracking().Include(s => s.Variables).SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (server is null)
        {
            return ServerErrors.NotFound;
        }

        var manifest = await ManifestAsync(server, cancellationToken);
        var installed = await ViewsAsync(server.Id, cancellationToken);
        if (FirstOf(manifest.ModList) is not { } source)
        {
            return new ModsView(false, [], [], null, null, [], null, ModErrors.Unsupported.Code, installed);
        }

        var usable = new List<string>();
        var needingKey = new List<string>();
        foreach (var offered in manifest.ModList)
        {
            if (catalogs.For(offered.Source) is { } catalog)
            {
                (await catalog.IsConfiguredAsync(cancellationToken) ? usable : needingKey).Add(offered.Source);
            }
        }

        var values = Values(server, manifest);
        var kind = await KindAsync(server, source, values, cancellationToken);
        var version = GameVersion(server, source, values);
        var unavailable = kind is null ? (source.AddonTypes ? ModErrors.AddonMissing : ModErrors.TypeUnsupported).Code
            : source.Versioned && version is null ? ModErrors.VersionUnknown.Code : null;
        return new ModsView(true, usable, needingKey, kind?.ProjectType, kind?.Folder, kind?.LoaderList ?? [], version, unavailable, installed,
            manifest.ModList.Any(s => s.Modpacks is not null), ModpackViewOf(packs.FirstOrDefault(p => p.State == ServerModpackState.Installed)),
            ModpackViewOf(packs.FirstOrDefault(p => p.State == ServerModpackState.Installing)), source.WhileRunning, source.Community);
    }

    /// <summary>The catalog's projects the server can take, by relevance, a page of <see cref="SearchPageSize"/>.</summary>
    public async Task<Result<ModSearchView>> SearchAsync(ServerId id, string source, string? query, int offset, CancellationToken cancellationToken)
    {
        var server = await db.Servers.AsNoTracking().Include(s => s.Variables).SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (server is null)
        {
            return ServerErrors.NotFound;
        }

        var target = await TargetAsync(server, source, cancellationToken);
        if (!target.IsSuccess)
        {
            return target.Error!;
        }

        var text = query?.Trim();
        if (text is { Length: > 100 } || text?.Any(char.IsControl) == true)
        {
            return ModErrors.QueryInvalid;
        }

        return await CatalogAsync(async () =>
        {
            var found = await target.Value.Catalog.SearchAsync(text, target.Value.Kind.ProjectType, target.Value.Kind.LoaderList, target.Value.GameVersion,
                Math.Clamp(offset, 0, 10_000), SearchPageSize, cancellationToken, target.Value.Definition.Community, target.Value.Definition.Category);
            var installed = await db.ServerMods.AsNoTracking().Where(m => m.ServerId == server.Id && m.Source == target.Value.Source).Select(m => m.ProjectId)
                .ToListAsync(cancellationToken);
            return new ModSearchView([.. found.Hits.Select(h => new ModHitView(h.ProjectId, h.Slug, h.Title, h.Description, h.Author, h.Downloads, h.Updated,
                installed.Contains(h.ProjectId)))], found.Total);
        });
    }

    /// <summary>The project's versions the server can take, newest first.</summary>
    public async Task<Result<ModVersionList>> VersionsAsync(ServerId id, string source, string projectId, CancellationToken cancellationToken)
    {
        var server = await db.Servers.AsNoTracking().Include(s => s.Variables).SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (server is null)
        {
            return ServerErrors.NotFound;
        }

        var target = await TargetAsync(server, source, cancellationToken);
        if (!target.IsSuccess)
        {
            return target.Error!;
        }

        if (!IsCatalogId(projectId))
        {
            return ModErrors.NoVersion;
        }

        return await CatalogAsync(async () =>
        {
            var versions = await target.Value.Catalog.VersionsAsync(projectId, target.Value.Kind.LoaderList, target.Value.GameVersion, cancellationToken);
            return new ModVersionList([.. versions.Take(50).Select(v => new ModVersionView(v.Id, v.Name, v.VersionNumber, v.VersionType, v.Published))]);
        });
    }

    /// <summary>
    /// Installs the project (its newest version for the server, or <paramref name="versionId"/>), with the projects it
    /// requires that the server does not have; a project on the server already is replaced by that version.
    /// </summary>
    public async Task<Result<ModsView>> InstallAsync(ServerId id, string source, string projectId, string? versionId, CancellationToken cancellationToken)
    {
        await SettleAsync(id, cancellationToken);
        var server = await db.Servers.Include(s => s.Variables).SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (server is null)
        {
            return ServerErrors.NotFound;
        }

        if (!IsCatalogId(projectId) || (versionId is not null && !IsCatalogId(versionId)))
        {
            return ModErrors.NoVersion;
        }

        var prepared = await PrepareAsync(server, source, cancellationToken);
        if (!prepared.IsSuccess)
        {
            return prepared.Error!;
        }

        var (target, installed) = prepared.Value;
        var plan = await CatalogAsync(() => PlanAsync(target, installed, [(projectId, versionId, Dependency: false)], cancellationToken));
        if (!plan.IsSuccess)
        {
            return plan.Error!;
        }

        if (plan.Value.Count == 0)
        {
            return await GetAsync(id, cancellationToken); // that version is on the server already
        }

        return await ChangeAsync(server, installed, plan.Value, [], Change.Install, cancellationToken);
    }

    /// <summary>
    /// Brings mods to the newest version the catalog has for the server (all those with one, or <paramref name="modIds"/>),
    /// with any project a new version requires that the server does not have. A mod installed as another's dependency stays one.
    /// </summary>
    public async Task<Result<ModsView>> UpdateAsync(ServerId id, IReadOnlyList<ServerModId>? modIds, CancellationToken cancellationToken)
    {
        await SettleAsync(id, cancellationToken);
        var server = await db.Servers.Include(s => s.Variables).SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (server is null)
        {
            return ServerErrors.NotFound;
        }

        var installed = await db.ServerMods.Where(m => m.ServerId == server.Id).ToListAsync(cancellationToken);
        if (installed.Any(m => m.State != ServerModState.Installed))
        {
            return ModErrors.ChangeRunning;
        }

        if (modIds is not null && modIds.Any(m => installed.All(i => i.Id != m)))
        {
            return ModErrors.NotFound;
        }

        var chosen = installed.Where(m => modIds is null || modIds.Contains(m.Id)).ToList();
        var plan = new List<Planned>();
        foreach (var bySource in chosen.GroupBy(m => m.Source))
        {
            var target = await TargetAsync(server, SourceName(bySource.Key), cancellationToken);
            if (!target.IsSuccess)
            {
                // Updating all: a catalog the panel cannot ask now (no key), or whose addon is gone, has nothing newer to offer.
                if (modIds is null && (target.Error == ModErrors.CatalogNotConfigured || target.Error == ModErrors.AddonMissing))
                {
                    continue;
                }

                return target.Error!;
            }

            var planned = await CatalogAsync<List<Planned>>(async () =>
            {
                var latest = await target.Value.Catalog.LatestVersionsAsync([.. bySource.Select(m => new CatalogInstalled(m.ProjectId, m.VersionId, m.Hash))],
                    target.Value.Kind.LoaderList, target.Value.GameVersion, cancellationToken);
                var updates = bySource.Where(m => latest.TryGetValue(m.ProjectId, out var newer) && newer.Id != m.VersionId)
                    .Select(m => (m.ProjectId, (string?)latest[m.ProjectId].Id, m.Dependency)).ToList();
                return updates.Count == 0 ? new List<Planned>() : await PlanAsync(target.Value, installed, updates, cancellationToken);
            });
            if (!planned.IsSuccess)
            {
                return planned.Error!;
            }

            plan.AddRange(planned.Value);
        }

        if (plan.Count == 0)
        {
            return ModErrors.NoUpdates;
        }

        return await ChangeAsync(server, installed, plan, [], Change.Update, cancellationToken);
    }

    /// <summary>Removes a mod; one another installed mod requires stays (<c>mods.required_by</c>).</summary>
    public async Task<Result<ModsView>> RemoveAsync(ServerId id, ServerModId modId, CancellationToken cancellationToken)
    {
        await SettleAsync(id, cancellationToken);
        var server = await db.Servers.Include(s => s.Variables).SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (server is null)
        {
            return ServerErrors.NotFound;
        }

        var installed = await db.ServerMods.Where(m => m.ServerId == server.Id).ToListAsync(cancellationToken);
        if (installed.FirstOrDefault(m => m.Id == modId) is not { } mod)
        {
            return ModErrors.NotFound;
        }

        if (installed.Any(m => m.State != ServerModState.Installed))
        {
            return ModErrors.ChangeRunning;
        }

        if (installed.FirstOrDefault(m => m.Id != mod.Id && m.Requires.Contains(mod.ProjectId)) is { } dependent)
        {
            return ModErrors.RequiredBy(mod.Name, dependent.Name);
        }

        return await ChangeAsync(server, installed, [], [mod], Change.Remove, cancellationToken);
    }

    /// <summary>The installed mods with a newer version for the server, as their catalogs say (those the panel cannot ask now left out).</summary>
    public async Task<Result<ModUpdateList>> UpdatesAsync(ServerId id, CancellationToken cancellationToken)
    {
        var server = await db.Servers.AsNoTracking().Include(s => s.Variables).SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (server is null)
        {
            return ServerErrors.NotFound;
        }

        var installed = await db.ServerMods.AsNoTracking().Where(m => m.ServerId == server.Id && m.State == ServerModState.Installed)
            .ToListAsync(cancellationToken);
        var updates = new List<ModUpdateView>();
        foreach (var bySource in installed.GroupBy(m => m.Source))
        {
            var target = await TargetAsync(server, SourceName(bySource.Key), cancellationToken);
            if (!target.IsSuccess)
            {
                // A catalog the panel cannot ask now (no key), or whose addon is gone, has nothing newer to offer.
                if (target.Error == ModErrors.CatalogNotConfigured || target.Error == ModErrors.AddonMissing)
                {
                    continue;
                }

                return target.Error!;
            }

            var found = await CatalogAsync(async () =>
            {
                var latest = await target.Value.Catalog.LatestVersionsAsync([.. bySource.Select(m => new CatalogInstalled(m.ProjectId, m.VersionId, m.Hash))],
                    target.Value.Kind.LoaderList, target.Value.GameVersion, cancellationToken);
                return bySource.Where(m => latest.TryGetValue(m.ProjectId, out var newer) && newer.Id != m.VersionId)
                    .Select(m => new ModUpdateView(m.Id.Value, m.Name, m.VersionNumber, latest[m.ProjectId].Id, latest[m.ProjectId].VersionNumber)).ToList();
            });
            if (!found.IsSuccess)
            {
                return found.Error!;
            }

            updates.AddRange(found.Value);
        }

        return new ModUpdateList(updates);
    }

    /// <summary>
    /// A finished operation's outcome on the mods it changed: those it added are installed and those it deleted gone, or,
    /// when it did not succeed, the other way round. A write the node could not undo (<c>mods.left_partial</c>) may have
    /// taken the files it was removing or replacing: those are no longer taken as installed, so installing them again
    /// puts them back. Not saved.
    /// </summary>
    public static async Task CompletedAsync(IPulsarDbContext db, Operation operation, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(operation);
        if (operation.Type != OperationType.ModsChange || operation.IsActive)
        {
            return;
        }

        var changed = await db.ServerMods.Where(m => m.OperationId == operation.Id).ToListAsync(cancellationToken);
        var succeeded = operation.Status == OperationStatus.Succeeded;
        // A change its node lost (the agent stopped in the middle of it) may have deleted or replaced files already, with
        // nothing left to undo it: as a change that says it left the files partly changed, and as a modpack's.
        var partial = operation.ErrorCode is ModErrors.LeftPartialCode or "operation.interrupted";
        foreach (var mod in changed)
        {
            switch (mod.State, succeeded)
            {
                case (ServerModState.Installing, true):
                    mod.Installed(now);
                    break;
                case (ServerModState.Removing, true) or (ServerModState.Installing, false):
                    db.ServerMods.Remove(mod);
                    break;
                case (ServerModState.Removing, false) when partial:
                    db.ServerMods.Remove(mod);
                    break;
                case (ServerModState.Removing, false):
                    mod.Kept(now);
                    break;
            }
        }
    }

    /// <summary>
    /// Mods left changing by an operation that ended unheard of (a panel that stopped meanwhile) take its outcome; those
    /// whose operation is gone (deleted with the operations' history) are taken as not changed. Forgets everything the
    /// context tracks: called before the server a change goes on is loaded, never after (a server loaded before would be
    /// left detached, and the operation then saved without the server taken for it).
    /// </summary>
    private async Task SettleAsync(ServerId serverId, CancellationToken cancellationToken)
    {
        var ended = await db.Operations.AsNoTracking()
            .Where(o => o.ServerId == serverId && o.Type == OperationType.ModsChange && o.Status != OperationStatus.Queued
                && o.Status != OperationStatus.Running && db.ServerMods.Any(m => m.OperationId == o.Id))
            .ToListAsync(cancellationToken);
        var orphans = await db.ServerMods.Where(m => m.ServerId == serverId && m.State != ServerModState.Installed && m.OperationId == null)
            .ToListAsync(cancellationToken);
        if (ended.Count == 0 && orphans.Count == 0)
        {
            return;
        }

        foreach (var operation in ended)
        {
            await CompletedAsync(db, operation, clock.GetUtcNow(), cancellationToken);
        }

        foreach (var orphan in orphans)
        {
            if (orphan.State == ServerModState.Installing)
            {
                db.ServerMods.Remove(orphan);
            }
            else
            {
                orphan.Kept(clock.GetUtcNow());
            }
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // The node's report settled them meanwhile.
        }

        db.ChangeTracker.Clear();
    }

    /// <summary>The catalog and the mods for a change, the mods settled by the caller (<see cref="SettleAsync"/>) before it loaded the server.</summary>
    private async Task<Result<(Target Target, List<ServerMod> Installed)>> PrepareAsync(Server server, string source, CancellationToken cancellationToken)
    {
        var target = await TargetAsync(server, source, cancellationToken);
        if (!target.IsSuccess)
        {
            return target.Error!;
        }

        var installed = await db.ServerMods.Where(m => m.ServerId == server.Id).ToListAsync(cancellationToken);
        if (installed.Any(m => m.State != ServerModState.Installed))
        {
            return ModErrors.ChangeRunning;
        }

        return (target.Value, installed);
    }

    /// <summary>
    /// What an install or update brings: each version asked for (or the project's newest for the server, a release when
    /// there is one) and, recursively, each project it requires: the version required, or, when any will do, the newest
    /// unless the server has one. One that is installed in that version already is left out. Two projects needing one in
    /// different versions conflict (one that takes any gives way to the version another needs). <c>Dependency</c> says how
    /// each asked-for project is recorded; a project the server has keeps how it was recorded.
    /// </summary>
    private static async Task<Result<List<Planned>>> PlanAsync(Target target, IReadOnlyList<ServerMod> installed,
        IReadOnlyList<(string Project, string? Version, bool Dependency)> asked, CancellationToken cancellationToken)
    {
        var plan = new List<Planned>();
        var pending = new Queue<(string Project, string? Version, bool Dependency, string? NeededBy)>(asked.Select(a => (a.Project, a.Version, a.Dependency,
            (string?)null)));
        // Each project's version so far, and whether that version was needed (asked for by version, or a project asked for itself).
        var chosen = new Dictionary<string, (CatalogVersion Version, bool Exact)>(StringComparer.Ordinal);
        while (pending.TryDequeue(out var next))
        {
            var version = await ChooseAsync(target, next.Project, next.Version, cancellationToken);
            if (version is null)
            {
                return next.NeededBy is { } neededBy ? ModErrors.RequirementMissing(neededBy) : ModErrors.NoVersion;
            }

            var exact = next.Version is not null || next.NeededBy is null;
            if (chosen.TryGetValue(version.ProjectId, out var earlier))
            {
                if (earlier.Version.Id == version.Id)
                {
                    // Needed in that version now: no later requirement may take another in its place. Taken in any version
                    // before, it may have been left as the server has it: then that version is planned below.
                    chosen[version.ProjectId] = (earlier.Version, earlier.Exact || exact);
                    if (!exact || earlier.Exact || plan.Any(p => p.Version.ProjectId == version.ProjectId))
                    {
                        continue;
                    }
                }
                else if (!exact)
                {
                    continue;
                }
                else if (earlier.Exact)
                {
                    return ModErrors.VersionConflict(version.Name, earlier.Version.VersionNumber, version.VersionNumber);
                }
                else
                {
                    plan.RemoveAll(p => p.Version.ProjectId == version.ProjectId); // any version would do there: this one, then
                }
            }

            chosen[version.ProjectId] = (version, exact);
            var existing = installed.FirstOrDefault(m => m.Source == target.Source && m.ProjectId == version.ProjectId);
            if ((next.NeededBy is not null && next.Version is null && existing is not null) || existing?.VersionId == version.Id)
            {
                continue; // a requirement the server has (any version will do), or that version is installed
            }

            if (version.DistributionForbidden)
            {
                return ModErrors.DistributionForbidden(version.Name);
            }

            var file = version.Files.FirstOrDefault(f => f.Primary) ?? FirstOf(version.Files);
            var package = target.Kind.Layout is not null;
            if (file is null || (package
                    ? !ManifestValidator.ThunderstorePackagePattern().IsMatch(version.ProjectId) || file.Hash.Length != 0
                    : !ModFiles.IsFileName(file.FileName, target.Kind.ExtensionList) || !IsHash(file.Hash)))
            {
                return ModErrors.FileInvalid;
            }

            var requires = new List<string>();
            foreach (var dependency in version.Dependencies)
            {
                if (dependency.Type == "incompatible" && dependency.ProjectId is { } other
                    && installed.FirstOrDefault(m => m.Source == target.Source && m.ProjectId == other) is { } clash)
                {
                    return ModErrors.Incompatible(version.Name, clash.Name);
                }

                if (dependency.Type == "required" && (dependency.ProjectId ?? dependency.VersionId) is { } wanted && IsCatalogId(wanted)
                    && (dependency.ProjectId is null || !target.Provided.Contains(dependency.ProjectId)))
                {
                    // Named by its version only: its project is what the server records it needs.
                    if ((dependency.ProjectId ?? await ProjectOfAsync(target, wanted, cancellationToken)) is not { } project)
                    {
                        return ModErrors.RequirementMissing(version.Name);
                    }

                    requires.Add(project);
                    pending.Enqueue((project, dependency.VersionId, true, version.Name));
                }
            }

            // A package goes into its own folder of plugins (Thunderstore publishes no checksum: the node takes it from its hosts only).
            plan.Add(new Planned(target.Source, version, file with { Hash = file.Hash.ToLowerInvariant() },
                package ? $"{target.Kind.Folder}/plugins/{version.ProjectId}" : $"{target.Kind.Folder}/{file.FileName}",
                next.NeededBy is not null && existing is not null ? existing.Dependency : next.Dependency, [.. requires.Distinct(StringComparer.Ordinal)],
                target.Kind.Layout));
            if (plan.Count > MaxProjectsPerInstall)
            {
                return ModErrors.TooMany;
            }
        }

        return await KeptRequirementsAsync(target, installed, plan, cancellationToken) is { } conflict ? conflict : plan;
    }

    /// <summary>
    /// A mod the plan leaves on the server that needs, in its installed version, a project in a version other than the one
    /// the plan brings conflicts with it: its needs are asked of the catalog (a version the catalog no longer has says nothing).
    /// A package's needs are not: Thunderstore names the version a package was made with, and any newer one does (mod
    /// managers update them on their own).
    /// </summary>
    private static async Task<DomainError?> KeptRequirementsAsync(Target target, IReadOnlyList<ServerMod> installed, List<Planned> plan,
        CancellationToken cancellationToken)
    {
        if (target.Kind.Layout is not null)
        {
            return null;
        }

        var bringing = plan.ToDictionary(p => p.Version.ProjectId, p => p.Version, StringComparer.Ordinal);
        foreach (var kept in installed.Where(m => m.Source == target.Source && !bringing.ContainsKey(m.ProjectId)
                     && m.Requires.Any(bringing.ContainsKey)))
        {
            if (await target.Catalog.VersionAsync(kept.VersionId, cancellationToken) is not { } version)
            {
                continue;
            }

            foreach (var dependency in version.Dependencies.Where(d => d.Type == "required" && d.VersionId is not null))
            {
                var project = dependency.ProjectId ?? await ProjectOfAsync(target, dependency.VersionId!, cancellationToken);
                if (project is not null && bringing.TryGetValue(project, out var brought) && brought.Id != dependency.VersionId)
                {
                    var needed = await target.Catalog.VersionAsync(dependency.VersionId!, cancellationToken);
                    return ModErrors.VersionConflict(brought.Name, needed?.VersionNumber ?? dependency.VersionId!, brought.VersionNumber);
                }
            }
        }

        return null;
    }

    /// <summary>
    /// The version to install: the one asked for, which must be the project's and suit the server (never another in its
    /// place), else the project's newest that does (a release first). A project named by its slug finds the version asked
    /// for among its own.
    /// </summary>
    private static async Task<CatalogVersion?> ChooseAsync(Target target, string projectId, string? versionId, CancellationToken cancellationToken)
    {
        if (versionId is not null)
        {
            if (await target.Catalog.VersionAsync(versionId, cancellationToken) is { } asked && asked.ProjectId == projectId)
            {
                return Suits(target, asked) ? asked : null;
            }

            var own = await target.Catalog.VersionsAsync(projectId, target.Kind.LoaderList, target.GameVersion, cancellationToken);
            return own.FirstOrDefault(v => v.Id == versionId && Suits(target, v));
        }

        var versions = await target.Catalog.VersionsAsync(projectId, target.Kind.LoaderList, target.GameVersion, cancellationToken);
        var suitable = versions.Where(v => Suits(target, v)).ToList();
        return suitable.FirstOrDefault(v => v.VersionType == "release") ?? suitable.FirstOrDefault();
    }

    private static async Task<string?> ProjectOfAsync(Target target, string versionId, CancellationToken cancellationToken) =>
        (await target.Catalog.VersionAsync(versionId, cancellationToken))?.ProjectId;

    /// <summary>
    /// For the game version and one of the type's loaders (CurseForge names no loader on Bukkit plugins: their class says
    /// it); any of a catalog whose files are not made per game version (uMod's).
    /// </summary>
    private static bool Suits(Target target, CatalogVersion version) =>
        !target.Definition.Versioned
        || (target.GameVersion is { } gameVersion && version.GameVersions.Contains(gameVersion)
            && (version.Loaders.Any(l => target.Kind.LoaderList.Contains(l)) || (version.Loaders.Count == 0 && target.Kind.ProjectType == "plugin")));

    /// <summary>Records the change and has the node make it: <paramref name="add"/> put on the server, <paramref name="remove"/> deleted.</summary>
    private async Task<Result<ModsView>> ChangeAsync(Server server, List<ServerMod> installed, IReadOnlyList<Planned> add, IReadOnlyList<ServerMod> remove,
        Change change, CancellationToken cancellationToken)
    {
        // The game holds its mods open while it runs (Windows does not delete or replace a file in use), unless it picks
        // them up as they come and go (uMod's plugins; the node checks it again with its own manifest).
        var manifest = await ManifestAsync(server, cancellationToken);
        var paths = add.Select(a => a.Path).Concat(remove.Select(m => m.Path)).ToList();
        if (server.RuntimeState is not (ServerRuntimeState.Offline or ServerRuntimeState.Crashed) && !ModFiles.WhileRunning(manifest, paths))
        {
            return ServerErrors.MustBeStopped;
        }

        if (connections.Find(server.NodeId) is not { } agent || !sessions.IsActive(agent.SessionId))
        {
            return NodeErrors.NotConnected;
        }

        if (!agent.Capabilities.Contains(AgentCapabilities.ChangeMods)
            || (add.Any(a => a.Source == ModSource.Umod) && !agent.Capabilities.Contains(AgentCapabilities.UmodPlugins))
            || (add.Any(a => a.Layout is not null) && !agent.Capabilities.Contains(AgentCapabilities.ThunderstorePackages)))
        {
            return ModErrors.Unsupported with { Message = "The server's node has an agent too old to install these mods: update it." };
        }

        // A project installed in another version is replaced; another project in the same file cannot be.
        var replaced = installed.Where(m => add.Any(a => a.Source == m.Source && a.Version.ProjectId == m.ProjectId)).ToList();
        foreach (var planned in add)
        {
            if (installed.FirstOrDefault(m => string.Equals(m.Path, planned.Path, StringComparison.OrdinalIgnoreCase)
                    && (m.Source != planned.Source || m.ProjectId != planned.Version.ProjectId)) is { } taken)
            {
                return ModErrors.PathTaken(taken.Path);
            }
        }

        var leaving = remove.Concat(replaced).ToList();
        if (installed.Count - leaving.Count + add.Count > MaxModsPerServer || add.Count + leaving.Count > ChangeModsCommand.MaxFiles)
        {
            return ModErrors.TooMany;
        }

        var now = clock.GetUtcNow();
        var operation = Operation.Create(OperationType.ModsChange, server.NodeId, server.Id, request.UserId, OperationRequester.User, now);
        var command = new ChangeModsCommand(server.Id.Value,
            [.. add.Select(a => new ModDownload(a.Path, a.File.Url, a.File.Hash, a.File.Size, a.Layout))],
            // A file replaced under the same name (uMod's plugins keep theirs) is removed too: the node then knows it is the panel's.
            [.. leaving.Select(m => m.Path).Distinct(StringComparer.OrdinalIgnoreCase)]);
        var names = add.Count == 0 ? [] : await NamesAsync(add, cancellationToken);
        var run = await operations.RunAsync(server, operation, command, beforeSave: () =>
        {
            foreach (var planned in add)
            {
                db.ServerMods.Add(ServerMod.Installing(server.Id, planned.Source, planned.Version.ProjectId, planned.Version.Id,
                    names.GetValueOrDefault((planned.Source, planned.Version.ProjectId), planned.Version.Name), planned.Version.VersionNumber, planned.Path,
                    planned.File.Hash, planned.File.Size, planned.Dependency, planned.Requires, operation.Id, now));
            }

            foreach (var mod in leaving)
            {
                mod.Removing(operation.Id, now);
            }

            audit.Record(change switch
            {
                Change.Install => AuditActions.Server.ModsInstallRequested,
                Change.Update => AuditActions.Server.ModsUpdateRequested,
                _ => AuditActions.Server.ModsRemoveRequested,
            }, metadata: new
            {
                added = add.Select(a => new { source = SourceName(a.Source), project = a.Version.ProjectId, version = a.Version.VersionNumber, file = a.Path })
                    .ToArray(),
                removed = leaving.Select(m => new { source = SourceName(m.Source), project = m.ProjectId, version = m.VersionNumber, file = m.Path }).ToArray(),
            }).WithServer(server.Id, server.NodeId);
        }, cancellationToken);
        if (!run.IsSuccess)
        {
            db.ChangeTracker.Clear();
            return run.Error!;
        }

        // Refused by the node at once: nothing changed.
        if (!run.Value.IsActive)
        {
            await CompletedAsync(db, run.Value, clock.GetUtcNow(), cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }

        return await GetAsync(server.Id, cancellationToken);
    }

    /// <summary>The projects' titles (a version's own name is often only its number).</summary>
    private async Task<Dictionary<(ModSource, string), string>> NamesAsync(IReadOnlyList<Planned> add, CancellationToken cancellationToken)
    {
        var names = new Dictionary<(ModSource, string), string>();
        foreach (var bySource in add.GroupBy(a => a.Source))
        {
            try
            {
                var catalog = catalogs.For(SourceName(bySource.Key))!;
                var projects = await catalog.ProjectsAsync([.. bySource.Select(a => a.Version.ProjectId).Distinct(StringComparer.Ordinal)], cancellationToken);
                foreach (var project in projects)
                {
                    names.TryAdd((bySource.Key, project.Id), project.Title);
                }
            }
            catch (ModCatalogUnavailableException)
            {
                // their versions' names will do
            }
        }

        return names;
    }

    private async Task<Result<Target>> TargetAsync(Server server, string source, CancellationToken cancellationToken)
    {
        var manifest = await ManifestAsync(server, cancellationToken);
        if (manifest.ModList.FirstOrDefault(s => s.Source == source) is not { } definition || catalogs.For(source) is not { } catalog
            || SourceOf(source) is not { } modSource)
        {
            return ModErrors.Unsupported;
        }

        if (!await catalog.IsConfiguredAsync(cancellationToken))
        {
            return ModErrors.CatalogNotConfigured;
        }

        var values = Values(server, manifest);
        if (await KindAsync(server, definition, values, cancellationToken) is not { } kind)
        {
            return definition.AddonTypes ? ModErrors.AddonMissing : ModErrors.TypeUnsupported;
        }

        var version = GameVersion(server, definition, values);
        var provided = manifest.AddonList.Select(a => a.Source).OfType<ThunderstoreSource>().Select(t => t.Package).ToHashSet(StringComparer.Ordinal);
        return version is null && definition.Versioned ? ModErrors.VersionUnknown : new Target(catalog, modSource, definition, kind, version, provided);
    }

    /// <summary>
    /// What the server takes from the catalog: what its type variable's option takes, or (Pulsar 1.0.14) what the addon it
    /// has among the catalog's types takes; null when nothing.
    /// </summary>
    private async Task<ModTargetDefinition?> KindAsync(Server server, ModSourceDefinition source, IReadOnlyDictionary<string, string?> values,
        CancellationToken cancellationToken)
    {
        if (!source.AddonTypes)
        {
            return source.TypeVar is { } typeVar && values.GetValueOrDefault(typeVar) is { } type ? source.Types.GetValueOrDefault(type) : null;
        }

        var addons = await db.ServerAddons.AsNoTracking().Where(a => a.ServerId == server.Id).Select(a => a.Key).ToListAsync(cancellationToken);
        return source.Types.Where(t => addons.Contains(t.Key)).Select(t => t.Value).FirstOrDefault();
    }

    /// <summary>A catalog's source as manifests and the API name it.</summary>
    internal static string SourceName(ModSource source) => source switch
    {
        ModSource.CurseForge => ModSourceDefinition.CurseForge,
        ModSource.Umod => ModSourceDefinition.Umod,
        ModSource.Thunderstore => ModSourceDefinition.Thunderstore,
        _ => ModSourceDefinition.Modrinth,
    };

    internal static ModSource? SourceOf(string source) => source switch
    {
        ModSourceDefinition.Modrinth => ModSource.Modrinth,
        ModSourceDefinition.CurseForge => ModSource.CurseForge,
        ModSourceDefinition.Umod => ModSource.Umod,
        ModSourceDefinition.Thunderstore => ModSource.Thunderstore,
        _ => null,
    };

    /// <summary>A catalog's checksum: SHA-512 (Modrinth's) or SHA-1 (CurseForge's), as hex.</summary>
    private static bool IsHash(string hash) => hash.Length is 128 or 40 && hash.All(char.IsAsciiHexDigit);

    /// <summary>The version the last install reported ("latest" stands for it), else the one set, unless that is "latest".</summary>
    private static string? GameVersion(Server server, ModSourceDefinition source, IReadOnlyDictionary<string, string?> values) =>
        !source.Versioned ? null
        : server.GameVersion ?? (source.VersionVar is { } versionVar && values.GetValueOrDefault(versionVar) is { Length: > 0 } set
            && set != MinecraftServerStep.Latest ? set : null);

    /// <summary>
    /// The server's values of its variables that are not secret, over the manifest's defaults: what a catalog reads (its
    /// type and version variables). Not checked as a start's are: a secret the game requires (Valheim's password) is kept
    /// protected, and a catalog never needs it.
    /// </summary>
    private static Dictionary<string, string?> Values(Server server, GameManifest manifest)
    {
        var set = server.Variables.Where(v => v.ProtectedValue is null).ToDictionary(v => v.Key, v => (string?)v.Value, StringComparer.Ordinal);
        return manifest.VariableList.Where(v => !v.Secret).ToDictionary(v => v.Key,
            v => set.TryGetValue(v.Key, out var value) ? value : v.Default is { } fallback ? VariableValues.FromJson(fallback) : null, StringComparer.Ordinal);
    }

    private async Task<List<ServerModView>> ViewsAsync(ServerId serverId, CancellationToken cancellationToken)
    {
        var mods = await db.ServerMods.AsNoTracking().Where(m => m.ServerId == serverId).OrderBy(m => m.Name).ToListAsync(cancellationToken);
        return [.. mods.Select(m => new ServerModView(m.Id.Value, SourceName(m.Source), m.ProjectId, m.VersionId, m.Name, m.VersionNumber, m.Path, m.Size, m.Dependency, m.State,
            m.InstalledAt, [.. mods.Where(o => o.Id != m.Id && o.Requires.Contains(m.ProjectId)).Select(o => o.Name)]))];
    }

    /// <summary>The server's manifest as its node's platform reads it (1.1.0: V Rising's mods are Windows nodes' alone).</summary>
    private async Task<GameManifest> ManifestAsync(Server server, CancellationToken cancellationToken)
    {
        var template = await db.GameTemplates.AsNoTracking().SingleAsync(t => t.Id == server.TemplateId, cancellationToken);
        var node = await db.Nodes.AsNoTracking().SingleOrDefaultAsync(n => n.Id == server.NodeId, cancellationToken);
        return ServerSpecs.Parse(template).ForPlatform(node?.Platform ?? NodePlatforms.Windows);
    }

    private static async Task<Result<T>> CatalogAsync<T>(Func<Task<Result<T>>> call)
    {
        try
        {
            return await call();
        }
        catch (ModCatalogUnavailableException ex)
        {
            return ex.NotConfigured ? ModErrors.CatalogNotConfigured : ex.Busy ? ModErrors.CatalogBusy : ModErrors.CatalogUnavailable(ex.Message);
        }
    }

    private static async Task<Result<T>> CatalogAsync<T>(Func<Task<T>> call) => await CatalogAsync<T>(async () => (Result<T>)await call());

    private static T? FirstOf<T>(IReadOnlyList<T> list) where T : class => list.Count > 0 ? list[0] : null;

    /// <summary>A catalog's id or slug: letters, digits, '-', '_' and (a uMod version, Pulsar 1.0.14) '.' between them.</summary>
    private static bool IsCatalogId(string? id) =>
        id is { Length: > 0 and <= ServerMod.MaxIdLength } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
        && !id.StartsWith('.') && !id.EndsWith('.') && !id.Contains("..", StringComparison.Ordinal);
}
