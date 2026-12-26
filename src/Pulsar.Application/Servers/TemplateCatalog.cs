using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Pulsar.Application.Abstractions;
using Pulsar.Application.Audit;
using Pulsar.Domain.Audit;
using Pulsar.Domain.Common;
using Pulsar.Domain.Servers;
using Pulsar.Manifests;

namespace Pulsar.Application.Servers;

public sealed class TemplateOptions
{
    /// <summary>Directory with the bundled manifests (<c>games/&lt;key&gt;/manifest.json</c>), copied next to the panel.</summary>
    public string BundledDirectory { get; set; } = Path.Combine(AppContext.BaseDirectory, "games");

    /// <summary>
    /// Offers Pulsar's test game (<c>games/_test</c>): development and CI only. It runs on agents started with the test
    /// game server, which production agents never are.
    /// </summary>
    public bool EnableTestGame { get; set; }
}

/// <summary>Registers the manifests shipped with the panel (at startup, after the database is ready).</summary>
public interface IBundledTemplates
{
    Task RegisterBundledAsync(CancellationToken cancellationToken);
}

/// <param name="Platforms">The nodes its servers may be on: <c>windows-x64</c>, <c>linux-x64</c>.</param>
public sealed record TemplateView(Guid Id, string Key, string Version, string Name, string? Description, bool IsTestGame, TemplateSource Source,
    IReadOnlyList<string> Platforms);

public sealed record TemplateOption(string Value, string Label);

/// <summary>A manifest variable as forms need it (docs/architecture/04, "Variables").</summary>
public sealed record TemplateVariable(
    string Key,
    string Label,
    VariableType Type,
    string? Default,
    bool Required,
    bool Secret,
    bool UserEditable,
    string? Pattern,
    int? MaxLength,
    decimal? Min,
    decimal? Max,
    IReadOnlyList<TemplateOption> Options,
    string? Description,
    TemplateWorkshop? Workshop = null,
    TemplateCurseForge? CurseForge = null,
    TemplateReforgerWorkshop? ReforgerWorkshop = null);

/// <summary>The variable lists Steam Workshop items of <paramref name="AppId"/>, separated by <paramref name="Separator"/>.</summary>
public sealed record TemplateWorkshop(long AppId, string Separator);

/// <summary>The variable lists CurseForge projects of the game (Pulsar 1.0.14).</summary>
public sealed record TemplateCurseForge(int GameId, string Separator);

/// <summary>The variable lists mods of Arma Reforger's Workshop (Pulsar 1.0.14).</summary>
public sealed record TemplateReforgerWorkshop(string Separator);

/// <param name="Follows">The port this one comes with (its port number plus <paramref name="Offset"/>): not chosen on its own.</param>
public sealed record TemplatePort(string Name, string Label, IReadOnlyList<PortProtocol> Protocols, int Default, bool Required, string? Description,
    string? Follows = null, int? Offset = null);

/// <summary>Everything a user needs to create a server from a template, and what importing it would allow.</summary>
public sealed record TemplateDetails(
    TemplateView Template,
    int? MinDiskGb,
    int? MinMemoryMb,
    IReadOnlyList<TemplateVariable> Variables,
    IReadOnlyList<TemplatePort> Ports,
    bool AllowExtraArguments,
    bool CanUpdate,
    TemplateCapabilities Capabilities);

