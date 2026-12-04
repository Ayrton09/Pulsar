using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pulsar.Api.Access;
using Pulsar.Api.Realtime;
using Pulsar.Api.Servers;
using Pulsar.Api.Tests.Infrastructure;
using Pulsar.Application.Abstractions;
using Pulsar.Application.Access;
using Pulsar.Application.Servers;
using Pulsar.Contracts;
using Pulsar.Domain.Access;
using Pulsar.Domain.Common;
using Pulsar.Domain.Scheduling;
using Pulsar.Domain.Servers;

namespace Pulsar.Api.Tests.Servers;

/// <summary>
/// Moving a server to another node (Pulsar 1.0.16), as the same server: backed up on its node, installed on the other,
/// the backup restored there (relayed by the panel), then its old copy deleted with that node's allocations and
/// backups; a move that fails before then leaves it on its old node as it was.
/// </summary>
public sealed class ServerTransferTests(PulsarApiFactory factory) : IClassFixture<PulsarApiFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [DatabaseFact]
    public async Task AServerMovesToAnotherNodeAsTheSameServerWithItsFiles()
    {
        var scenario = await AccessScenario.CreateAsync(factory);
        using var admin = scenario.Admin;
        await using var first = await ConnectedAgentAsync(admin, "transfer-from");
        await using var second = await ConnectedAgentAsync(admin, "transfer-to");
        await GameServerTests.AllocateAsync(admin, first.Config!.NodeId, "0.0.0.0", "27015-27020");
        await GameServerTests.AllocateAsync(admin, second.Config!.NodeId, "0.0.0.0", "27015-27020");
        var server = await GameServerTests.InstalledAsync(admin, first, "css");
        var created = (await ServerApi.GetAsync(admin, server))!;
        var oldFolder = Path.Combine(first.ServersRoot, created.Server.ShortId);
        var config = Path.Combine("cstrike", "cfg", "server.cfg");
        Directory.CreateDirectory(Path.Combine(oldFolder, "cstrike", "cfg"));
        await File.WriteAllTextAsync(Path.Combine(oldFolder, config), "hostname \"moving along\"", Ct);
        // A file no backup rule of the game names travels too: the old copy is deleted.
        var outside = Path.Combine("cstrike", "plugins", "outside.dll");
        Directory.CreateDirectory(Path.Combine(oldFolder, "cstrike", "plugins"));
        await File.WriteAllTextAsync(Path.Combine(oldFolder, outside), "not in the rules", Ct);
        var oldPorts = await AllocationsAsync(server, first.Config.NodeId);
        Assert.NotEmpty(oldPorts);

        var nodeViewer = await scenario.CreateUserAsync("transfer-node-viewer");
        RoleSummary nodeRole;
        using (var role = await admin.PostAsync("/api/v1/roles", new CreateRoleRequest("transfer-node-view", null,
                   PermissionScope.Node, [Permissions.Server.View, Permissions.Server.ConsoleView])))
        {
            await AccessScenario.EnsureSuccessAsync(role);
            nodeRole = (await role.Content.ReadFromJsonAsync<RoleSummary>(AccessScenario.Json, Ct))!;
        }

        using (var grant = await admin.PutAsync($"/api/v1/users/{nodeViewer.Id}/nodes/{first.Config.NodeId}/roles/{nodeRole.Id}", new { }))
        {
            await AccessScenario.EnsureSuccessAsync(grant);
        }

        var directViewer = await scenario.CreateUserAsync("transfer-direct-viewer");
        var directRole = await Sftp.SftpTesting.ServerRoleAsync(scenario, "transfer-direct-view", Permissions.Server.View, Permissions.Server.ConsoleView);
        await Sftp.SftpTesting.GrantAsync(admin, directViewer.Id, server, directRole.Id);
        using var nodeClient = await scenario.SignInAsync("transfer-node-viewer");
        using var directClient = await scenario.SignInAsync("transfer-direct-viewer");
        await using var oldWatch = await BrowserHub.ConnectAsync(factory, nodeClient);
        await using var directWatch = await BrowserHub.ConnectAsync(factory, directClient);
        Assert.NotNull(await oldWatch.Connection.InvokeAsync<ServerWatch?>("WatchServerAtNode", server, first.Config.NodeId, Ct));
        Assert.NotNull(await directWatch.Connection.InvokeAsync<ServerWatch?>("WatchServerAtNode", server, first.Config.NodeId, Ct));
        Assert.NotNull(await oldWatch.Connection.InvokeAsync<ConsoleSnapshot?>("WatchConsole", server, null, Ct));
        Assert.NotNull(await directWatch.Connection.InvokeAsync<ConsoleSnapshot?>("WatchConsole", server, null, Ct));

        // The old copy is deleted: installing it is not enough.
        using (var installer = await scenario.SignedInWithAsync("installer", Permissions.Server.View, Permissions.Server.Install,
                   Permissions.Server.Create, Permissions.Server.BackupsCreate))
        using (var refused = await installer.PostAsync($"/api/v1/servers/{server}/transfer", new TransferServerRequest(second.Config!.NodeId)))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }

        // A backup someone locked to keep is only on the old node, whose backups the move deletes: they decide first
        // (audit of 1.1.4: it went without a word).
        Guid locked;
        using (var made = await admin.PostAsync($"/api/v1/servers/{server}/backups", new CreateBackupRequest("kept")))
        {
            await AccessScenario.EnsureSuccessAsync(made);
            locked = (await made.Content.ReadFromJsonAsync<BackupView>(AccessScenario.Json, Ct))!.Id;
        }

        await InProcessAgent.EventuallyAsync(async () =>
            (await admin.Http.GetFromJsonAsync<BackupList>(new Uri($"/api/v1/servers/{server}/backups", UriKind.Relative), AccessScenario.Json, Ct))!
                .Backups.Single(b => b.Id == locked).Status == BackupStatus.Completed, "the backup made");
        using (var lockIt = await admin.PutAsync($"/api/v1/servers/{server}/backups/{locked}/lock", new LockBackupRequest(true)))
        {
            await AccessScenario.EnsureSuccessAsync(lockIt);
        }

        using (var refused = await admin.PostAsync($"/api/v1/servers/{server}/transfer", new TransferServerRequest(second.Config!.NodeId)))
        {
            await Auth.SetupTests.AssertProblemAsync(refused, HttpStatusCode.Conflict, "server.transfer_locked_backups");
        }

        using (var unlock = await admin.PutAsync($"/api/v1/servers/{server}/backups/{locked}/lock", new LockBackupRequest(false)))
        {
            await AccessScenario.EnsureSuccessAsync(unlock);
        }

        using (var moving = await admin.PostAsync($"/api/v1/servers/{server}/transfer", new TransferServerRequest(second.Config!.NodeId)))
        {
            await AccessScenario.EnsureSuccessAsync(moving);
        }

        // Nothing else happens to it meanwhile: no start, and no file changed (it would stay on the copy being left, or land
        // in the new one's restore), directly or by an operation; reading goes on.
        using (var start = await admin.PostAsync($"/api/v1/servers/{server}/start"))
        {
            Assert.Equal(HttpStatusCode.Conflict, start.StatusCode);
        }

        using (var folder = await admin.PostAsync($"/api/v1/servers/{server}/files/directories", new FilePathRequest("cstrike/maps")))
        {
            await Auth.SetupTests.AssertProblemAsync(folder, HttpStatusCode.Conflict, "server.transferring");
        }

        using (var zip = await admin.PostAsync($"/api/v1/servers/{server}/files/compress", new CompressFilesRequest("cstrike", ["cfg"], "cstrike/cfg.zip")))
        {
            await Auth.SetupTests.AssertProblemAsync(zip, HttpStatusCode.Conflict, "server.transferring");
        }

        using (var listing = await admin.GetAsync($"/api/v1/servers/{server}/files?path=cstrike"))
        {
            Assert.Equal(HttpStatusCode.OK, listing.StatusCode);
        }

        var transfer = await EndedAsync(server);
        Assert.True(transfer.Status == SequenceStatus.Succeeded, $"{transfer.Status} {transfer.ErrorCode} {transfer.Message}");
        var moved = (await ServerApi.GetAsync(admin, server))!;
        Assert.Equal((second.Config.NodeId, created.Server.ShortId, created.Server.Name), (moved.Server.NodeId, moved.Server.ShortId, moved.Server.Name));
        Assert.Contains("moving along", await File.ReadAllTextAsync(Path.Combine(second.ServersRoot, created.Server.ShortId, config), Ct), StringComparison.Ordinal);
        Assert.Equal("not in the rules", await File.ReadAllTextAsync(Path.Combine(second.ServersRoot, created.Server.ShortId, outside), Ct));

        // Its old copy is gone, with that node's allocations and backups; the backup that came along is the new node's.
        await InProcessAgent.EventuallyAsync(() => Task.FromResult(!Directory.Exists(oldFolder)), "the old copy deleted");
        Assert.Empty(await AllocationsAsync(server, first.Config.NodeId));
        Assert.NotEmpty(await AllocationsAsync(server, second.Config.NodeId));
        var backups = await admin.Http.GetFromJsonAsync<BackupList>(new Uri($"/api/v1/servers/{server}/backups", UriKind.Relative), AccessScenario.Json, Ct);
        Assert.Equal(BackupStatus.Completed, Assert.Single(backups!.Backups).Status);

        // Direct-server access follows the move. Old-node cleanup cannot remove the new watch.
        Assert.NotNull(await directWatch.Connection.InvokeAsync<ServerWatch?>("WatchServerAtNode", server, second.Config.NodeId, Ct));
        await directWatch.Connection.InvokeAsync("UnwatchServerAtNode", server, first.Config.NodeId, Ct);
        var before = oldWatch.Metrics.Count;
        // The console follows the move too: whoever watched it on the old node watches again (which checks again), and
        // the ones who watched before stop receiving it, whether they would still be allowed to or not.
        Assert.NotNull(await directWatch.Connection.InvokeAsync<ConsoleSnapshot?>("WatchConsole", server, null, Ct));
        var consoleBefore = oldWatch.Console.Count;

        // It runs on its new node.
        await ServerApi.CommandAsync(admin, server, "start");
        await ServerApi.WaitForAsync(admin, server, s => s.Server.RuntimeState == ServerRuntimeState.Running, "running on its new node");
        Assert.Contains(second.Processes.Started, p => !p.IsSteamCmd);
        await InProcessAgent.EventuallyAsync(() => Task.FromResult(directWatch.Metrics.Any(m => m.ServerId == server)), "usage on the moved server");
        var now = DateTimeOffset.UtcNow;
        Assert.True(await second.Channel!.DeliverAsync(nameof(IAgentHub.ConsoleOutput),
            new ServerConsoleOutput(server, [new ConsoleEntry(now.ToUnixTimeMilliseconds() * 1000, now, "printed on the new node\r\n")]), Ct));
        await InProcessAgent.EventuallyAsync(() => Task.FromResult(BrowserHub.Text(directWatch.Console).Contains("printed on the new node", StringComparison.Ordinal)),
            "the moved server's console reached the one who watched it again");
        Assert.True(await second.Channel!.DeliverAsync(nameof(IAgentHub.Metrics),
            new MetricsBatch(DateTimeOffset.UtcNow, [new ServerMetrics(server, 1, 1024, 1, TimeSpan.FromSeconds(1))]), Ct));
        // Finish a marked broadcast, then a later invocation on the old connection. Its invocation dispatcher
        // processes the marker after earlier metric messages, so this negative assertion does not race reception.
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var marker = oldWatch.Connection.On(nameof(IPanelClient.AppearanceChanged), () => { received.TrySetResult(); });
        await factory.Services.GetRequiredService<IHubContext<PanelHub, IPanelClient>>().Clients.All.AppearanceChanged();
        await received.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Null(await oldWatch.Connection.InvokeAsync<ServerWatch?>("WatchServerAtNode", server, second.Config.NodeId, Ct));
        Assert.Equal(before, oldWatch.Metrics.Count);
        Assert.Equal(consoleBefore, oldWatch.Console.Count);
        await ServerApi.CommandAsync(admin, server, "stop");
    }

    [DatabaseFact]
    public async Task AMoveThatFailsLeavesTheServerOnItsOldNodeAsItWas()
    {
        using var admin = await factory.CreateAdminClientAsync();
        await using var first = await ConnectedAgentAsync(admin, "transfer-stays");
        var second = await ConnectedAgentAsync(admin, "transfer-goes-away");
        await GameServerTests.AllocateAsync(admin, first.Config!.NodeId, "0.0.0.0", "27015-27020");
        var server = await GameServerTests.InstalledAsync(admin, first, "css");

        // A node without a free allocation for its ports is refused at once, before anything is backed up.
        using (var full = await admin.PostAsync($"/api/v1/servers/{server}/transfer", new TransferServerRequest(second.Config!.NodeId)))
        {
            Assert.Equal(HttpStatusCode.Conflict, full.StatusCode);
        }

        Assert.Equal(OperationType.ServerInstall, (await ServerApi.GetAsync(admin, server))!.RecentOperations[0].Type);
        await GameServerTests.AllocateAsync(admin, second.Config!.NodeId, "0.0.0.0", "27015-27020");
        var oldPorts = await AllocationsAsync(server, first.Config.NodeId);
        Assert.NotEmpty(oldPorts);
        await SetGameVersionAsync(server, "old-node-build");

        using (var moving = await admin.PostAsync($"/api/v1/servers/{server}/transfer", new TransferServerRequest(second.Config!.NodeId)))
        {
            await AccessScenario.EnsureSuccessAsync(moving);
        }

        // The server switches to the new node and is installed there, whose install reports another version; then the
        // new node goes away. (Not before its install ends: an operation on a node that is gone stays active until the
        // node is back, and the move with it.)
        await InProcessAgent.EventuallyAsync(async () =>
        {
            await SequenceDriver.DriveAsync(factory);
            return (await ServerApi.GetAsync(admin, server))!.Server.NodeId == second.Config.NodeId;
        }, "the server switched to the new node");
        // Without driving the move: the pass after the install would restore the backup there.
        await ServerApi.WaitForAsync(admin, server, s => s.Server.InstallState == InstallState.Installed && s.Server.ActiveOperation is null,
            "installed on the new node");
        await SetGameVersionAsync(server, "new-node-build");
        await second.DisposeAsync();
        var transfer = await EndedAsync(server);
        Assert.Equal(SequenceStatus.Failed, transfer.Status);

        var back = (await ServerApi.GetAsync(admin, server))!;
        Assert.Equal((first.Config.NodeId, InstallState.Installed, ServerRuntimeState.Offline), (back.Server.NodeId, back.Server.InstallState, back.Server.RuntimeState));
        Assert.Equal(oldPorts, await AllocationsAsync(server, first.Config.NodeId));
        // Its files on the old node are its old version's, and so is the version it shows.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            Assert.Equal("old-node-build", (await scope.ServiceProvider.GetRequiredService<IPulsarDbContext>().Servers.AsNoTracking()
                .SingleAsync(s => s.Id == new ServerId(server), Ct)).GameVersion);
        }

        Assert.Empty(await AllocationsAsync(server, second.Config.NodeId));
        await ServerApi.CommandAsync(admin, server, "start");
        await ServerApi.WaitForAsync(admin, server, s => s.Server.RuntimeState == ServerRuntimeState.Running, "running on its old node");
        await ServerApi.CommandAsync(admin, server, "stop");
    }

    private async Task<ServerSequence> EndedAsync(Guid server)
    {
        ServerSequence? transfer = null;
        await InProcessAgent.EventuallyAsync(async () =>
        {
            await SequenceDriver.DriveAsync(factory);
            await using var scope = factory.Services.CreateAsyncScope();
            transfer = await scope.ServiceProvider.GetRequiredService<IPulsarDbContext>().ServerSequences.AsNoTracking()
                .SingleOrDefaultAsync(s => s.ServerId == new ServerId(server) && s.Origin == SequenceOrigin.Transfer, Ct);
            return transfer is { Status: not SequenceStatus.Running };
        }, () => $"the transfer ended (last: {transfer?.Status} {transfer?.ErrorCode})");
        return transfer!;
    }

    // The panel may be saving the same server row (an install's result, a transfer step), so a write that lost the race is
    // read and made again.
    private async Task SetGameVersionAsync(Guid server, string version)
    {
        for (var attempt = 1; ; attempt++)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<IPulsarDbContext>();
            (await db.Servers.SingleAsync(s => s.Id == new ServerId(server), Ct)).GameInstalled(version, DateTimeOffset.UtcNow);
            try
            {
                await db.SaveChangesAsync(Ct);
                return;
            }
            catch (DbUpdateConcurrencyException) when (attempt < 10)
            {
            }
        }
    }

    private async Task<List<int>> AllocationsAsync(Guid server, Guid node)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IPulsarDbContext>().NodeAllocations.AsNoTracking()
            .Where(a => a.ServerId == new ServerId(server) && a.NodeId == new NodeId(node)).OrderBy(a => a.Port).Select(a => a.Port)
            .ToListAsync(Ct);
    }

    private async Task<InProcessAgent> ConnectedAgentAsync(PanelClient admin, string name)
    {
        var created = await NodeApi.CreateAsync(admin, name);
        var agent = new InProcessAgent(factory);
        await agent.EnrollAsync(created.Enrollment.Token, created.Enrollment.PanelKeyFingerprint);
        await agent.StartAsync();
        await InProcessAgent.EventuallyAsync(async () => (await NodeApi.GetAsync(admin, created.Node.Id)).Node.Connected, "agent connected");
        return agent;
    }
}
