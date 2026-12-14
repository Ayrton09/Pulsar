using Pulsar.Agent.Core.Processes;
using Pulsar.Manifests;

namespace Pulsar.Agent.Core.Servers;

public sealed class InstallOptions
{
    /// <summary>The node's platform: what the steps download is its build (a release's Linux asset, Linux' runtimes).</summary>
    public string Platform { get; init; } = ManifestValidator.WindowsX64;

    /// <summary>
    /// Build output of Pulsar's test game server. Only set in development and CI: it enables the <c>pulsar-test</c>
    /// manifest (its <c>testGameServer</c> step copies these files into the server directory).
    /// </summary>
    public string? TestGameDirectory { get; set; }

    public bool TestGameAvailable => TestGameDirectory is { } directory && Directory.Exists(directory);

    /// <summary>Sends the downloads of install steps such as <see cref="MinecraftServerStep"/>; it must not follow redirects.</summary>
    public HttpMessageHandler HttpHandler { get; init; } = new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(30),
    };

    /// <summary>
    /// Checks who signed a downloaded executable (Windows: Authenticode). Null where nothing can: the agent then does not
    /// install what only a signature vouches for (<see cref="MinecraftBedrockStep"/>).
    /// </summary>
    public ICodeSignatures? CodeSignatures { get; init; }

    /// <summary>Resolves a <c>download</c> step's host before it is asked (the system's resolver; tests give their own).</summary>
    public Func<string, CancellationToken, Task<System.Net.IPAddress[]>> ResolveHost { get; init; } =
        (host, token) => System.Net.Dns.GetHostAddressesAsync(host, token);

    /// <summary>A Linux node whose machine has Wine (its program found when the agent started): it runs games with it (<see cref="RuntimeDefinition.Wine"/>).</summary>
    public bool Wine { get; init; }

    /// <summary>A Linux node whose machine has Xvfb (found when the agent started): it starts virtual displays (<see cref="RuntimeDefinition.VirtualDisplay"/>).</summary>
    public bool VirtualDisplay { get; init; }

    /// <summary>An installer the agent runs (Forge's, NeoForge's) that prints nothing for this long is stopped.</summary>
    public TimeSpan InstallerStallTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>An installer the agent runs is stopped after this long, whatever it prints.</summary>
    public TimeSpan InstallerTimeout { get; init; } = TimeSpan.FromMinutes(30);
}

/// <summary>The server the steps install, for what runs as its account (Forge's and NeoForge's installers).</summary>
/// <param name="Output">Where what such a program prints goes (the server's console).</param>
public sealed record InstallContext(Guid ServerId, ProcessIdentity Identity, Action<string>? Output);

/// <summary>Who signed an executable.</summary>
public interface ICodeSignatures
{
    /// <summary>
    /// Whether <paramref name="path"/> has a valid code signature (a chain to a trusted root, the file unmodified) whose
    /// signer's organization is <paramref name="organization"/>.
    /// </summary>
    bool IsSignedBy(string path, string organization);
}

/// <summary>
/// Runs the install steps the agent itself performs in a server directory (SteamCMD steps run as the server's account,
/// see <see cref="Steam.SteamCmdRunner"/>). The agent writes there with its own rights, and the server's account controls
/// the directory, so every write goes through <see cref="IServerFiles"/>: never through a junction or link, never into
/// an existing file.
/// </summary>
/// <param name="processes">Starts what runs as the server's account (Forge's and NeoForge's installers); without it, nothing does.</param>
public sealed class InstallSteps(InstallOptions options, IServerFiles files, IGameProcessManager? processes = null)
{
    /// <summary>Runs one step that is not a SteamCMD step, reporting its progress.</summary>
    /// <param name="variables">The server's variable values, defaults included.</param>
    public Task<string?> RunAsync(InstallStep step, string serverDirectory, IReadOnlyDictionary<string, string?> variables,
        Func<string, double?, Task> progress, CancellationToken cancellationToken) =>
        RunAsync(step, serverDirectory, variables, progress, context: null, cancellationToken);

