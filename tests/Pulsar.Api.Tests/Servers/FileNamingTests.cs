using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Pulsar.Api.Servers;
using Pulsar.Api.Tests.Infrastructure;
using Pulsar.Application.Servers;
using Pulsar.Contracts;
using Pulsar.Domain.Common;

namespace Pulsar.Api.Tests.Servers;

/// <summary>
/// The names a server's files may have are those of its node's platform: a Linux node keeps files such as <c>aux.cfg</c>,
/// <c>a:b</c> and <c>name.</c> that Windows would read as devices, streams or other names, and a Windows node (or one that
/// never said) refuses them as before. The separators, dot segments and control characters stay refused on both.
/// </summary>
public sealed class FileNamingTests(PulsarApiFactory factory) : IClassFixture<PulsarApiFactory>
{
    private static readonly string[] s_oddNames = ["aux.cfg", "nul.txt", "a:b", "name."];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [DatabaseFact]
    public async Task ALinuxNodesFilesAreListedEditedMovedAndDeletedUnderTheirNames()
    {
        using var admin = await factory.CreateAdminClientAsync();
        var (server, agent) = await ServerOnAsync(admin, "linux-x64", "files-linux-names");
        await using var _ = agent;

        var listing = await ListAsync(admin, server, "cfg");
        Assert.Equal(s_oddNames, listing.Entries.Select(e => e.Name));
        Assert.Equal(0, listing.Skipped);
        await EnsureAsync(await admin.GetAsync($"/api/v1/servers/{server}/files?path={Uri.EscapeDataString("a:b/aux.cfg")}"));

        using var deleted = await admin.Http.DeleteAsync(new Uri($"/api/v1/servers/{server}/files?path={Uri.EscapeDataString("cfg/nul.txt")}", UriKind.Relative), Ct);
        await EnsureAsync(deleted);
        using var created = await admin.PostAsync($"/api/v1/servers/{server}/files/directories", new FilePathRequest("a:b"));
        await EnsureAsync(created);
        using var moved = await admin.PostAsync($"/api/v1/servers/{server}/files/move", new MoveFileRequest("aux.cfg", "name."));
        await EnsureAsync(moved);

        var commands = Received(agent);
        Assert.Contains(commands, c => c is DeleteFileCommand { Path: "cfg/nul.txt" });
        Assert.Contains(commands, c => c is CreateDirectoryCommand { Path: "a:b" });
        Assert.Contains(commands, c => c is MoveFileCommand { Path: "aux.cfg", Destination: "name." });
    }

    [DatabaseFact]
    public async Task ALinuxNodeStillRefusesSeparatorsDotSegmentsAndControlCharacters()
    {
        using var admin = await factory.CreateAdminClientAsync();
        var (server, agent) = await ServerOnAsync(admin, "linux-x64", "files-linux-refused");
        await using var _ = agent;

        foreach (var path in new[] { "..", "../x", "a\\b", "a//b", "a\nb", "a?b" })
        {
            await ProblemAsync(await admin.GetAsync($"/api/v1/servers/{server}/files?path={Uri.EscapeDataString(path)}"), FileErrors.InvalidPath);
        }

        Assert.DoesNotContain(Received(agent), c => c is ListFilesCommand);
    }

    [DatabaseFact]
    public async Task AWindowsNodeKeepsRefusingTheNamesOfDevicesStreamsAndTrailingDots()
    {
        using var admin = await factory.CreateAdminClientAsync();
        var (server, agent) = await ServerOnAsync(admin, "windows-x64", "files-windows-names");
        await using var _ = agent;

        foreach (var path in new[] { "aux.cfg", "cfg/nul.txt", "a:b", "name.", "name " })
        {
            await ProblemAsync(await admin.GetAsync($"/api/v1/servers/{server}/files?path={Uri.EscapeDataString(path)}"), FileErrors.InvalidPath);
        }

        // What the node says it holds under those names is left out and counted, as before.
        var listing = await ListAsync(admin, server, "cfg");
        Assert.Empty(listing.Entries);
        Assert.Equal(s_oddNames.Length, listing.Skipped);
        Assert.DoesNotContain(Received(agent), c => c is DeleteFileCommand or CreateDirectoryCommand);
    }

