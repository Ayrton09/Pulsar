using Microsoft.Extensions.Logging.Abstractions;
using Pulsar.Agent.Core.Processes;
using Pulsar.Agent.Core.Servers;
using Pulsar.Agent.Core.Steam;
using Pulsar.Contracts;
using Pulsar.Manifests;

namespace Pulsar.Agent.Core.Tests;

/// <summary>Pulsar 1.1.0: Workshop items the agent downloads before a start (Conan Exiles' mods in its modlist.txt).</summary>
public sealed class WorkshopDownloaderTests : IDisposable
{
    private const string ListFile = "ConanSandbox/Mods/modlist.txt";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pulsar-workshop-" + Guid.NewGuid().ToString("N"));
    private readonly List<SteamCmdJob> _jobs = [];

    public WorkshopDownloaderTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private ServerDefinition Definition(params ulong[] ids) =>
        new(Guid.NewGuid(), "abcd1234", _root, ProcessIdentity.CurrentUser,
            new LaunchPlan("game.exe", "", [], new Dictionary<string, string>(), new ConsoleDefinition(ManifestConsoleMode.Pipes),
                new ProcessAliveReadiness(0), new StopDefinition([new CtrlCStop()], 15))
            {
                WorkshopDownloads = [new RenderedWorkshopDownload(440900, ids, ListFile, ".pak")],
            },
            AutoStart: false, RestartOnCrash: false);

    /// <summary>SteamCMD's part: the items' files where it leaves them.</summary>
    private WorkshopDownloader Downloader(Func<SteamCmdJob, Task>? download = null) =>
        new((job, _, _) =>
        {
            _jobs.Add(job);
            if (download is not null)
            {
                return download(job);
            }

            foreach (var id in job.WorkshopItems!)
            {
                Item(id, $"Mod{id}.pak");
            }

            return Task.CompletedTask;
        }, new DirectServerFiles(), TimeProvider.System);