    /// <summary>Runs one step that is not a SteamCMD step, reporting its progress.</summary>
    /// <param name="variables">The server's variable values, defaults included.</param>
    /// <param name="context">The server, for what runs as its account; without it, steps that need that fail.</param>
    /// <returns>The game's version the step installed, when it knows it (Minecraft's, which "latest" stands for).</returns>
    public async Task<string?> RunAsync(InstallStep step, string serverDirectory, IReadOnlyDictionary<string, string?> variables,
        Func<string, double?, Task> progress, InstallContext? context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(variables);
        ArgumentNullException.ThrowIfNull(progress);
        if (step is MinecraftServerStep minecraft)
        {
            return await new MinecraftInstaller(files, options.HttpHandler, JavaFor(context, serverDirectory), options.Platform)
                .InstallAsync(serverDirectory, Choice(minecraft, variables), progress, cancellationToken);
        }

        if (step is MinecraftBedrockStep bedrock)
        {
            var version = bedrock.VersionVar is { } key ? variables.GetValueOrDefault(key) : null;
            await new MinecraftBedrockInstaller(files, options.HttpHandler, options.CodeSignatures, options.Platform)
                .InstallAsync(serverDirectory, version, progress, cancellationToken);
            return null;
        }

        if (step is GitHubReleaseStep release)
        {
            // Once the release is installed, the game's own updater takes a new one (an install unpacks it).
            if (release.Updater is { } updater && Releases.Read(serverDirectory, release.RecordKey) is { } installed
                && files.OpenRead(serverDirectory, updater.Executable) is { } executable)
            {
                await executable.DisposeAsync();
                var updated = await Releases.UpdateThroughAsync(serverDirectory, AsAddon(release), installed,
                    (file, token) => RunUpdaterAsync(context, serverDirectory, updater, file, token), progress, cancellationToken);
                return updated.Release;
            }

            var record = await Releases.InstallAsync(serverDirectory, AsAddon(release), force: false, progress, cancellationToken,
                keep: release.KeepList, saveAs: release.SaveAs);
            return record.Release;
        }

        if (step is VintageStoryServerStep vintageStory)
        {
            return await new VintageStoryInstaller(files, options.HttpHandler, options.Platform)
                .InstallAsync(serverDirectory, vintageStory.VersionVar is { } key ? variables.GetValueOrDefault(key) : null, progress, cancellationToken);
        }

        if (step is FactorioServerStep factorio)
        {
            return await new FactorioInstaller(files, options.HttpHandler, GameFor(context, serverDirectory, FactorioInstaller.Program))
                .InstallAsync(serverDirectory, factorio.VersionVar is { } key ? variables.GetValueOrDefault(key) : null,
                    factorio.SpaceAgeVar is { } spaceAge && bool.TryParse(variables.GetValueOrDefault(spaceAge), out var on) && on,
                    progress, cancellationToken);
        }

        if (step is DownloadStep download)
        {
            var record = await new AddonInstaller(files, options.HttpHandler, DownloadStep.RecordDirectory, options.Platform) { ResolveHost = options.ResolveHost }
                .InstallDownloadAsync(serverDirectory, download, progress, cancellationToken);
            return record.Release;
        }

        if (step is JavaRuntimeStep java)
        {
            using var http = new HttpClient(options.HttpHandler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
            await progress(Steam.InstallStages.Preparing, null);
            try
            {
                await new JavaRuntimeInstaller(files, options.Platform).InstallAsync(JavaRuntimeInstaller.Downloader(http, TimeSpan.FromMinutes(1)),
                    serverDirectory, java.Major, percent => progress(Steam.InstallStages.Downloading, percent), cancellationToken);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or System.Text.Json.JsonException or InvalidDataException
                                           || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                throw new GameProcessException("java.download_failed", $"The Java {java.Major} runtime could not be installed: {ex.Message}", ex);
            }

            return null;
        }

        if (step is DotnetRuntimeStep dotnet)
        {
            await new DotnetRuntimeInstaller(files, options.HttpHandler, options.Platform).InstallAsync(serverDirectory, dotnet.Channel, progress, cancellationToken);
            return null;
        }

        await progress(Steam.InstallStages.Installing, null);
        await Task.Run(() => Run(step, serverDirectory), cancellationToken);
        return null;
    }

    /// <summary>
    /// Whether an update check can ask what the step would install: SteamCMD's and Minecraft's (Pulsar 1.0.9), a GitHub
    /// release's and the .NET runtime's (1.0.12).
    /// </summary>
    public static bool IsCheckable(InstallStep step) =>
        step is SteamCmdStep or MinecraftServerStep or MinecraftBedrockStep or GitHubReleaseStep or DotnetRuntimeStep or VintageStoryServerStep
            or FactorioServerStep or JavaRuntimeStep;

    /// <summary>Installs <see cref="GitHubReleaseStep"/>s as addons are installed, recorded apart from the addons.</summary>
    private AddonInstaller Releases => new(files, options.HttpHandler, GitHubReleaseStep.RecordDirectory, options.Platform);

    /// <summary>A release step as the addon the installer takes: its repository names it in messages.</summary>
    private static AddonDefinition AsAddon(GitHubReleaseStep step) =>
        new(step.RecordKey, step.Repo, "", $"https://github.com/{step.Repo}", step.Source, Target: step.Target);

    /// <summary>
    /// Whether one of Minecraft's steps (Pulsar 1.0.9), a GitHub release's or the .NET runtime's (1.0.12) would install
    /// something new (an update check); null for a step it cannot ask (SteamCMD's are asked through
    /// <see cref="Steam.SteamCmdRunner"/>).
    /// </summary>
    /// <param name="variables">The server's variable values, defaults included.</param>
    /// <exception cref="GameProcessException">The publisher could not be asked.</exception>
    public async Task<GameBuild?> CheckAsync(InstallStep step, string serverDirectory, IReadOnlyDictionary<string, string?> variables,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(variables);
        return step switch
        {
            MinecraftServerStep minecraft => await new MinecraftInstaller(files, options.HttpHandler, platform: options.Platform)
                .CheckAsync(serverDirectory, Choice(minecraft, variables), cancellationToken),
            // A check downloads nothing, so it has no signature to verify.
            MinecraftBedrockStep bedrock => await new MinecraftBedrockInstaller(files, options.HttpHandler, options.CodeSignatures, options.Platform)
                .CheckAsync(serverDirectory, bedrock.VersionVar is { } key ? variables.GetValueOrDefault(key) : null, cancellationToken),
            GitHubReleaseStep release => await Releases.CheckAsync(serverDirectory, release.RecordKey, release.Source, cancellationToken),
            DotnetRuntimeStep dotnet => await new DotnetRuntimeInstaller(files, options.HttpHandler, options.Platform).CheckAsync(serverDirectory, dotnet.Channel, cancellationToken),
            VintageStoryServerStep vintageStory => await new VintageStoryInstaller(files, options.HttpHandler, options.Platform)
                .CheckAsync(serverDirectory, vintageStory.VersionVar is { } key ? variables.GetValueOrDefault(key) : null, cancellationToken),
            FactorioServerStep factorio => await new FactorioInstaller(files, options.HttpHandler, run: null)
                .CheckAsync(serverDirectory, factorio.VersionVar is { } key ? variables.GetValueOrDefault(key) : null, cancellationToken),
            JavaRuntimeStep java => await CheckJavaAsync(serverDirectory, java.Major, cancellationToken),
            _ => null,
        };
    }

    /// <summary>What a step that is not a SteamCMD step does, for the server's console.</summary>
    public static string Describe(InstallStep step, IReadOnlyDictionary<string, string?> variables)
    {
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(variables);
        return step switch
        {
            MinecraftServerStep minecraft => Choice(minecraft, variables) switch
            {
                { TypeOrVanilla: MinecraftServerStep.Vanilla, Version: { Length: > 0 } version } when version != MinecraftServerStep.Latest =>
                    $"Downloading the Minecraft {version} server from Mojang, then its Java runtime",
                { TypeOrVanilla: MinecraftServerStep.Vanilla } => "Downloading the latest Minecraft server from Mojang, then its Java runtime",
                var choice => $"Installing a {TypeName(choice.TypeOrVanilla)} server for Minecraft "
                    + $"{(choice.Version is { Length: > 0 } version && version != MinecraftServerStep.Latest ? version : "(the latest it supports)")}"
                    + (choice.Loader is { Length: > 0 } loader ? $", loader {loader}" : "") + ", with its Java runtime",
            },
            MinecraftBedrockStep bedrock => bedrock.VersionVar is { } key && variables.GetValueOrDefault(key) is { Length: > 0 } version
                && version != MinecraftBedrockStep.Latest
                    ? $"Getting the Minecraft Bedrock {version} server from Mojang, unless it is already installed"
                    : "Getting the latest Minecraft Bedrock server from Mojang, unless it is already installed",
            GitHubReleaseStep release => release.Tag is { } tag
                ? $"Getting {release.Repo}'s release {tag} from GitHub, unless it is already installed"
                : $"Getting {release.Repo}'s latest release from GitHub, unless it is already installed",
            DotnetRuntimeStep dotnet => $"Getting the latest .NET {dotnet.Channel} runtime from Microsoft, unless it is already installed",
            JavaRuntimeStep java => $"Getting the latest Java {java.Major} runtime from Adoptium, unless it is already installed",
            DownloadStep download => download.LinuxUrl is { } linux
                ? $"Getting {DownloadStep.FileName(download.Url)} from {new Uri(download.Url).IdnHost} (on Linux, {DownloadStep.FileName(linux)} from {new Uri(linux).IdnHost}), unless it is already installed"
                : $"Getting {DownloadStep.FileName(download.Url)} from {new Uri(download.Url).IdnHost}, unless it is already installed",
            VintageStoryServerStep vintageStory => vintageStory.VersionVar is { } key && variables.GetValueOrDefault(key) is { Length: > 0 } version
                && version != VintageStoryServerStep.Latest
                    ? $"Getting the Vintage Story {version} server from vintagestory.at, unless it is already installed"
                    : "Getting the latest Vintage Story server from vintagestory.at, unless it is already installed",
            FactorioServerStep factorio => factorio.VersionVar is { } key && variables.GetValueOrDefault(key) is { Length: > 0 } version
                && version != FactorioServerStep.Latest
                    ? $"Getting the Factorio {version} headless server from factorio.com, unless it is already installed"
                    : "Getting the latest Factorio headless server from factorio.com, unless it is already installed",
            EnsureDirectoryStep ensure => $"Creating the folder {ensure.Path}",
            WriteFileIfMissingStep write => $"Writing {write.Path} if it is missing",
            CopyFileIfMissingStep copy => $"Copying {copy.From} to {copy.To} if it is missing",
            TestGameServerStep => "Copying Pulsar's test game server",
            _ => step.GetType().Name,
        };
    }

    private async Task<GameBuild> CheckJavaAsync(string serverDirectory, int major, CancellationToken cancellationToken)
    {
        using var http = new HttpClient(options.HttpHandler, disposeHandler: false) { Timeout = TimeSpan.FromMinutes(1) };
        try
        {
            return await new JavaRuntimeInstaller(files, options.Platform).CheckAsync(JavaRuntimeInstaller.Downloader(http, TimeSpan.FromMinutes(1)),
                serverDirectory, major, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or System.Text.Json.JsonException
                                       || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new GameProcessException("java.download_failed", $"Adoptium's Java {major} releases could not be read: {ex.Message}", ex);
        }
    }

    /// <summary>What a Minecraft step installs, from the server's variables.</summary>
    private static MinecraftChoice Choice(MinecraftServerStep step, IReadOnlyDictionary<string, string?> variables) =>
        new(step.VersionVar is { } version ? variables.GetValueOrDefault(version) : null,
            step.TypeVar is { } type ? variables.GetValueOrDefault(type) : null,
            step.LoaderVar is { } loader ? variables.GetValueOrDefault(loader) : null);

    private static string TypeName(string type) => type switch
    {
        MinecraftServerStep.Paper => "Paper",
        MinecraftServerStep.Purpur => "Purpur",
        MinecraftServerStep.Folia => "Folia",
        MinecraftServerStep.Fabric => "Fabric",
        MinecraftServerStep.Forge => "Forge",
        MinecraftServerStep.NeoForge => "NeoForge",
        _ => type,
    };

    /// <summary>What runs the server's Java runtime as its account (Forge's and NeoForge's installers); null when nothing can.</summary>
    public JavaRunner? JavaFor(InstallContext? context, string serverDirectory) =>
        context is null || processes is null ? null : (arguments, cancellationToken) => RunJavaAsync(context, serverDirectory, arguments, cancellationToken);

    /// <summary>A program of the server's game, as its account, in its folder; null where nothing can run as it.</summary>
    private GameRunner? GameFor(InstallContext? context, string serverDirectory, string executable) =>
        context is null || processes is null
            ? null
            : (arguments, cancellationToken) =>
            {
                context.Output?.Invoke($"Pulsar: running {executable} {string.Join(' ', arguments)}.\n");
                return RunAsServerAsync(context, serverDirectory, executable, "", arguments, ConsoleMode.Pipes, "install.game", "The game", cancellationToken);
            };

    /// <summary>
    /// The server's Java runtime, as its account, in its folder (an installer the publisher's checksum vouched for): what it
    /// prints goes to the console; one that stalls or runs too long is stopped.
    /// </summary>
    private Task RunJavaAsync(InstallContext context, string serverDirectory, IReadOnlyList<string> arguments, CancellationToken cancellationToken) =>
        RunAsServerAsync(context, serverDirectory, $"{MinecraftInstaller.JavaDirectory}/{MinecraftInstaller.JavaProgram(options.Platform)}", "", arguments, ConsoleMode.Pipes, "minecraft.installer", "The installer",
            cancellationToken);

    /// <summary>
    /// The game's own updater (<see cref="GitHubReleaseStep.Updater"/>), as the server's account, in its executable's folder,
    /// with the downloaded release's full path for <see cref="ReleaseUpdater.ReleaseFile"/>: what it prints goes to the
    /// console, and anything but exit code 0 fails the update.
    /// </summary>
    private Task RunUpdaterAsync(InstallContext? context, string serverDirectory, ReleaseUpdater updater, string file, CancellationToken cancellationToken)
    {
        if (context is null || processes is null)
        {
            throw new GameProcessException("release.updater_unavailable", "This agent cannot run the game's updater here.");
        }

        var path = Resolve(serverDirectory, file);
        var arguments = updater.Arguments.Select(a => a == ReleaseUpdater.ReleaseFile ? path : a).ToList();
        var slash = updater.Executable.LastIndexOf('/');
        var workingDirectory = slash < 0 ? "" : updater.Executable[..slash];
        context.Output?.Invoke($"Pulsar: running the game's updater, {updater.Executable}.\n");
        // A pseudo-console, as the game itself runs (doc 04): a .NET program writing to a pipe uses the system's code page.
        return RunAsServerAsync(context, serverDirectory, updater.Executable, workingDirectory, arguments, ConsoleMode.Pty, "release.updater",
            "The game's updater", cancellationToken);
    }

    /// <summary>
    /// A program of the server, as its account (an installer the publisher's checksum vouched for, or the game's updater):
    /// what it prints goes to the console; one that stalls or runs too long is stopped, and one that exits with anything but
    /// 0 fails with <c>&lt;codePrefix&gt;_failed</c> (<c>_stalled</c> when stopped).
    /// </summary>
    private async Task RunAsServerAsync(InstallContext context, string serverDirectory, string executable, string workingDirectory,
        IReadOnlyList<string> arguments, ConsoleMode mode, string codePrefix, string what, CancellationToken cancellationToken)
    {
        var spec = new ProcessLaunchSpec(context.ServerId, serverDirectory, executable, arguments, workingDirectory, new Dictionary<string, string>(),
            mode, ConsoleEncoding.Utf8, context.Identity);
        var process = await processes!.StartAsync(spec, cancellationToken);
        using var stall = new CancellationTokenSource(options.InstallerStallTimeout);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stall.Token);
        deadline.CancelAfter(options.InstallerTimeout);
        var pump = Task.Run(async () =>
        {
            await foreach (var chunk in process.Output.ReadAllAsync(CancellationToken.None))
            {
                if (!stall.IsCancellationRequested)
                {
                    stall.CancelAfter(options.InstallerStallTimeout);
                }

                context.Output?.Invoke(chunk.Text);
            }
        }, CancellationToken.None);
        int exitCode;
        try
        {
            exitCode = await process.Exited.WaitAsync(deadline.Token);
        }
        catch (OperationCanceledException)
        {
            process.TerminateTree(1);
            await process.DisposeAsync();
            await DrainedAsync(pump);
            cancellationToken.ThrowIfCancellationRequested();
            throw new GameProcessException($"{codePrefix}_stalled", $"{what} stopped making progress, or ran too long; the console has what it printed.");
        }

        await process.DisposeAsync();
        await DrainedAsync(pump);
        if (exitCode != 0)
        {
            throw new GameProcessException($"{codePrefix}_failed",
                $"{what} exited with code {exitCode.ToString(System.Globalization.CultureInfo.InvariantCulture)}; the console has what it printed.");
        }
    }

    /// <summary>
    /// Waits for what the installer printed last, but not for long: a process it left behind outside its Job could keep
    /// the output open, and the install would never end.
    /// </summary>
    private static async Task DrainedAsync(Task pump)
    {
        try
        {
            await pump.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (TimeoutException)
        {
            // The rest of its output is not shown.
        }
    }

    /// <summary>Runs one step that is not a SteamCMD step.</summary>
    public void Run(InstallStep step, string serverDirectory)
    {
        ArgumentNullException.ThrowIfNull(step);
        switch (step)
        {
            case EnsureDirectoryStep ensure:
                files.CreateDirectory(serverDirectory, ensure.Path);
                break;
            case WriteFileIfMissingStep write:
                using (var existing = files.OpenRead(serverDirectory, write.Path))
                {
                    if (existing is null)
                    {
                        using var content = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(write.Content));
                        files.Write(serverDirectory, write.Path, content);
                    }
                }

                break;
            case CopyFileIfMissingStep copy:
                CopyIfMissing(serverDirectory, copy);
                break;
            case TestGameServerStep test:
                CopyTestGame(serverDirectory, test.Path);
                break;
            default:
                throw new GameProcessException("install.unsupported_step", $"This agent cannot run the install step {step.GetType().Name}.");
        }
    }

    /// <summary>Largest file <see cref="CopyFileIfMissingStep"/> copies (settings files, not game data).</summary>
    public const long MaxCopySize = 16L * 1024 * 1024;

    private void CopyIfMissing(string serverDirectory, CopyFileIfMissingStep copy)
    {
        using (var existing = files.OpenRead(serverDirectory, copy.To))
        {
            if (existing is not null)
            {
                return;
            }
        }

        using var source = files.OpenRead(serverDirectory, copy.From)
            ?? throw new GameProcessException("install.copy_source_missing", $"'{copy.From}' does not exist; the game's install did not create it.");
        using var content = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = source.Read(buffer)) > 0)
        {
            if (content.Length + read > MaxCopySize)
            {
                throw new GameProcessException("install.copy_too_large", $"'{copy.From}' is larger than {MaxCopySize / 1024 / 1024} MiB.");
            }

            content.Write(buffer, 0, read);
        }