    [DatabaseFact]
    public async Task SftpOnALinuxNodeStatsPagesAndRenamesTheSameNames()
    {
        using var admin = await factory.CreateAdminClientAsync();
        var (server, agent) = await ServerOnAsync(admin, "linux-x64", "files-linux-sftp");
        await using var _ = agent;
        agent.Answer = command => command switch
        {
            ListFilesCommand => new FileListResult([.. s_oddNames.Select(n => new FileEntry(n, FileEntryKind.File, 1, DateTimeOffset.UnixEpoch))], false),
            StatFileCommand c => new FileEntryResult(new FileEntry(ServerFilePath.Name(c.Path), FileEntryKind.File, 1, DateTimeOffset.UnixEpoch), "1-2"),
            _ => null,
        };
        await using var scope = factory.Services.CreateAsyncScope();
        var files = scope.ServiceProvider.GetRequiredService<ServerFiles>();
        var id = new ServerId(server);

        var page = await files.ListPageAsync(id, "a:b", "aux.cfg", Ct);
        var stat = await files.StatAsync(id, "a:b/nul.txt", Ct);
        var moved = await files.MoveAsync(id, "aux.cfg", "name.", replace: true, Ct);

        Assert.True(page.IsSuccess, page.Error?.Message);
        Assert.Equal(["name.", "nul.txt"], page.Value.Entries.Select(e => e.Name).Order(StringComparer.Ordinal));
        Assert.True(stat.IsSuccess, stat.Error?.Message);
        Assert.Equal("nul.txt", stat.Value.Entry.Name);
        Assert.True(moved.IsSuccess, moved.Error?.Message);
        // Still refused: a backslash and a control character.
        Assert.Equal(FileErrors.InvalidPath, (await files.StatAsync(id, "a\b", Ct)).Error!.Code);
        Assert.Equal(FileErrors.InvalidPath, (await files.MoveAsync(id, "a", "b\nc", replace: false, Ct)).Error!.Code);
    }

    [DatabaseFact]
    public async Task ANodeThatNeverSaidItsPlatformIsAWindowsOne()
    {
        using var admin = await factory.CreateAdminClientAsync();
        var (server, agent) = await ServerOnAsync(admin, platform: null, "files-no-platform");
        await using var _ = agent;

        await ProblemAsync(await admin.GetAsync($"/api/v1/servers/{server}/files?path={Uri.EscapeDataString("aux.cfg")}"), FileErrors.InvalidPath);
    }

    private async Task<(Guid Server, TestAgent Agent)> ServerOnAsync(PanelClient admin, string? platform, string name)
    {
        var node = await NodeApi.CreateAsync(admin, name);
        var agent = new TestAgent(factory) { HelloInventory = TestAgent.Inventory with { Platform = platform } };
        await agent.EnrollAsync(node.Enrollment.Token, node.Enrollment.PanelKeyFingerprint);
        string[] capabilities = [.. typeof(AgentCapabilities).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string)).Select(f => (string)f.GetRawConstantValue()!)];
        await agent.ConnectAsync((await agent.AuthenticateAsync()).AccessToken, capabilities);
        await InProcessAgent.EventuallyAsync(async () => (await NodeApi.GetAsync(admin, node.Node.Id)).Node.Connected, "agent connected");
        var created = await ServerApi.CreateAsync(admin, node.Node.Id, name);
        agent.Answer = command => command is ListFilesCommand
            ? new FileListResult([.. s_oddNames.Select(n => new FileEntry(n, FileEntryKind.File, 1, DateTimeOffset.UnixEpoch))], false)
            : null;
        return (created.Server.Id, agent);
    }

    private static List<AgentCommand> Received(TestAgent agent)
    {
        lock (agent.ReceivedCommands)
        {
            return [.. agent.ReceivedCommands.Select(c => c.Command)];
        }
    }

    private static async Task<FileListing> ListAsync(PanelClient client, Guid server, string path)
    {
        using var response = await client.GetAsync($"/api/v1/servers/{server}/files?path={Uri.EscapeDataString(path)}");
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Ct)}");
        return (await response.Content.ReadFromJsonAsync<FileListing>(AccessScenario.Json, Ct))!;
    }

    private static async Task EnsureAsync(HttpResponseMessage response)
    {
        using (response)
        {
            Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Ct)}");
        }
    }

    private static async Task ProblemAsync(HttpResponseMessage response, string code)
    {
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(Ct);
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{(int)response.StatusCode}: {body}");
            using var problem = JsonDocument.Parse(body);
            Assert.Equal(code, problem.RootElement.GetProperty("code").GetString());
        }
    }
}