/// <summary>What a manifest makes every node do (docs/architecture/04, "Trust model"): shown before importing it.</summary>
/// <param name="Executable">The program of its first platform.</param>
/// <param name="SteamAppIds">The Steam apps it installs.</param>
/// <param name="ConfigFiles">The files it writes settings to.</param>
/// <param name="ConsoleMode">How its console is reached.</param>
/// <param name="AddonSources">Where its addons come from.</param>
/// <param name="Programs">Every program it starts: each platform's, and what an install step runs to update the game.</param>
/// <param name="Downloads">Everywhere its install and update steps download from, Steam apart.</param>
/// <param name="Commands">Every command it sends to the game's console by itself or for a panel action: once ready, to stop, to save before a backup, to announce, for a player.</param>
/// <param name="PrivatePaths">Files and folders of the server it keeps out of the file manager and of backups.</param>
/// <param name="HttpPorts">Ports the node reserves an HTTP address for.</param>
/// <param name="RepeatedCommands">Commands an agent sends again and again until something happens, apart from <paramref name="Commands"/> (sent once): the backup's save query.</param>
public sealed record TemplateCapabilities(
    string Executable,
    IReadOnlyList<int> SteamAppIds,
    IReadOnlyList<string> ConfigFiles,
    ManifestConsoleMode ConsoleMode,
    IReadOnlyList<string>? AddonSources = null,
    IReadOnlyList<string>? Programs = null,
    IReadOnlyList<string>? Downloads = null,
    IReadOnlyList<string>? Commands = null,
    IReadOnlyList<string>? PrivatePaths = null,
    IReadOnlyList<string>? HttpPorts = null,
    IReadOnlyList<TemplateRepeatedCommand>? RepeatedCommands = null);

/// <summary>A console command the agent repeats every <paramref name="EverySeconds"/> seconds until the game confirms a backup's save.</summary>
public sealed record TemplateRepeatedCommand(string Command, int EverySeconds);

/// <summary>
/// A manifest about to be imported: its errors, or what it is and how it differs from the version new servers get now.
/// </summary>
/// <remarks>
/// Which version new servers get is per platform: a server is made from the newest version that runs on its node's platform
/// (a game may have 2.0.0 for Windows and 1.5.0 for Linux). <paramref name="Platforms"/> says it for each platform the import
/// runs on; the other fields summarize it.
/// </remarks>
/// <param name="PreviousVersion">
/// The version the diff is against: the highest one this import replaces (on the platforms where it becomes the offered one),
/// or, when it replaces none of them, the highest one new servers keep getting. Null when there is none to compare with.
/// When the version is already registered (<paramref name="AlreadyImported"/>), it is that registered copy: nothing is
/// replaced or offered, and the diff only shows how the previewed content differs from it.
/// </param>
/// <param name="ChangedSections">The sections that differ from <paramref name="PreviousVersion"/>.</param>
/// <param name="BecomesOffered">Whether it becomes the version offered on every platform it runs on (one platform alone: see <paramref name="Platforms"/>).</param>
/// <param name="Platforms">For each platform the manifest runs on, the version new servers get now and whether the import would be it.</param>
public sealed record TemplateImportPreview(
    bool Valid,
    IReadOnlyList<ManifestError> Errors,
    TemplateDetails? Details,
    bool AlreadyImported,
    string? PreviousVersion,
    IReadOnlyList<string> ChangedSections,
    bool BecomesOffered,
    IReadOnlyList<TemplatePlatformOffer> Platforms);

/// <summary>What an import changes for the nodes of one platform.</summary>
/// <param name="Platform">A node platform the manifest runs on (<c>windows-x64</c>, <c>linux-x64</c>).</param>
/// <param name="OfferedNow">The version new servers on that platform are made from today (the import's own version left out); null when the game has none for it.</param>
/// <param name="BecomesOffered">Whether the import, once imported, would be that version (it is higher than <paramref name="OfferedNow"/>).</param>
public sealed record TemplatePlatformOffer(string Platform, string? OfferedNow, bool BecomesOffered);

