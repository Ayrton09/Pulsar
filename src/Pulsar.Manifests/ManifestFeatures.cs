namespace Pulsar.Manifests;

/// <summary>
/// What a manifest uses that older agents do not read (those before Pulsar 1.0.5, 1.0.7, 1.0.8, 1.0.9, 1.0.11 or 1.0.12): they
/// refuse such a manifest, so the panel gives it only to agents that announce they read it.
/// </summary>
public static class ManifestFeatures
{
    /// <summary>
    /// The game settings of Pulsar 1.0.5: number variables, keys kept when empty, conditions on a variable that is
    /// neither a boolean nor a string, or the colon format.
    /// </summary>
    public static bool UsesGameSettings(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var types = manifest.VariableList.ToDictionary(v => v.Key, v => v.Type, StringComparer.Ordinal);
        return manifest.VariableList.Any(v => v.Type == VariableType.Number)
            || manifest.ConfigFileList.Any(f => f.KeepIfEmpty is { Count: > 0 } || f.Format == ConfigFileFormat.Colon)
            || manifest.Runtime.Values.SelectMany(r => Conditions(r.ArgumentList)).Any(c =>
                c.If.Split('.') is ["var", var key] && types.TryGetValue(key, out var type) && type is not (VariableType.Boolean or VariableType.String));
    }

    /// <summary>The configuration format of Pulsar 1.1.0: <c>lua</c> (fields of a Lua table).</summary>
    public static bool UsesLuaConfig(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.ConfigFileList.Any(f => f.Format == ConfigFileFormat.Lua);
    }

    /// <summary>The configuration formats of Pulsar 1.0.12: <c>text</c> (a file that holds one value) and <c>xml</c> (elements' text).</summary>
    public static bool UsesTextConfig(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.ConfigFileList.Any(f => f.Format is ConfigFileFormat.Text or ConfigFileFormat.Xml);
    }

    /// <summary>The configuration formats of Pulsar 1.0.7: <c>json</c> and <c>space</c>.</summary>
    public static bool UsesMoreConfigFormats(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.ConfigFileList.Any(f => f.Format is ConfigFileFormat.Json or ConfigFileFormat.Space);
    }