        content.Position = 0;
        files.Write(serverDirectory, copy.To, content);
    }

    /// <summary>The Steam client's libraries <see cref="CopySteamClient"/> copies, as SteamCMD keeps them.</summary>
    public static readonly IReadOnlyList<string> SteamClientFiles = ["steamclient64.dll", "tier0_s64.dll", "vstdlib_s64.dll"];

    /// <summary>Largest Steam client library copied (steamclient64.dll is about 26 MB).</summary>
    public const long MaxSteamClientFileSize = 256L * 1024 * 1024;

    // The organization of Valve's code signing certificates: "Valve" (2025), then "Valve Corp." (2026).
    private static readonly string[] s_valveSigners = ["Valve Corp.", "Valve"];

    /// <summary>
    /// Copies the Steam client's libraries from the server's SteamCMD into <paramref name="folder"/> (Pulsar 1.0.25,
    /// <see cref="SteamCmdStep.SteamClient"/>): a game server looks for them beside its executable when its account has
    /// no Steam client. SteamCMD runs as the server's account, which can change its folder, so each file is read into
    /// the agent's own temporary file and written only once that copy is signed by Valve; every run replaces them, as
    /// SteamCMD updates itself.
    /// </summary>
    public void CopySteamClient(string serverDirectory, string folder)
    {
        var signatures = options.CodeSignatures
            ?? throw new GameProcessException("steamclient.untrusted", "This agent cannot check code signatures, so it does not copy Steam's client libraries.");
        foreach (var name in SteamClientFiles)
        {
            var checkedCopy = Path.GetTempFileName();
            try
            {
                using (var source = files.OpenRead(serverDirectory, $"{Steam.SteamCmdRunner.WorkingDirectory}/{name}")
                    ?? throw new GameProcessException("steamclient.missing", $"SteamCMD has no {name} to copy."))
                using (var copy = File.Create(checkedCopy))
                {
                    var buffer = new byte[81920];
                    int read;
                    while ((read = source.Read(buffer)) > 0)
                    {
                        if (copy.Length + read > MaxSteamClientFileSize)
                        {
                            throw new GameProcessException("steamclient.too_large", $"SteamCMD's {name} is larger than {MaxSteamClientFileSize / 1024 / 1024} MiB.");
                        }

                        copy.Write(buffer, 0, read);
                    }
                }

                if (!s_valveSigners.Any(signer => signatures.IsSignedBy(checkedCopy, signer)))
                {
                    throw new GameProcessException("steamclient.untrusted", $"SteamCMD's {name} is not signed by Valve; it was not copied.");
                }

                using var verified = File.OpenRead(checkedCopy);
                files.Write(serverDirectory, $"{folder}/{name}", verified);
            }
            finally
            {
                File.Delete(checkedCopy);
            }
        }
    }

    /// <summary>
    /// The Steam client's libraries of the server's Linux SteamCMD and where Steam for Linux keeps them in its user's home
    /// (<c>~/.steam/sdk64</c>, <c>~/.steam/sdk32</c>), where a Linux game server looks for them (Counter-Strike 2).
    /// </summary>
    public static readonly IReadOnlyList<(string Source, string Destination)> LinuxSteamClientFiles =
    [
        ("linux64/steamclient.so", ".steam/sdk64/steamclient.so"),
        ("linux32/steamclient.so", ".steam/sdk32/steamclient.so"),
    ];

    /// <summary>
    /// <see cref="SteamCmdStep.SteamClient"/> on Linux: the server's SteamCMD's <c>steamclient.so</c> files are copied
    /// into the game's home (<paramref name="home"/>: the server's folder, or its runtime's user profile), every run, as
    /// SteamCMD updates them. Linux libraries carry no signature to check; both ends are the server's own (its SteamCMD
    /// copy, its home), read and written as its user, and only its own game loads them, so nothing crosses to another
    /// account.
    /// </summary>
    public void CopyLinuxSteamClient(string serverDirectory, string? home)
    {
        foreach (var (source, destination) in LinuxSteamClientFiles)
        {
            using var stream = files.OpenRead(serverDirectory, $"{Steam.SteamCmdRunner.WorkingDirectory}/{source}")
                ?? throw new GameProcessException("steamclient.missing", $"SteamCMD has no {source} to copy.");
            if (stream.CanSeek && stream.Length > MaxSteamClientFileSize)
            {
                throw new GameProcessException("steamclient.too_large", $"SteamCMD's {source} is larger than {MaxSteamClientFileSize / 1024 / 1024} MiB.");
            }

            files.Write(serverDirectory, home is { Length: > 0 } ? $"{home}/{destination}" : destination, stream);
        }
    }

    /// <summary>A path inside the server directory whose existing components are real directories, never links.</summary>
    public static string Resolve(string serverDirectory, string relativePath)
    {
        if (!ManifestValidator.IsValidRelativePath(relativePath))
        {
            throw new GameProcessException("install.invalid_path", $"'{relativePath}' is not a valid path inside the server directory.");
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(serverDirectory));
        var current = root;
        foreach (var segment in relativePath.Split('/'))
        {
            current = Path.Combine(current, segment);
            if ((File.Exists(current) || Directory.Exists(current)) && File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
            {
                throw new GameProcessException("install.reparse_point",
                    $"'{Path.GetRelativePath(root, current)}' is a junction or link; the agent does not write through one.");
            }
        }

        return current;
    }

    private void CopyTestGame(string serverDirectory, string destination)
    {
        if (!options.TestGameAvailable)
        {
            throw new GameProcessException("install.test_game_unavailable", "This agent was not started with the test game server.");
        }

        var source = Path.GetFullPath(options.TestGameDirectory!);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file).Replace(Path.DirectorySeparatorChar, '/');
            using (var content = File.OpenRead(file))
            {
                files.Write(serverDirectory, $"{destination}/{relative}", content);
            }

            // Linux runs a program by its execute bits, which a copy does not keep.
            if (!OperatingSystem.IsWindows() && File.GetUnixFileMode(file).HasFlag(UnixFileMode.UserExecute))
            {
                files.SetExecutable(serverDirectory, $"{destination}/{relative}");
            }
        }
    }
}

/// <summary>What an update check found for one install step (Pulsar 1.0.9).</summary>
/// <param name="Installed">What the server has (a Steam build id, a Minecraft version); null when it cannot be told.</param>
/// <param name="Latest">What the step would install now.</param>
/// <param name="Available">The step would install something the server does not have.</param>
public sealed record GameBuild(string? Installed, string Latest, bool Available);