/// <summary>Game templates (docs/architecture/04): the bundled ones, registered at startup, and imported ones.</summary>
public sealed partial class TemplateCatalog(IPulsarDbContext db, TemplateOptions options, IAuditLog audit, TimeProvider clock,
    ILogger<TemplateCatalog> logger) : IBundledTemplates
{
    public async Task<IReadOnlyList<TemplateView>> ListAsync(CancellationToken cancellationToken)
    {
        var templates = await db.GameTemplates.AsNoTracking().OrderBy(t => t.Name).ThenBy(t => t.Version).ToListAsync(cancellationToken);
        return [.. templates.Where(IsOffered).Select(View)];
    }

    // Read the catalog once, even when a quota spans several agents with different capabilities.
    internal async Task<IReadOnlyList<(GameTemplate Template, GameManifest Manifest)>> OfferedGamesAsync(CancellationToken cancellationToken)
    {
        var templates = await db.GameTemplates.AsNoTracking().OrderBy(t => t.Name).ThenBy(t => t.Version).ToListAsync(cancellationToken);
        var offered = new List<(GameTemplate, GameManifest)>();
        foreach (var template in templates.Where(IsOffered))
        {
            // A stored version that no longer passes validation cannot be selected. Other games remain usable.
            var parsed = ManifestParser.Parse(Encoding.UTF8.GetBytes(template.Content));
            if (parsed.IsValid)
            {
                offered.Add((template, parsed.Manifest!));
            }
        }

        return offered;
    }

    public async Task<Result<TemplateDetails>> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var template = await FindOfferedAsync(id, cancellationToken);
        return template is null ? ServerErrors.TemplateNotFound : Details(template, ServerSpecs.Parse(template));
    }

    /// <summary>Checks a manifest without importing it: the administrator reviews what it would allow first.</summary>
    public async Task<TemplateImportPreview> PreviewAsync(string content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        var result = ManifestParser.Parse(Encoding.UTF8.GetBytes(content), asWritten: true);
        if (!result.IsValid)
        {
            return new TemplateImportPreview(false, result.Errors, null, false, null, [], false, []);
        }

        var manifest = result.Manifest!;
        var versions = await db.GameTemplates.AsNoTracking().Where(t => t.Key == manifest.Key).ToListAsync(cancellationToken);
        var exists = versions.Any(t => t.Version == manifest.Version);
        var (platforms, reference, everywhere) = PreviewOffers(versions, manifest.Platforms, manifest.Version);
        var preview = GameTemplate.Create(manifest.Key, manifest.Version, manifest.SchemaVersion, manifest.Name, manifest.Description,
            TemplateSource.Imported, content, result.Sha256, clock.GetUtcNow(), manifest.Platforms);
        return new TemplateImportPreview(true, [], Details(preview, manifest), exists, reference?.Version,
            reference is null ? [] : ChangedSections(reference.Content, content), everywhere, platforms);
    }

    /// <summary>
    /// The version new servers are made from: the highest by semantic order (<see cref="GameTemplate.CompareVersions"/>, what the
    /// template picker offers), whatever the order the versions were imported in; and whether <paramref name="version"/> would
    /// be it once imported. The version itself is left out of the comparison (<see cref="PreviewOffers"/> does not use this for a
    /// version already registered).
    /// With a <paramref name="platform"/>, only the versions that run on it count (a game's versions can differ in platforms).
    /// </summary>
    internal static (GameTemplate? Offered, bool BecomesOffered) OfferedVersion(IEnumerable<GameTemplate> versions, string version, string? platform = null)
    {
        var offered = versions.Where(t => t.Version != version && (platform is null || t.RunsOn(platform)))
            .MaxBy(t => t.Version, Comparer<string>.Create(GameTemplate.CompareVersions));
        return (offered, offered is null || GameTemplate.CompareVersions(version, offered.Version) > 0);
    }

    /// <summary>
    /// What importing <paramref name="version"/> changes on each of its <paramref name="platforms"/>, and the version to diff it
    /// against: the highest of those it replaces (where it becomes the offered one); when it replaces none, the highest of those
    /// new servers keep getting. Whether it becomes the offered version on every platform is the third value.
    /// A version that is already registered cannot be imported, so it changes nothing: no platforms, never offered, and the
    /// registered copy of that same version as the one to diff against (to show what differs, as information only).
    /// </summary>
    internal static (IReadOnlyList<TemplatePlatformOffer> Platforms, GameTemplate? Reference, bool BecomesOfferedEverywhere) PreviewOffers(
        IReadOnlyList<GameTemplate> versions, IReadOnlyList<string> platforms, string version)
    {
        if (versions.FirstOrDefault(t => t.Version == version) is { } registered)
        {
            return ([], registered, false);
        }

        var offers = platforms.Select(platform => (Platform: platform, Offer: OfferedVersion(versions, version, platform))).ToList();
        var becoming = offers.Where(o => o.Offer.BecomesOffered).ToList();
        var comparer = Comparer<string>.Create(GameTemplate.CompareVersions);
        var reference = (becoming.Count > 0 ? becoming : offers).Select(o => o.Offer.Offered).OfType<GameTemplate>()
            .MaxBy(t => t.Version, comparer);
        return ([.. offers.Select(o => new TemplatePlatformOffer(o.Platform, o.Offer.Offered?.Version, o.Offer.BecomesOffered))], reference,
            offers.Count > 0 && becoming.Count == offers.Count);
    }

    /// <summary>Imports a manifest (<c>template.manage</c>): a new key, or a new version of one; versions never change.</summary>
    public async Task<Result<TemplateDetails>> ImportAsync(string content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        var bytes = Encoding.UTF8.GetBytes(content);
        var result = ManifestParser.Parse(bytes, asWritten: true);
        if (!result.IsValid)
        {
            return ServerErrors.InvalidManifest(string.Join("; ", result.Errors));
        }

        var manifest = result.Manifest!;
        if (manifest.Key == ManifestValidator.TestGameKey)
        {
            return ServerErrors.InvalidManifest($"'{ManifestValidator.TestGameKey}' is reserved for Pulsar's test game.");
        }

        if (await db.GameTemplates.AnyAsync(t => t.Key == manifest.Key && t.Version == manifest.Version, cancellationToken))
        {
            return ServerErrors.TemplateVersionExists;
        }

        var template = GameTemplate.Create(manifest.Key, manifest.Version, manifest.SchemaVersion, manifest.Name, manifest.Description,
            TemplateSource.Imported, content, result.Sha256, clock.GetUtcNow(), manifest.Platforms);
        db.GameTemplates.Add(template);
        audit.Record(AuditActions.Template.Imported, metadata: new
        {
            manifest.Key,
            manifest.Version,
            sha256 = Convert.ToHexStringLower(result.Sha256),
            executable = manifest.FirstRuntime?.Executable,
            platforms = manifest.Platforms,
        });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            return ServerErrors.TemplateVersionExists;
        }

        LogImported(manifest.Key, manifest.Version);
        return Details(template, manifest);
    }

    /// <summary>A template servers can be created from (the test game only while it is enabled).</summary>
    public async Task<GameTemplate?> FindOfferedAsync(Guid id, CancellationToken cancellationToken)
    {
        var template = await db.GameTemplates.AsNoTracking().SingleOrDefaultAsync(t => t.Id == new Domain.Common.TemplateId(id), cancellationToken);
        return template is not null && IsOffered(template) ? template : null;
    }

    /// <summary>
    /// Registers every valid bundled manifest that is not registered yet. A registered key + version is immutable: if the
    /// file changed without a new version, the stored one is kept and the mismatch is logged.
    /// </summary>
    public async Task RegisterBundledAsync(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(options.BundledDirectory))
        {
            LogNoBundledDirectory(options.BundledDirectory);
            return;
        }

        var existing = await db.GameTemplates.ToListAsync(cancellationToken);
        var added = 0;
        foreach (var file in Directory.EnumerateFiles(options.BundledDirectory, "manifest.json", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var bytes = await File.ReadAllBytesAsync(file, cancellationToken);
            var result = ManifestParser.Parse(bytes, asWritten: true);
            if (!result.IsValid)
            {
                LogInvalidManifest(file, string.Join("; ", result.Errors));
                continue;
            }

            var manifest = result.Manifest!;
            if (manifest.Key == ManifestValidator.TestGameKey && !options.EnableTestGame)
            {
                continue;
            }

            var stored = existing.FirstOrDefault(t => t.Key == manifest.Key && t.Version == manifest.Version);
            if (stored is not null)
            {
                if (!stored.ContentSha256.AsSpan().SequenceEqual(result.Sha256))
                {
                    LogChangedWithoutVersion(manifest.Key, manifest.Version);
                }

                continue;
            }

            db.GameTemplates.Add(GameTemplate.Create(manifest.Key, manifest.Version, manifest.SchemaVersion, manifest.Name, manifest.Description,
                TemplateSource.Bundled, Encoding.UTF8.GetString(bytes), result.Sha256, clock.GetUtcNow(), manifest.Platforms));
            added++;
        }

        if (added > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
            LogRegistered(added);
        }
    }

    private bool IsOffered(GameTemplate template) => Offers(template.Key);

    /// <summary>Whether this panel offers the game <paramref name="key"/> (the test game only where it is enabled).</summary>
    public bool Offers(string key) => key != ManifestValidator.TestGameKey || options.EnableTestGame;

    internal static TemplateView View(GameTemplate t) =>
        new(t.Id.Value, t.Key, t.Version, t.Name, t.Description, t.Key == ManifestValidator.TestGameKey, t.Source, t.Platforms);

    internal static TemplateDetails Details(GameTemplate template, GameManifest manifest)
    {
        var runtime = manifest.FirstRuntime!;
        var steps = (manifest.Install?.Steps ?? []).Concat(manifest.Update?.Steps ?? []).ToList();
        var runtimes = manifest.Platforms.Where(manifest.Runtime.ContainsKey).Select(p => (Platform: p, Runtime: manifest.Runtime[p])).ToList();
        return new TemplateDetails(View(template), manifest.Requirements?.MinDiskGb, manifest.Requirements?.MinMemoryMb,
            [.. manifest.VariableList.Select(Variable)],
            [.. manifest.PortList.Select(p => new TemplatePort(p.Name, p.Label, p.Protocols, p.Default, p.Required, p.Description, p.Follows?.Port, p.Follows?.Offset))],
            runtime.AllowExtraArguments, manifest.Update is not null,
            new TemplateCapabilities(runtime.Executable, [.. steps.OfType<SteamCmdStep>().SelectMany(s => s.LinuxAppId is { } linux ? [s.AppId, linux] : new[] { s.AppId }).Distinct()],
                [.. manifest.ConfigFileList.Select(f => f.Path)], runtime.Console.Mode,
                [.. manifest.AddonList.Select(a => a.Source switch
                {
                    GitHubReleaseSource github => $"github.com/{github.Repo}",
                    ThunderstoreSource package => $"thunderstore.io/{package.Package}",
                    _ => a.Key,
                }).Distinct()],
                Programs: [.. runtimes.Select(r => runtimes.Count == 1 ? r.Runtime.Executable : $"{r.Platform}: {r.Runtime.Executable}")
                    .Concat(steps.OfType<GitHubReleaseStep>().Where(s => s.Updater is not null).Select(s => s.Updater!.Executable)).Distinct()],
                Downloads: [.. steps.Select(s => s switch
                {
                    GitHubReleaseStep release => $"github.com/{release.Repo}",
                    MinecraftServerStep => "Minecraft: Java Edition (Mojang, Adoptium, and the server type's own site)",
                    MinecraftBedrockStep => "Minecraft: Bedrock Edition (minecraft.net)",
                    DotnetRuntimeStep dotnet => $".NET runtime {dotnet.Channel} (Microsoft)",
                    VintageStoryServerStep => "Vintage Story (vintagestory.at)",
                    FactorioServerStep => "Factorio (factorio.com)",
                    JavaRuntimeStep java => $"Java {java.Major} runtime (Eclipse Temurin, Adoptium)",
                    DownloadStep download => string.Join(", ", new[] { download.Url, download.LinuxUrl }.OfType<string>()
                        .Select(u => Uri.TryCreate(u, UriKind.Absolute, out var uri) ? uri.IdnHost : u).Distinct(StringComparer.OrdinalIgnoreCase)),
                    _ => null,
                }).OfType<string>().Distinct()],
                Commands: [.. Commands(manifest, runtimes.Select(r => r.Runtime)).Distinct()],
                PrivatePaths: [.. runtimes.SelectMany(r => r.Runtime.Console.PrivatePaths ?? []).Distinct()],
                HttpPorts: [.. manifest.PortList.Where(p => p.Http).Select(p => p.Name)],
                RepeatedCommands: manifest.Backup?.Save is { Poll: { } poll } save ? [new TemplateRepeatedCommand(poll, save.PollSeconds)] : []));
    }

    /// <summary>Every console command the manifest holds, as it writes them (placeholders included), in the order they are used.</summary>
    private static IEnumerable<string> Commands(GameManifest manifest, IEnumerable<RuntimeDefinition> runtimes)
    {
        foreach (var command in Texts(manifest.Ready?.Commands ?? []))
        {
            yield return command;
        }

        foreach (var stop in runtimes.Select(r => r.Stop).Prepend(manifest.Stop).OfType<StopDefinition>())
        {
            foreach (var step in stop.Steps)
            {
                if (step is ConsoleCommandStop { Command: var console })
                {
                    yield return console;
                }
                else if (step is RconCommandStop { Command: var rcon })
                {
                    yield return rcon;
                }
            }
        }

        foreach (var command in (manifest.Backup?.Save?.Commands ?? []).Concat(manifest.Backup?.Save?.Resume ?? []))
        {
            yield return command;
        }

        var players = manifest.Commands?.Players;
        foreach (var command in (string?[])[manifest.Commands?.Broadcast, players?.Kick, players?.Ban, players?.Unban, players?.WhitelistAdd,
            players?.WhitelistRemove, players?.AdminAdd, players?.AdminRemove])
        {
            if (command is not null)
            {
                yield return command;
            }
        }

        static IEnumerable<string> Texts(IEnumerable<ArgumentTemplate> templates) => templates.SelectMany(t => t switch
        {
            ArgumentText text => [text.Text],
            ArgumentCondition condition => Texts(condition.Then).Concat(Texts(condition.Else ?? [])),
            _ => Enumerable.Empty<string>(),
        });
    }

    internal static TemplateVariable Variable(VariableDefinition v) => new(v.Key, v.Label, v.Type,
        v.Default is { } value ? VariableValues.FromJson(value) : null, v.Required, v.Secret, v.UserEditable, v.Pattern, v.MaxLength, v.Min, v.Max,
        [.. (v.Options ?? []).Select(o => new TemplateOption(o.Value, o.Label))], v.Description,
        v.Workshop is { } workshop ? new TemplateWorkshop(workshop.AppId, workshop.Separator) : null,
        v.CurseForge is { } curseForge ? new TemplateCurseForge(curseForge.GameId, curseForge.Separator) : null,
        v.ReforgerWorkshop is { } reforger ? new TemplateReforgerWorkshop(reforger.Separator) : null);

    /// <summary>Top-level manifest sections whose content differs (what an administrator should look at first).</summary>
    private static IReadOnlyList<string> ChangedSections(string before, string after)
    {
        var old = System.Text.Json.Nodes.JsonNode.Parse(before)!.AsObject();
        var now = System.Text.Json.Nodes.JsonNode.Parse(after)!.AsObject();
        return [.. old.Select(p => p.Key).Union(now.Select(p => p.Key)).Where(k => k is not ("version" or "$schema"))
            .Where(k => !System.Text.Json.Nodes.JsonNode.DeepEquals(old[k], now[k])).Order(StringComparer.Ordinal)];
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "No bundled game manifests found in {Directory}")]
    private partial void LogNoBundledDirectory(string directory);

    [LoggerMessage(Level = LogLevel.Error, Message = "Bundled manifest {File} is invalid and was skipped: {Errors}")]
    private partial void LogInvalidManifest(string file, string errors);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Bundled manifest {Key} {Version} differs from the registered one; templates are immutable, so bump its version")]
    private partial void LogChangedWithoutVersion(string key, string version);

    [LoggerMessage(Level = LogLevel.Information, Message = "Game template {Key} {Version} imported")]
    private partial void LogImported(string key, string version);

    [LoggerMessage(Level = LogLevel.Information, Message = "Registered {Count} bundled game templates")]
    private partial void LogRegistered(int count);
}
