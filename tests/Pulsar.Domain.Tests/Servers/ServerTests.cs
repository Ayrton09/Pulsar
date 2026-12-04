using Pulsar.Domain.Common;
using Pulsar.Domain.Nodes;
using Pulsar.Domain.Servers;

namespace Pulsar.Domain.Tests.Servers;

public sealed class ServerTests
{
    private static readonly DateTimeOffset s_now = new(2026, 10, 2, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void RenamingKeepsTheServersIdentityAndItsCurrentOperation()
    {
        var server = NewServer();
        var identity = (server.Id, server.ShortId, server.NodeId, server.TemplateId, server.CreatedAt);
        var install = Operation.Create(OperationType.ServerInstall, server.NodeId, server.Id, null, OperationRequester.User, s_now);
        Assert.True(server.BeginOperation(install, s_now).IsSuccess);

        Assert.True(server.Rename("  New panel name  ", s_now.AddMinutes(1)).IsSuccess);

        Assert.Equal("New panel name", server.Name);
        Assert.Equal(identity, (server.Id, server.ShortId, server.NodeId, server.TemplateId, server.CreatedAt));
        Assert.Equal(install.Id, server.ActiveOperationId);
        Assert.Equal(InstallState.Installing, server.InstallState);
        Assert.Equal(s_now.AddMinutes(1), server.UpdatedAt);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Name\nSecond line")]
    [InlineData("Name\u0000")]
    [InlineData("Left\u202eRight")]
    public void InvalidRenameLeavesTheExistingNameAlone(string? name)
    {
        var server = NewServer();
        var previous = (server.Name, server.UpdatedAt);

        Assert.Equal(ServerErrors.NameInvalid, server.Rename(name, s_now.AddMinutes(1)).Error);
        Assert.Equal(previous, (server.Name, server.UpdatedAt));
    }

    [Fact]
    public void RenamingUsesTheSameLengthLimitAsCreation()
    {
        var server = NewServer();
        Assert.Equal(ServerErrors.NameInvalid, server.Rename(new string('x', Server.MaxNameLength + 1), s_now).Error);
        Assert.True(server.Rename(new string('x', Server.MaxNameLength), s_now).IsSuccess);
    }

    // Names go into notification titles and email subjects: no line breaks or other control characters.
    [Theory]
    [InlineData("Retakes\nBcc: someone")]
    [InlineData("Retakes\u0007")]
    public void ServerAndNodeNamesHaveNoControlCharacters(string name)
    {
        Assert.Equal(ServerErrors.NameInvalid, Server.Create(NodeId.New(), TemplateId.New(), name, null, Server.NewShortId(), s_now).Error);
        Assert.Equal(NodeErrors.NameInvalid, Node.Create(name, null, null, s_now).Error);

        var node = Node.Create("Buenos Aires", null, null, s_now).Value!;
        Assert.Equal(NodeErrors.NameInvalid, node.Update(name, null, null, s_now).Error);
    }

    [Fact]
    public void ANewServerKeepsItsLastSevenBackups()
    {
        var server = NewServer();

        Assert.Equal(7, server.BackupLimit);
        Assert.True(server.SetBackupLimit(null, s_now).IsSuccess); // keeping them all is still a choice
        Assert.Null(server.BackupLimit);
    }

    [Theory]
    [InlineData(100L << 30, 6L << 30, 0, true)]
    [InlineData(100L << 30, 5L << 30, 0, true)] // 5 % exactly
    [InlineData(100L << 30, 4L << 30, 0, false)] // under 5 %
    [InlineData(100L << 30, 6L << 30, 2L << 30, false)] // under 5 % once the upload is written
    [InlineData(20L << 30, 3L << 30, 0, true)]
    [InlineData(20L << 30, (2L << 30) - 1, 0, false)] // 10 %, but under 2 GB
    [InlineData(0, 0, 0, true)] // a drive of unknown size
    public void ADriveKeepsFivePercentAndTwoGigabytesFree(long total, long free, long adding, bool keeps) =>
        Assert.Equal(keeps, DiskFloor.Keeps(total, free, adding));

    [Theory]
    [InlineData(OperationStatus.Succeeded, InstallState.Installed)]
    [InlineData(OperationStatus.Failed, InstallState.Failed)]
    [InlineData(OperationStatus.Interrupted, InstallState.Failed)]
    [InlineData(OperationStatus.Cancelled, InstallState.NotInstalled)] // stopped on purpose: nothing failed
    public void AnInstallsOutcomeSetsTheInstallState(OperationStatus outcome, InstallState expected)
    {
        var server = NewServer();
        var install = Operation.Create(OperationType.ServerInstall, server.NodeId, server.Id, null, OperationRequester.User, s_now);
        Assert.True(server.BeginOperation(install, s_now).IsSuccess);
        Assert.Equal(InstallState.Installing, server.InstallState);

        install.Complete(outcome, null, null, s_now);
        server.OperationCompleted(install, s_now);

        Assert.Equal(expected, server.InstallState);
        Assert.Null(server.ActiveOperationId);
    }

    [Fact]
    public void CheckingAnOperationDoesNotReserveTheServerOrChangeItsInstallState()
    {
        var server = NewServer();
        var install = Operation.Create(OperationType.ServerInstall, server.NodeId, server.Id, null, OperationRequester.User, s_now);
        var before = server.UpdatedAt;

        Assert.True(server.CheckOperation(install).IsSuccess);
        Assert.Null(server.ActiveOperationId);
        Assert.Equal(InstallState.NotInstalled, server.InstallState);
        Assert.Equal(before, server.UpdatedAt);

        Assert.True(server.BeginOperation(install, s_now).IsSuccess);
        Assert.Equal(ServerErrors.Busy, server.CheckOperation(install).Error);
        Assert.Equal(install.Id, server.ActiveOperationId);
    }

    [Fact]
    public void AnUpdateNeedsAnInstalledStoppedServerAndKeepsItInstalledWhateverHappens()
    {
        var server = NewServer();
        var update = Operation.Create(OperationType.ServerUpdate, server.NodeId, server.Id, null, OperationRequester.User, s_now);
        Assert.Equal(ServerErrors.NotInstalled, server.BeginOperation(update, s_now).Error);

        Install(server);
        server.Observe(ServerRuntimeState.Running, ServerStateReason.Ready, null, 1, s_now, snapshot: false);
        Assert.Equal(ServerErrors.MustBeStopped, server.BeginOperation(update, s_now).Error);

        server.Observe(ServerRuntimeState.Offline, ServerStateReason.Requested, 0, 2, s_now, snapshot: false);
        Assert.True(server.BeginOperation(update, s_now).IsSuccess);
        update.Complete(OperationStatus.Cancelled, "operation.cancelled", null, s_now);
        server.OperationCompleted(update, s_now);
        Assert.Equal(InstallState.Installed, server.InstallState);
    }

    [Fact]
    public void AServerIsDownAfterACrashUntilItRunsOrIsLeftStopped()
    {
        var server = NewServer();
        server.Observe(ServerRuntimeState.Running, ServerStateReason.Ready, null, 1, s_now, snapshot: false);
        Assert.False(server.DownAfterCrash);

        server.Observe(ServerRuntimeState.Crashed, ServerStateReason.Crashed, 1, 2, s_now, snapshot: false);
        Assert.True(server.DownAfterCrash);
        server.Observe(ServerRuntimeState.Starting, ServerStateReason.AutoRestart, null, 3, s_now, snapshot: false);
        Assert.True(server.DownAfterCrash);
        server.Observe(ServerRuntimeState.Running, ServerStateReason.Ready, null, 4, s_now, snapshot: false);
        Assert.False(server.DownAfterCrash);

        server.Observe(ServerRuntimeState.Crashed, ServerStateReason.CrashLoop, 1, 5, s_now, snapshot: false);
        Assert.True(server.DownAfterCrash);
        server.Observe(ServerRuntimeState.Offline, ServerStateReason.Requested, null, 6, s_now, snapshot: false);
        Assert.False(server.DownAfterCrash);

        // An agent's Hello never arms it (no crash was told from it), but may end it.
        server.Observe(ServerRuntimeState.Crashed, ServerStateReason.Reconciled, 1, 7, s_now, snapshot: true);
        Assert.False(server.DownAfterCrash);
        server.Observe(ServerRuntimeState.Crashed, ServerStateReason.Crashed, 1, 8, s_now, snapshot: false);
        server.Observe(ServerRuntimeState.Running, ServerStateReason.Reconciled, null, 9, s_now, snapshot: true);
        Assert.False(server.DownAfterCrash);
    }

    [Fact]
    public void ProvisioningNeedsAStoppedServer()
    {
        // Provisioning rewrites the server's folder, account and spec: never under a running game.
        var server = NewServer();
        Install(server);
        server.Observe(ServerRuntimeState.Running, ServerStateReason.Ready, null, 1, s_now, snapshot: false);
        var provision = Operation.Create(OperationType.ServerProvision, server.NodeId, server.Id, null, OperationRequester.User, s_now);
        Assert.Equal(ServerErrors.MustBeStopped, server.BeginOperation(provision, s_now).Error);

        server.Observe(ServerRuntimeState.Crashed, ServerStateReason.Crashed, 1, 2, s_now, snapshot: false);
        Assert.True(server.BeginOperation(provision, s_now).IsSuccess);
    }

    [Theory]
    [InlineData(OperationType.FilesCompress)]
    [InlineData(OperationType.FilesExtract)]
    [InlineData(OperationType.BackupCreate)]
    public void TheFileManagersZipsLikeABackupRunBesideTheGame(OperationType type)
    {
        // Pulsar 1.0.11: they work on the files as the file manager does, so the game may run, start and restart meanwhile.
        var server = NewServer();
        var zip = Operation.Create(type, server.NodeId, server.Id, null, OperationRequester.User, s_now);
        Assert.Equal(ServerErrors.NotInstalled, server.BeginOperation(zip, s_now).Error);

        Install(server);
        server.Observe(ServerRuntimeState.Running, ServerStateReason.Ready, null, 1, s_now, snapshot: false);
        Assert.True(server.BeginOperation(zip, s_now).IsSuccess);
        Assert.True(server.RequestStart(s_now).IsSuccess);
        Assert.True(zip.IsCancellable);

        var update = Operation.Create(OperationType.ServerUpdate, server.NodeId, server.Id, null, OperationRequester.User, s_now);
        Assert.Equal(ServerErrors.Busy, server.BeginOperation(update, s_now).Error); // still one operation at a time
    }

    [Fact]
    public void ANewServerCanBeProvisioned()
    {
        var server = NewServer();
        var provision = Operation.Create(OperationType.ServerProvision, server.NodeId, server.Id, null, OperationRequester.User, s_now);

        Assert.True(server.BeginOperation(provision, s_now).IsSuccess);
        Assert.Equal(InstallState.Installing, server.InstallState);
    }

    [Fact]
    public void ANewServerStartsWithTheMachineAndAfterACrash()
    {
        // A server that stays off after a reboot until someone starts it is what nobody wants by default (1.0.12).
        var server = NewServer();

        Assert.True(server.AutoStart);
        Assert.True(server.RestartOnCrash);
    }

    [Fact]
    public void ExtraArgumentsAreSingleBoundedLines()
    {
        var server = NewServer();

        Assert.True(server.SetStartup(["-tickrate", "128"], autoStart: true, restartOnCrash: false, s_now).IsSuccess);
        Assert.Equal(["-tickrate", "128"], server.ExtraArguments);
        Assert.True(server.AutoStart);
        Assert.Equal(ServerErrors.ExtraArgumentsInvalid, server.SetStartup(["a\nb"], false, true, s_now).Error);
        Assert.Equal(ServerErrors.ExtraArgumentsInvalid, server.SetStartup([""], false, true, s_now).Error);
        Assert.Equal(ServerErrors.ExtraArgumentsInvalid, server.SetStartup([null!], false, true, s_now).Error); // a JSON null
        Assert.Equal(ServerErrors.ExtraArgumentsInvalid, server.SetStartup([.. Enumerable.Repeat("-x", 33)], false, true, s_now).Error);
    }

    [Fact]
    public void VariablesAreSetReplacedAndRemoved()
    {
        var server = NewServer();

        server.SetVariable("map", "de_dust2", null, s_now);
        server.SetSecretVariable("gslt", [1, 2, 3], null, s_now);
        server.SetVariable("map", "de_inferno", null, s_now);

        Assert.Equal("de_inferno", server.Variables.Single(v => v.Key == "map").Value);
        var secret = server.Variables.Single(v => v.Key == "gslt");
        Assert.True(secret.IsSecret);
        Assert.Null(secret.Value);

        server.SetSecretVariable("gslt", null, null, s_now);
        server.SetVariable("map", null, null, s_now);
        Assert.Empty(server.Variables);
    }

    [Theory]
    [InlineData("0.0.0.0", 27015, "10.0.0.1", 27015, true)]
    [InlineData("10.0.0.1", 27015, "0.0.0.0", 27015, true)]
    [InlineData("10.0.0.1", 27015, "10.0.0.1", 27015, true)]
    [InlineData("10.0.0.1", 27015, "10.0.0.2", 27015, false)]
    [InlineData("0.0.0.0", 27015, "0.0.0.0", 27016, false)]
    public void AllocationsOverlapOnTheSamePortWhenOneListensEverywhere(string first, int firstPort, string second, int secondPort, bool overlaps)
    {
        var allocation = NodeAllocation.Create(NodeId.New(), first, firstPort, null, s_now).Value;

        Assert.Equal(overlaps, allocation.Overlaps(second, secondPort));
    }

    [Theory]
    [InlineData("::1")]
    [InlineData("300.1.1.1")]
    [InlineData("host.example")]
    public void AllocationsAreIpv4(string address)
    {
        Assert.Equal(NodeErrors.AllocationAddressInvalid, NodeAllocation.Create(NodeId.New(), address, 27015, null, s_now).Error);
    }

    [Fact]
    public void ASuspendedServerIsNeitherStartedNorChangedUntilItIsUnsuspended()
    {
        var server = NewServer();
        Install(server);
        Assert.True(server.RequestStart(s_now).IsSuccess);

        Assert.True(server.Suspend("  Unpaid  ", s_now).IsSuccess);
        Assert.Equal((true, "Unpaid", DesiredState.Stopped), (server.IsSuspended, server.SuspensionReason, server.DesiredState));
        Assert.Equal(ServerErrors.Suspended, server.RequestStart(s_now).Error);
        foreach (var type in (OperationType[])[OperationType.ServerInstall, OperationType.ServerUpdate, OperationType.ServerProvision,
                     OperationType.AddonInstall, OperationType.ModsChange, OperationType.ModpackInstall])
        {
            Assert.Equal(ServerErrors.Suspended, server.BeginOperation(Operation.Create(type, server.NodeId, server.Id, null, OperationRequester.User, s_now), s_now).Error);
        }

        // Its backups stay open to whoever may still reach it.
        var backup = Operation.Create(OperationType.BackupCreate, server.NodeId, server.Id, null, OperationRequester.User, s_now);
        Assert.True(server.BeginOperation(backup, s_now).IsSuccess);
        backup.Complete(OperationStatus.Succeeded, null, null, s_now);
        server.OperationCompleted(backup, s_now);

        // Suspended again: the reason changes, not since when.
        var later = s_now.AddHours(1);
        Assert.True(server.Suspend(null, later).IsSuccess);
        Assert.Equal((s_now, (string?)null), (server.SuspendedAt!.Value, server.SuspensionReason));

        Assert.True(server.Unsuspend(later));
        Assert.False(server.Unsuspend(later));
        Assert.Equal((false, DesiredState.Stopped), (server.IsSuspended, server.DesiredState));
        Assert.True(server.RequestStart(later).IsSuccess);
    }

    [Theory]
    [InlineData("Unpaid\ninvoice")]
    [InlineData("Unpaid\u0007")]
    public void ASuspensionsReasonIsShortPlainText(string reason)
    {
        var server = NewServer();
        Assert.Equal(ServerErrors.SuspensionReasonInvalid, server.Suspend(reason, s_now).Error);
        Assert.Equal(ServerErrors.SuspensionReasonInvalid, server.Suspend(new string('a', Server.MaxSuspensionReasonLength + 1), s_now).Error);
        Assert.False(server.IsSuspended);
    }

    // Shown to whoever sees the server, as its name is (audit of 1.1.4): its lines may break, nothing else hides in it.
    [Theory]
    [InlineData("Retakes‮sekater")]
    [InlineData("Zero​width")]
    [InlineData("A bell\u0007")]
    public void ADescriptionHoldsNothingInvisible(string description) =>
        Assert.Equal(ServerErrors.DescriptionInvalid, Server.Create(NodeId.New(), TemplateId.New(), "Test", description, Server.NewShortId(), s_now).Error);

    [Theory]
    [InlineData("Retakes, 10 slots.\nRestarts at 06:00.")]
    [InlineData("Windows line\r\nbreaks")]
    [InlineData("שרת משחק")]
    public void ADescriptionOfSeveralLinesInAnyScriptIsTaken(string description) =>
        Assert.True(Server.Create(NodeId.New(), TemplateId.New(), "Test", description, Server.NewShortId(), s_now).IsSuccess);

    private static Server NewServer() =>
        Server.Create(NodeId.New(), TemplateId.New(), "Test", null, Server.NewShortId(), s_now).Value;

    private static void Install(Server server)
    {
        var install = Operation.Create(OperationType.ServerInstall, server.NodeId, server.Id, null, OperationRequester.User, s_now);
        server.BeginOperation(install, s_now);
        install.Complete(OperationStatus.Succeeded, null, null, s_now);
        server.OperationCompleted(install, s_now);
    }
}