    private string Item(ulong id, string name)
    {
        var folder = Path.Combine(_root, "steamapps", "workshop", "content", "440900", id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, name), "pak");
        return Path.Combine(folder, name);
    }

    private string[] Lines() => File.ReadAllLines(Path.Combine(_root, "ConanSandbox", "Mods", "modlist.txt"));

    private static ServerConsole Console() => new(new ConsoleBuffer(TimeProvider.System));

    [Fact]
    public async Task TheItemsAreDownloadedAndListedInTheirOrderWithTheLinesUsersAdded()
    {
        Directory.CreateDirectory(Path.Combine(_root, "ConanSandbox", "Mods"));
        File.WriteAllText(Path.Combine(_root, "ConanSandbox", "Mods", "modlist.txt"), "*ByHand.pak\n\n");

        await Downloader().PrepareAsync(Definition(22, 11), Console(), CancellationToken.None);

        var job = Assert.Single(_jobs);
        Assert.Equal(440900, job.AppId);
        Assert.Equal([22UL, 11UL], job.WorkshopItems!);
        Assert.Null(job.Login);
        Assert.Equal([Path.GetFullPath(Item(22, "Mod22.pak")), Path.GetFullPath(Item(11, "Mod11.pak")), "*ByHand.pak"], Lines());

        // 22 is taken out: its line goes, the user's stays, and nothing is downloaded for an empty list.
        await Downloader().PrepareAsync(Definition(11), Console(), CancellationToken.None);
        Assert.Equal([Path.GetFullPath(Item(11, "Mod11.pak")), "*ByHand.pak"], Lines());
        await Downloader().PrepareAsync(Definition(), Console(), CancellationToken.None);
        Assert.Equal(["*ByHand.pak"], Lines());
        Assert.Equal(2, _jobs.Count);
    }

    [Fact]
    public async Task OnlyTheItemsFilesWithTheExtensionAreListed()
    {
        var downloader = Downloader(job =>
        {
            Item(5, "B.pak");
            Item(5, "A.pak");
            Item(5, "readme.txt");
            if (!OperatingSystem.IsWindows())
            {
                Item(5, "Bad\nName.pak"); // a line break in a name would add a line of its own
            }

            return Task.CompletedTask;
        });

        await downloader.PrepareAsync(Definition(5), Console(), CancellationToken.None);

        Assert.Equal([Path.GetFullPath(Item(5, "A.pak")), Path.GetFullPath(Item(5, "B.pak"))], Lines());
    }

    [Fact]
    public async Task AFailedDownloadStartsWithWhatIsThereOrStopsTheStartWhenAnItemIsMissing()
    {
        Item(1, "One.pak");
        var console = Console();
        var failing = Downloader(_ => throw new GameProcessException("steamcmd.failed", "Steam is down."));

        await failing.PrepareAsync(Definition(1), console, CancellationToken.None);
        Assert.Equal([Path.GetFullPath(Item(1, "One.pak"))], Lines());
        Assert.Contains(console.Buffer.Read(null, 100_000), l => l.Text.Contains("could not be updated", StringComparison.Ordinal));

        var missing = await Assert.ThrowsAsync<GameProcessException>(() => failing.PrepareAsync(Definition(1, 2), Console(), CancellationToken.None));
        Assert.Equal("workshop.download_failed", missing.Code);
    }

    [Fact]
    public async Task AnItemWithoutAFileTheGameLoadsIsNotListedAndTheConsoleSaysSo()
    {
        var console = Console();
        var downloader = Downloader(_ =>
        {
            Item(8, "readme.txt");
            return Task.CompletedTask;
        });

        await downloader.PrepareAsync(Definition(8), console, CancellationToken.None);

        Assert.False(File.Exists(Path.Combine(_root, "ConanSandbox", "Mods", "modlist.txt")));
        Assert.Contains(console.Buffer.Read(null, 100_000), l => l.Text.Contains("Workshop item 8 has no .pak file", StringComparison.Ordinal));
    }

    [Fact]
    public void SteamCmdDownloadsEachItemAnonymouslyWithNumbersOnly()
    {
        var job = new SteamCmdJob(Guid.NewGuid(), _root, ProcessIdentity.CurrentUser, 440900, null, null, Validate: true) { WorkshopItems = [880454836, 3720904511] };

        var arguments = SteamCmdRunner.Arguments(job);

        Assert.Equal(["+login", "anonymous", "+workshop_download_item", "440900", "880454836", "+workshop_download_item", "440900", "3720904511", "+quit"],
            arguments.SkipWhile(a => a != "+login"));
        Assert.DoesNotContain("+app_update", arguments);
        Assert.IsType<SteamCmdLine.Success>(SteamCmdOutput.Parse(
            "Success. Downloaded item 3720904511 to \"c:\\servers\\steamapps\\workshop\\content\\440900\\3720904511\" (2854371 bytes) Unloading Steam API...OK"));
    }

    [Fact]
    public void MergeKeepsTheFilesLineBreaks() =>
        Assert.Equal("a\r\nb\r\n", WorkshopDownloader.Merge("old\r\nb\r\n", ["old"], ["a"]));

    [Fact]
    public async Task AStopCancelsTheDownloadsAndTheServerStaysStopped()
    {
        var processes = new FakeProcessManager();
        var events = new RecordingEvents();
        var started = new TaskCompletionSource();
        await using var supervisor = new ServerSupervisor(Definition(7), processes, events, TimeProvider.System, new SupervisorOptions(), NullLogger.Instance,
            new DirectServerFiles(), prepare: async (_, cancellationToken) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            });

        await supervisor.StartAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var stop = await supervisor.StopAsync().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await supervisor.FlushAsync();

        Assert.Equal(AckStatus.AlreadyInState, stop);
        Assert.Equal(RuntimeState.Offline, supervisor.Snapshot.State);
        Assert.Empty(processes.Started);
    }
}