    /// <summary>Whether a node of <paramref name="platform"/> runs the game with Wine (<see cref="RuntimeDefinition.Wine"/>).</summary>
    public static bool UsesWine(GameManifest manifest, string platform)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.RunsWithWine(platform);
    }

    /// <summary>Minecraft: Bedrock Edition's install step (Pulsar 1.0.8).</summary>
    public static bool UsesMinecraftBedrock(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return (manifest.Install?.Steps ?? []).Concat(manifest.Update?.Steps ?? []).OfType<MinecraftBedrockStep>().Any();
    }

    /// <summary>
    /// Minecraft's server types of Pulsar 1.0.9 (<see cref="MinecraftServerStep.TypeVar"/>, its loader's version) and the
    /// conditions on what an enum's option maps, which its arguments use.
    /// </summary>
    public static bool UsesMinecraftTypes(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return (manifest.Install?.Steps ?? []).Concat(manifest.Update?.Steps ?? []).OfType<MinecraftServerStep>()
                .Any(s => s.TypeVar is not null || s.LoaderVar is not null)
            || manifest.Runtime.Values.SelectMany(r => Conditions(r.ArgumentList)).Any(c => c.If.Split('.') is ["var", _, _]);
    }

    /// <summary>Folia among the server types (Pulsar 1.1.1).</summary>
    public static bool UsesFolia(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var types = (manifest.Install?.Steps ?? []).Concat(manifest.Update?.Steps ?? []).OfType<MinecraftServerStep>()
            .Select(s => s.TypeVar).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return manifest.VariableList.Any(v => types.Contains(v.Key) && v.Options?.Any(o => o.Value == MinecraftServerStep.Folia) == true);
    }

    /// <summary>The mod catalogs of Pulsar 1.0.9 (<see cref="GameManifest.Mods"/>).</summary>
    public static bool UsesMods(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.ModList.Count > 0;
    }

    /// <summary>
    /// uMod's plugins (Pulsar 1.0.14): files in folders more than one name deep, ending otherwise than <c>.jar</c>, typed by
    /// the server's addon and changed while it runs.
    /// </summary>
    public static bool UsesUmod(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.ModList.Any(s => s.Source == ModSourceDefinition.Umod);
    }

    /// <summary>An xml file's lists (Pulsar 1.1.0: Space Engineers' mods and administrators).</summary>
    public static bool UsesXmlLists(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.ConfigFileList.Any(f => (f.Format == ConfigFileFormat.Xml && f.Lists is { Count: > 0 }) || f.Path.Contains("{{", StringComparison.Ordinal));
    }

    /// <summary>A variable required while another has a value (Pulsar 1.1.0: Don't Starve Together's cluster key).</summary>
    public static bool UsesRequiredWhen(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.VariableList.Any(v => v.RequiredWhen is not null);
    }

    /// <summary>Console commands sent once the game is ready (Pulsar 1.1.1: Minecraft's game rules).</summary>
    public static bool UsesReadyCommands(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.Ready is { Commands.Count: > 0 };
    }

    /// <summary>Vintage Story's server from the game's own site (Pulsar 1.1.9).</summary>
    public static bool UsesVintageStory(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return (manifest.Install?.Steps ?? []).Concat(manifest.Update?.Steps ?? []).OfType<VintageStoryServerStep>().Any();
    }

    /// <summary>A Java runtime from Adoptium in the server's folder (<see cref="JavaRuntimeStep"/>, Pulsar 1.1.9).</summary>
    public static bool UsesJavaRuntime(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return (manifest.Install?.Steps ?? []).Concat(manifest.Update?.Steps ?? []).OfType<JavaRuntimeStep>().Any();
    }

    /// <summary>A GitHub release's asset written as one file (<see cref="GitHubReleaseStep.SaveAs"/>, Pulsar 1.1.9).</summary>
    public static bool UsesGitHubReleaseFile(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return (manifest.Install?.Steps ?? []).Concat(manifest.Update?.Steps ?? []).OfType<GitHubReleaseStep>().Any(s => s.SaveAs is not null);
    }

    /// <summary>A file from a fixed address with a pinned SHA-256 (<see cref="DownloadStep"/>, Pulsar 1.1.9).</summary>
    public static bool UsesDownload(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return (manifest.Install?.Steps ?? []).Concat(manifest.Update?.Steps ?? []).OfType<DownloadStep>().Any();
    }

    /// <summary>Factorio's headless server from the game's own site (Pulsar 1.1.9).</summary>
    public static bool UsesFactorio(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return (manifest.Install?.Steps ?? []).Concat(manifest.Update?.Steps ?? []).OfType<FactorioServerStep>().Any();
    }

    /// <summary>A pty console whose game asks where the cursor is (Pulsar 1.1.9: Barotrauma).</summary>
    public static bool UsesCursorAnswers(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.Runtime.Values.Any(r => r.Console.AnswerCursorQueries);
    }

    /// <summary>
    /// Private paths of a console whose RCON is neither GoldSrc's nor Satisfactory's, which their own capabilities cover
    /// (Pulsar 1.1.9: Myth of Empires logs its remote console's password).
    /// </summary>
    public static bool UsesPrivatePaths(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.Runtime.Values.Any(r => r.Console.PrivatePaths is { Count: > 0 } && r.Console.Rcon?.Protocol is not (RconProtocol.GoldSrc or RconProtocol.Satisfactory));
    }

    /// <summary>Keys under a top-level map of a YAML file (Pulsar 1.1.9: Empyrion's <c>dedicated.yaml</c>).</summary>
    public static bool UsesYamlSections(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.ConfigFileList.Any(f => f.Format == ConfigFileFormat.Colon && f.Section is not null);
    }

    /// <summary>Attributes of an XML configuration file (Pulsar 1.1.9: Barotrauma's <c>serversettings.xml</c>).</summary>
    public static bool UsesXmlAttributes(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.ConfigFileList.Any(f => f.Format == ConfigFileFormat.Xml && f.Set.Keys.Any(k => k.Contains("/@", StringComparison.Ordinal)));
    }

    /// <summary>Satisfactory's HTTPS API as the remote console (Pulsar 1.1.9).</summary>
    public static bool UsesSatisfactoryApi(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.Runtime.Values.Any(r => r.Console.Rcon?.Protocol == RconProtocol.Satisfactory);
    }

    /// <summary>A variable that lists plain values (Pulsar 1.1.9: Space Engineers' administrators).</summary>
    public static bool UsesListVariables(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.VariableList.Any(v => v.List is not null);
    }

    /// <summary>A backup's save that asks the game again until it confirms (Pulsar 1.1.9: Minecraft Bedrock's <c>save query</c>).</summary>
    public static bool UsesSavePoll(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.Backup?.Save?.Poll is not null;
    }

    /// <summary>Workshop items the agent downloads itself before a start (Pulsar 1.1.0: Conan Exiles' mods).</summary>
    public static bool UsesWorkshopDownloads(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.VariableList.Any(v => v.Workshop?.Download is not null);
    }

    /// <summary>An ini section's lists or first lines (Pulsar 1.1.0: Killing Floor 2's Workshop items).</summary>
    public static bool UsesIniLists(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.ConfigFileList.Any(f => f.Format == ConfigFileFormat.UnrealIni && (f.Lists is { Count: > 0 } || f.First is { Count: > 0 }));
    }

    /// <summary>A json file's list of the ids themselves, or a json file that writes only its lists (Pulsar 1.1.0).</summary>
    public static bool UsesPlainLists(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.ConfigFileList.Any(f => f.Set.Count == 0 || f.Lists?.Values.Any(l => l.Key is null) == true);
    }

    /// <summary>
    /// A variable that lists a catalog's projects for the panel's editor, or a json file's array of ids (Pulsar 1.0.14:
    /// <c>curseForge</c>, <c>reforgerWorkshop</c>, a config file's <c>lists</c>).
    /// </summary>
    public static bool UsesCatalogLists(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.VariableList.Any(v => v.CurseForge is not null || v.ReforgerWorkshop is not null)
            || manifest.ConfigFileList.Any(f => f.Lists is { Count: > 0 });
    }

    /// <summary>The Steam client's libraries copied beside the game (Pulsar 1.0.25, <see cref="SteamCmdStep.SteamClient"/>).</summary>
    public static bool UsesSteamClient(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return (manifest.Install?.Steps ?? []).Concat(manifest.Update?.Steps ?? []).OfType<SteamCmdStep>().Any(s => s.SteamClient is not null);
    }

    /// <summary>GoldSrc's RCON over UDP (Pulsar 1.0.15): an older agent refuses the protocol.</summary>
    public static bool UsesGoldSrcRcon(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.Runtime.Values.Any(r => r.Console.Rcon?.Protocol == RconProtocol.GoldSrc);
    }

    /// <summary>AO 2027's (CoverAO's) status over HTTP as the query (Pulsar 1.0.42): an older agent refuses the protocol.</summary>
    public static bool UsesCoverAoQuery(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.Query?.Protocol == QueryProtocol.CoverAo;
    }

    /// <summary>Thunderstore's packages (Pulsar 1.0.14): the <c>thunderstore</c> addon source, and the catalog unpacked into BepInEx's folder.</summary>
    public static bool UsesThunderstore(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.AddonList.Any(a => a.Source is ThunderstoreSource) || manifest.ModList.Any(s => s.Source == ModSourceDefinition.Thunderstore);
    }

    /// <summary>A mod catalog whose modpacks install on the game (Pulsar 1.0.9, <see cref="ModSourceDefinition.Modpacks"/>).</summary>
    public static bool UsesModpacks(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.ModList.Any(s => s.Modpacks is not null);
    }

    /// <summary>The console commands of Pulsar 1.0.9 (<see cref="GameManifest.Commands"/>).</summary>
    public static bool UsesCommands(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.Commands is not null;
    }

    /// <summary>Whether a node of <paramref name="platform"/> starts a virtual display for the game (<see cref="RuntimeDefinition.VirtualDisplay"/>).</summary>
    public static bool UsesVirtualDisplay(GameManifest manifest, string platform)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.NeedsVirtualDisplay(platform);
    }

    /// <summary>
    /// Whether a node of <paramref name="platform"/> stops the game by closing its windows (<see cref="CloseWindowStop"/>,
    /// Pulsar 1.1.9): the stop its runtime there uses, its own or the manifest's.
    /// </summary>
    public static bool UsesCloseWindow(GameManifest manifest, string platform)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.Runtime.GetValueOrDefault(platform) is { } runtime && (runtime.Stop ?? manifest.Stop).Steps.OfType<CloseWindowStop>().Any();
    }

    /// <summary>The commands for one player of Pulsar 1.0.11 (<see cref="CommandsDefinition.Players"/>).</summary>
    public static bool UsesPlayerCommands(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.Commands?.Players is not null;
    }

    /// <summary>A Ctrl+C stop for a game run with pipes, which reaches the console the game opened (Pulsar 1.0.12).</summary>
    public static bool UsesPipesCtrlC(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.Runtime.Values.Any(r => r.Console.Mode == ManifestConsoleMode.Pipes && (r.Stop ?? manifest.Stop).Steps.OfType<CtrlCStop>().Any());
    }

    /// <summary>
    /// Addons unpacked from a folder of their archive, checked against a SHA-256 the manifest gives, or editing lines by
    /// replacing one or adding one at the end of a file (Pulsar 1.1.0: Counter-Strike 1.6's ReHLDS, Metamod-R, AMX Mod X).
    /// </summary>
    public static bool UsesAddonLayouts(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.AddonList.Any(a => (a.Source is GitHubReleaseSource github && (github.Within is not null || github.LinuxWithin is not null || github.Sha256 is not null))
            || a.LineEditList.Any(e => e.After is null) || a.SteamBranch is not null);
    }

    /// <summary>Addon files kept as the admin edited them (Pulsar 1.1.0: SourceMod's admins and settings).</summary>
    public static bool UsesAddonKeep(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.AddonList.Any(a => a.KeepList.Count > 0);
    }

    /// <summary>An addon whose asset is a .tar.gz (Pulsar 1.0.12): older agents unpack only zips.</summary>
    public static bool UsesTarAddons(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        // The Windows asset only: a Windows agent never downloads the Linux one, and every Linux agent reads .tar.gz.
        return manifest.AddonList.Any(a => a.Source is GitHubReleaseSource github && AddonFormat(github) == "tar.gz");
    }

    /// <summary>A game server installed from a GitHub release (<see cref="GitHubReleaseStep"/>, Pulsar 1.0.12).</summary>
    public static bool UsesGitHubReleaseInstall(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return (manifest.Install?.Steps ?? []).Concat(manifest.Update?.Steps ?? []).OfType<GitHubReleaseStep>().Any();
    }

    /// <summary>A port the game listens on with Windows' HTTP Server API, its URL reserved by the agent (Pulsar 1.0.35).</summary>
    public static bool UsesHttpUrls(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.PortList.Any(p => p.Http);
    }

    /// <summary>A database the game can be given (<see cref="GameManifest.Database"/>, Pulsar 1.0.37).</summary>
    public static bool UsesGameDatabase(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.Database is not null;
    }

    /// <summary>A release step with files an update keeps (<see cref="GitHubReleaseStep.Keep"/>, Pulsar 1.0.35).</summary>
    public static bool UsesReleaseKeep(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return (manifest.Install?.Steps ?? []).Concat(manifest.Update?.Steps ?? []).OfType<GitHubReleaseStep>().Any(s => s.Keep is not null);
    }

    /// <summary>A console log the game may write to other places (<see cref="ConsoleDefinition.OtherLogFiles"/>, Pulsar 1.0.44).</summary>
    public static bool UsesOtherLogFiles(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.Runtime.Values.Any(r => r.Console.OtherLogFiles is not null);
    }

    /// <summary>A release the game's own updater installs (<see cref="GitHubReleaseStep.Updater"/>, Pulsar 1.0.43).</summary>
    public static bool UsesReleaseUpdater(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return (manifest.Update?.Steps ?? []).OfType<GitHubReleaseStep>().Any(s => s.Updater is not null);
    }

    /// <summary>A .NET runtime in the server's folder (<see cref="DotnetRuntimeStep"/>, Pulsar 1.0.12).</summary>
    public static bool UsesDotnetRuntime(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return (manifest.Install?.Steps ?? []).Concat(manifest.Update?.Steps ?? []).OfType<DotnetRuntimeStep>().Any();
    }

    /// <summary>The archive an addon's asset is, from the end of its pattern: "zip", "tar.gz", or null when it says neither.</summary>
    public static string? AddonFormat(GitHubReleaseSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return source.Asset.EndsWith(@"\.zip$", StringComparison.OrdinalIgnoreCase) ? "zip"
            : source.Asset.EndsWith(@"\.tar\.gz$", StringComparison.OrdinalIgnoreCase) || source.Asset.EndsWith(@"\.tgz$", StringComparison.OrdinalIgnoreCase) ? "tar.gz"
            : null;
    }

    /// <summary>The game's user folders in the server's folder (<see cref="RuntimeDefinition.UserProfile"/>, Pulsar 1.0.12).</summary>
    public static bool UsesUserProfile(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.Runtime.Values.Any(r => r.UserProfile is not null);
    }

    /// <summary>Several sections of one ini file, each declared on its own (Pulsar 1.0.12).</summary>
    public static bool UsesIniSections(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.ConfigFileList.GroupBy(f => f.Path, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1);
    }

    /// <summary>
    /// A game run with pipes whose console is its log file, or a log named by a pattern (Pulsar 1.0.12): older agents read a
    /// log only with RCON, and only by its name.
    /// </summary>
    public static bool UsesLogFileConsole(GameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.Runtime.Values.Any(r => r.Console.LogFile is { } log && (r.Console.Mode == ManifestConsoleMode.Pipes || ManifestValidator.IsLogFilePattern(log)));
    }

    private static IEnumerable<ArgumentCondition> Conditions(IEnumerable<ArgumentTemplate> arguments) =>
        arguments.OfType<ArgumentCondition>().SelectMany(c => Conditions(c.Then).Concat(Conditions(c.Else ?? [])).Prepend(c));
}
