using System.Security.Cryptography;
using Pulsar.Domain.Common;
using Pulsar.Domain.Databases;

namespace Pulsar.Domain.Servers;

public enum InstallState
{
    NotInstalled,
    Installing,
    Installed,
    Failed,
}

/// <summary>Last state the agent observed (it owns this dimension; docs/architecture/05).</summary>
public enum ServerRuntimeState
{
    Offline,
    Starting,
    Running,
    Stopping,
    Crashed,
}

/// <summary>What the panel (a user, later the scheduler) wants.</summary>
public enum DesiredState
{
    Stopped,
    Running,
}

/// <summary>Why the server last changed state, as the agent reported it (mirrors the protocol's reasons).</summary>
public enum ServerStateReason
{
    Requested,
    Ready,
    ReadinessTimedOut,
    ExitedByItself,
    Crashed,
    CrashLoop,
    StopTimedOut,
    Killed,
    AutoRestart,
    StartFailed,
    AgentStopping,
    AgentStarted,

    /// <summary>Crashed after its memory reached the server's limit.</summary>
    MemoryLimit,

    /// <summary>Taken from an agent's Hello (reconciliation), not from a change it reported.</summary>
    Reconciled,
}

/// <summary>
/// A game server (docs/architecture/02 and 05). Three independent dimensions: the install state and the desired state
/// belong to the panel, the runtime state is what its agent observed. At most one operation runs on it at a time.
/// </summary>
public sealed class Server
{
    public const int MaxNameLength = 64;
    public const int MaxDescriptionLength = 512;
    public const int ShortIdLength = 8;
    public const int MaxExtraArguments = 32;
    public const int MaxExtraArgumentLength = 512;
    public const int MaxBackupLimit = 1000;

    /// <summary>The backups a new server keeps (a backup every 15 minutes would otherwise fill its node's drive).</summary>
    public const int DefaultBackupLimit = 7;
    public const int MinMemoryLimitMb = 128;
    public const int MaxMemoryLimitMb = 1024 * 1024; // 1 TiB
    public const int DefaultDatabaseLimit = 2;
    public const int MaxDatabaseLimit = 50;
    public const int MaxSuspensionReasonLength = 200;

    private const string ShortIdAlphabet = "abcdefghijklmnopqrstuvwxyz234567";

    private readonly List<ServerVariable> _variables = [];

    private Server()
    {
        // For EF Core materialization.
        ShortId = null!;
        Name = null!;
    }

    private Server(ServerId id, string shortId, NodeId nodeId, TemplateId templateId, string name, string? description, DateTimeOffset now)
    {
        Id = id;
        ShortId = shortId;
        NodeId = nodeId;
        TemplateId = templateId;
        Name = name;
        Description = description;
        InstallState = InstallState.NotInstalled;
        RuntimeState = ServerRuntimeState.Offline;
        DesiredState = DesiredState.Stopped;
        // A server starts with its node's agent (the machine) unless its settings say otherwise (1.0.12: off before).
        AutoStart = true;
        RestartOnCrash = true;
        BackupLimit = DefaultBackupLimit;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public ServerId Id { get; private set; }

    /// <summary>Random lowercase base32: names the server's folder and Windows account on its node.</summary>
    public string ShortId { get; private set; }

    public NodeId NodeId { get; private set; }

    public TemplateId TemplateId { get; private set; }

    public string Name { get; private set; }

    public string? Description { get; private set; }

    public InstallState InstallState { get; private set; }

    /// <summary>
    /// The game's version its last install or update reported (Pulsar 1.0.9: Minecraft's, which "latest" stands for);
    /// null when it did not say.
    /// </summary>
    public string? GameVersion { get; private set; }

    public ServerRuntimeState RuntimeState { get; private set; }

    public DesiredState DesiredState { get; private set; }

    public ServerStateReason? LastStateReason { get; private set; }

    /// <summary>The agent's sequence of the last state taken; older events are ignored.</summary>
    public long StateSequence { get; private set; }

    public DateTimeOffset? StateObservedAt { get; private set; }

    public OperationId? ActiveOperationId { get; private set; }

    /// <summary>What the active operation is: a backup leaves the server free to start and stop.</summary>
    public OperationType? ActiveOperationType { get; private set; }

    /// <summary>How many backups to keep (locked ones aside); null keeps them all.</summary>
    public int? BackupLimit { get; private set; }

    /// <summary>Where new backups are copied besides the node (Phase 10); null: on the node only.</summary>
    public BackupStorageId? BackupStorageId { get; private set; }

    /// <summary>Cap on the server's share of its node's CPU (1–100 %); null: none.</summary>
    public int? CpuLimitPercent { get; private set; }

    /// <summary>Cap on the memory the server's processes commit, in MiB; null: none.</summary>
    public int? MemoryLimitMb { get; private set; }

    /// <summary>The Steam account SteamCMD signs in with for this server (Phase 13); null: anonymous.</summary>
    public SteamAccountId? SteamAccountId { get; private set; }

    /// <summary>
    /// The Steam branch its game follows (Pulsar 1.0.14; <c>public</c>, <c>previous_build</c>); null: its template's own.
    /// </summary>
    public string? SteamBranch { get; private set; }

    /// <summary>
    /// The RCON password chosen for it (Pulsar 1.0.29), encrypted with the panel's Data Protection; null: its agent
    /// makes one. Never returned by the API: whoever chose it knows it.
    /// </summary>
    public byte[]? RconPasswordProtected { get; private set; }

    /// <summary>
    /// How many databases the server may have (Phase 13); 0: none. Its game's database (<see cref="GameDatabaseId"/>) is
    /// not counted.
    /// </summary>
    public int DatabaseLimit { get; private set; } = DefaultDatabaseLimit;

    /// <summary>
    /// The one of its databases its game keeps its data in (Pulsar 1.0.37, a manifest with a <c>database</c> section);
    /// null: the game's own files (SQLite, say).
    /// </summary>
    public ServerDatabaseId? GameDatabaseId { get; private set; }

    public bool AutoStart { get; private set; }

    public bool RestartOnCrash { get; private set; }

    /// <summary>Arguments users added after the manifest's (only when the manifest allows them), one argv entry each.</summary>
    public IReadOnlyList<string> ExtraArguments { get; private set; } = [];

    /// <summary>Values of the template's variables (missing ones use the manifest default).</summary>
    public IReadOnlyCollection<ServerVariable> Variables => _variables;

    public int? LastExitCode { get; private set; }

    public DateTimeOffset? LastStartedAt { get; private set; }

    public DateTimeOffset? LastStoppedAt { get; private set; }

    /// <summary>
    /// It crashed (or gave up restarting) and has not run since (1.0.18): its next run is told as back online to whoever
    /// was told of the crash. A stop that leaves it offline ends it too. Only changes the agent reported set it (they are
    /// what crashes are told from); an agent's Hello can only end it.
    /// </summary>
    public bool DownAfterCrash { get; private set; }

    /// <summary>
    /// Suspended by whoever hosts it (Pulsar 1.0.24, docs/architecture/05 "Suspension"): it does not run, and only users
    /// who may suspend it can reach it until it is unsuspended. Null: not suspended.
    /// </summary>
    public DateTimeOffset? SuspendedAt { get; private set; }

    /// <summary>Why it was suspended, shown to its users; null when none was given or it is not suspended.</summary>
    public string? SuspensionReason { get; private set; }

    public bool IsSuspended => SuspendedAt is not null;

    /// <summary>
    /// The user who created it within their quota (Pulsar 1.0.24) and owns it: they hold
    /// <see cref="Access.PermissionCatalog.OwnerKeys"/> on it, and its caps count against their quota. Null: nobody's (made by whoever hosts it).
    /// </summary>
    public UserId? OwnerId { get; private set; }

    /// <summary>What another system (a billing system) calls it, to find it again (Pulsar 1.0.24; <see cref="ExternalIds"/>).</summary>
    public string? ExternalId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public const int MaxGameVersionLength = 64;

    /// <summary>An install or update reported the game's version (one of letters, digits and <c>. - _ +</c>; anything else is dropped).</summary>
    public void GameInstalled(string? version, DateTimeOffset now)
    {
        GameVersion = version is { Length: > 0 and <= MaxGameVersionLength } && version.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+')
            ? version
            : null;
        UpdatedAt = now;
    }

    public static string NewShortId() => RandomNumberGenerator.GetString(ShortIdAlphabet, ShortIdLength);

    /// <summary>Whether <paramref name="value"/> has the shape of a short id (it may name no server).</summary>
    public static bool IsShortId(string? value) =>
        value is { Length: ShortIdLength } && value.All(c => ShortIdAlphabet.Contains(c, StringComparison.Ordinal));

    public static Result<Server> Create(NodeId nodeId, TemplateId templateId, string name, string? description, string shortId, DateTimeOffset now)
    {
        var trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length is 0 or > MaxNameLength || !DisplayNames.IsDisplayable(trimmed))
        {
            return ServerErrors.NameInvalid;
        }

        var cleanDescription = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        if (cleanDescription?.Length > MaxDescriptionLength)
        {
            return ServerErrors.DescriptionTooLong;
        }

        // Shown to whoever sees the server, as its name is: nothing that hides in it or reorders it. Its lines may break.
        if (cleanDescription is not null && !DisplayNames.IsDisplayable(cleanDescription.ReplaceLineEndings("")))
        {
            return ServerErrors.DescriptionInvalid;
        }

        if (!IsShortId(shortId))
        {
            throw new ArgumentException("Invalid short id.", nameof(shortId));
        }

        return new Server(ServerId.New(), shortId, nodeId, templateId, trimmed, cleanDescription, now);
    }

    /// <summary>The panel's display name; the server's identity, files and game configuration keep their own values.</summary>
    public Result Rename(string? name, DateTimeOffset now)
    {
        var trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length is 0 or > MaxNameLength || !DisplayNames.IsDisplayable(trimmed))
        {
            return ServerErrors.NameInvalid;
        }

        Name = trimmed;
        UpdatedAt = now;
        return Result.Success();
    }

    /// <summary>Whether the server can take the operation now, without changing it.</summary>
    public Result CheckOperation(Operation operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (ActiveOperationId is not null)
        {
            return ServerErrors.Busy;
        }

        // Suspended: its game is neither put on a node nor changed until it is unsuspended; its backups, files and deletion
        // stay open to whoever may still reach it.
        if (IsSuspended && operation.Type is OperationType.ServerProvision or OperationType.ServerInstall or OperationType.ServerUpdate
                or OperationType.AddonInstall or OperationType.AddonRemove or OperationType.ModsChange or OperationType.ModpackInstall)
        {
            return ServerErrors.Suspended;
        }

        if (operation.Type is OperationType.ServerUpdate or OperationType.BackupCreate or OperationType.BackupRestore
                or OperationType.AddonInstall or OperationType.AddonRemove or OperationType.FilesCompress or OperationType.FilesExtract
            && InstallState != InstallState.Installed)
        {
            return ServerErrors.NotInstalled;
        }

        // Provisioning rewrites the server's folder, account and spec: like the others, never under a running game.
        if (operation.Type is OperationType.ServerProvision or OperationType.ServerInstall or OperationType.ServerUpdate or OperationType.BackupRestore
                or OperationType.AddonInstall or OperationType.AddonRemove
            && RuntimeState is not (ServerRuntimeState.Offline or ServerRuntimeState.Crashed))
        {
            return ServerErrors.MustBeStopped;
        }

        return Result.Success();
    }

    /// <summary>Takes the server for <paramref name="operation"/>; only one operation runs on a server at a time.</summary>
    public Result BeginOperation(Operation operation, DateTimeOffset now)
    {
        var check = CheckOperation(operation);
        if (!check.IsSuccess)
        {
            return check;
        }

        ActiveOperationId = operation.Id;
        ActiveOperationType = operation.Type;
        if (operation.Type is OperationType.ServerProvision or OperationType.ServerInstall)
        {
            InstallState = InstallState.Installing;
        }

        UpdatedAt = now;
        return Result.Success();
    }

    /// <summary>Releases the server from <paramref name="operation"/> and applies its outcome.</summary>
    public void OperationCompleted(Operation operation, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (ActiveOperationId != operation.Id)
        {
            return;
        }

        ActiveOperationId = null;
        ActiveOperationType = null;
        var succeeded = operation.Status == OperationStatus.Succeeded;
        switch (operation.Type)
        {
            case OperationType.ServerInstall when operation.Status == OperationStatus.Cancelled:
                // Stopped on purpose: nothing failed, the game is just not (completely) installed.
                InstallState = InstallState.NotInstalled;
                break;
            case OperationType.ServerProvision when !succeeded:
            case OperationType.ServerInstall when !succeeded:
                InstallState = InstallState.Failed;
                break;
            case OperationType.ServerInstall:
                InstallState = InstallState.Installed;
                break;
        }

        UpdatedAt = now;
    }

    /// <summary>
    /// An install that will not run after all (the one that follows provisioning could not begin, or was lost with a
    /// restart of the panel): the server says it failed rather than installing for ever. False when it is not
    /// installing, or an install or provisioning is still running.
    /// </summary>
    public bool InstallAbandoned(DateTimeOffset now)
    {
        if (InstallState != InstallState.Installing || ActiveOperationType is OperationType.ServerProvision or OperationType.ServerInstall)
        {
            return false;
        }

        InstallState = InstallState.Failed;
        UpdatedAt = now;
        return true;
    }

    public Result RequestStart(DateTimeOffset now)
    {
        if (IsSuspended)
        {
            return ServerErrors.Suspended;
        }

        if (InstallState != InstallState.Installed)
        {
            return ServerErrors.NotInstalled;
        }

        // A backup and the file manager's zips work on the files while the game runs (doc 05); every other operation keeps
        // the server stopped.
        if (ActiveOperationId is not null && !(ActiveOperationType is { } type && Operation.RunsBesideTheGame(type)))
        {
            return ServerErrors.Busy;
        }

        DesiredState = DesiredState.Running;
        UpdatedAt = now;
        return Result.Success();
    }

    public Result RequestRestart(DateTimeOffset now) => RequestStart(now);

    /// <summary>
    /// A start its node already took: the game is wanted running whatever the server looks like now. Unlike
    /// <see cref="RequestStart"/> it checks nothing, for when the check has been made and the row changed since.
    /// </summary>
    public void WantsRunning(DateTimeOffset now)
    {
        DesiredState = DesiredState.Running;
        UpdatedAt = now;
    }

    /// <summary>
    /// Moves the server to a newer version of its game's template (docs/architecture/02, "Template upgrades"), while
    /// it is stopped and nothing else runs on it. Values of variables the new version no longer has are dropped; the
    /// caller checks the rest against the new manifest and installs the server again with it.
    /// </summary>
    /// <param name="rehearsal">
    /// The move checked before the server is stopped for it (1.0.10's template updates, on a copy nothing saves): whether
    /// the game runs is not looked at.
    /// </param>
    public Result ChangeTemplate(GameTemplate current, GameTemplate next, IReadOnlyCollection<string> variables, DateTimeOffset now,
        bool rehearsal = false)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(variables);
        if (current.Id != TemplateId || next.Key != current.Key || GameTemplate.CompareVersions(next.Version, current.Version) <= 0)
        {
            return ServerErrors.TemplateNotNewer;
        }

        if (ActiveOperationId is not null)
        {
            return ServerErrors.Busy;
        }

        if (!rehearsal && RuntimeState is not (ServerRuntimeState.Offline or ServerRuntimeState.Crashed))
        {
            return ServerErrors.MustBeStopped;
        }

        _variables.RemoveAll(v => !variables.Contains(v.Key));
        TemplateId = next.Id;
        UpdatedAt = now;
        return Result.Success();
    }

    /// <summary>
    /// Makes the stopped server another game's, or its own again from nothing (Pulsar 1.0.16): its template becomes
    /// <paramref name="next"/>, and what belonged to the old game goes: its values (the new game's are set next), extra arguments,
    /// game version, Steam branch, chosen RCON password (another game's only) and game database (which stays among the
    /// server's databases). Its name, access, limits, backups and Steam account stay. Its files go with the provisioning
    /// that follows.
    /// </summary>
    public Result ChangeGame(GameTemplate current, GameTemplate next, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(next);
        if (current.Id != TemplateId)
        {
            return ServerErrors.TemplateNotFound;
        }

        if (ActiveOperationId is not null)
        {
            return ServerErrors.Busy;
        }

        if (RuntimeState is not (ServerRuntimeState.Offline or ServerRuntimeState.Crashed))
        {
            return ServerErrors.MustBeStopped;
        }

        _variables.Clear();
        ExtraArguments = [];
        GameVersion = null;
        SteamBranch = null;
        // A chosen RCON password was the old game's (the new one may have no RCON, or keep it elsewhere); a reinstall of
        // the same game keeps it.
        if (next.Id != TemplateId)
        {
            RconPasswordProtected = null;
        }

        // The game starts from nothing on its own files: the database it used (1.0.37) stays among the server's.
        GameDatabaseId = null;
        TemplateId = next.Id;
        UpdatedAt = now;
        return Result.Success();
    }

    /// <summary>
    /// Moves the stopped, installed server to <paramref name="node"/> (a transfer, Pulsar 1.0.16): it is that node's from
    /// now on, provisioned and installed there next, its files copied from its old node; that node's agent counts its
    /// states afresh. <see cref="MoveBack"/> undoes it.
    /// </summary>
    public Result MoveTo(NodeId node, DateTimeOffset now)
    {
        if (node == NodeId)
        {
            return ServerErrors.SameNode;
        }

        if (ActiveOperationId is not null)
        {
            return ServerErrors.Busy;
        }

        if (RuntimeState is not (ServerRuntimeState.Offline or ServerRuntimeState.Crashed))
        {
            return ServerErrors.MustBeStopped;
        }

        if (InstallState != InstallState.Installed)
        {
            return ServerErrors.NotInstalled;
        }

        NodeId = node;
        DesiredState = DesiredState.Stopped;
        StateSequence = 0;
        StateObservedAt = null;
        UpdatedAt = now;
        return Result.Success();
    }

    /// <summary>A transfer that failed: the server is <paramref name="node"/>'s again, installed and stopped as it was there.</summary>
    public void MoveBack(NodeId node, DateTimeOffset now)
    {
        NodeId = node;
        InstallState = InstallState.Installed;
        RuntimeState = ServerRuntimeState.Offline;
        DesiredState = DesiredState.Stopped;
        StateSequence = 0;
        StateObservedAt = null;
        UpdatedAt = now;
    }

    /// <summary>Sets a plain variable value (null removes it, so the manifest default applies).</summary>
    public void SetVariable(string key, string? value, UserId? by, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var existing = _variables.FirstOrDefault(v => v.Key == key);
        if (value is null)
        {
            if (existing is not null)
            {
                _variables.Remove(existing);
            }
        }
        else if (existing is null)
        {
            _variables.Add(ServerVariable.Plain(Id, key, value, by, now));
        }
        else
        {
            existing.SetPlain(value, by, now);
        }

        UpdatedAt = now;
    }

    /// <summary>Sets a secret variable's encrypted value (null removes it).</summary>
    public void SetSecretVariable(string key, byte[]? protectedValue, UserId? by, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var existing = _variables.FirstOrDefault(v => v.Key == key);
        if (protectedValue is null)
        {
            if (existing is not null)
            {
                _variables.Remove(existing);
            }
        }
        else if (existing is null)
        {
            _variables.Add(ServerVariable.Secret(Id, key, protectedValue, by, now));
        }
        else
        {
            existing.SetSecret(protectedValue, by, now);
        }

        UpdatedAt = now;
    }

    /// <summary>The start options users can change (docs/architecture/05, "Startup").</summary>
    public Result SetStartup(IReadOnlyList<string> extraArguments, bool autoStart, bool restartOnCrash, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(extraArguments);
        if (extraArguments.Count > MaxExtraArguments
            || extraArguments.Any(a => a is null || a.Length is 0 or > MaxExtraArgumentLength || a.Any(char.IsControl)))
        {
            return ServerErrors.ExtraArgumentsInvalid;
        }

        ExtraArguments = [.. extraArguments];
        AutoStart = autoStart;
        RestartOnCrash = restartOnCrash;
        UpdatedAt = now;
        return Result.Success();
    }

    /// <summary>What another system calls it from now on; null: nothing. Uniqueness is the database's.</summary>
    public Result SetExternalId(string? externalId, DateTimeOffset now)
    {
        if (externalId is not null && !ExternalIds.IsValid(externalId))
        {
            return ExternalIds.Invalid;
        }

        ExternalId = externalId;
        UpdatedAt = now;
        return Result.Success();
    }

    /// <summary>
    /// The RCON password chosen for it (encrypted by the caller), or none (null: its agent makes one). Only while it is
    /// stopped and nothing runs on it: a running game keeps the password it started with.
    /// </summary>
    public Result SetRconPassword(byte[]? passwordProtected, DateTimeOffset now)
    {
        if (ActiveOperationId is not null)
        {
            return ServerErrors.Busy;
        }

        if (RuntimeState is not (ServerRuntimeState.Offline or ServerRuntimeState.Crashed))
        {
            return ServerErrors.MustBeStopped;
        }

        RconPasswordProtected = passwordProtected;
        UpdatedAt = now;
        return Result.Success();
    }

    /// <summary>The user who owns it from now on (made within their quota); null: nobody.</summary>
    public void OwnedBy(UserId? owner, DateTimeOffset now)
    {
        OwnerId = owner;
        UpdatedAt = now;
    }

    /// <summary>
    /// Suspends the server (or changes why, when it is already): it is wanted stopped, and the caller stops it. The reason
    /// is trimmed; an empty one is none.
    /// </summary>
    public Result Suspend(string? reason, DateTimeOffset now)
    {
        var trimmed = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if (trimmed is { Length: > MaxSuspensionReasonLength } || (trimmed is not null && !DisplayNames.IsDisplayable(trimmed)))
        {
            return ServerErrors.SuspensionReasonInvalid;
        }

        SuspendedAt ??= now;
        SuspensionReason = trimmed;
        DesiredState = DesiredState.Stopped;
        UpdatedAt = now;
        return Result.Success();
    }

    /// <summary>Ends a suspension; false when it was not suspended. The server stays stopped until someone starts it.</summary>
    public bool Unsuspend(DateTimeOffset now)
    {
        if (!IsSuspended)
        {
            return false;
        }

        SuspendedAt = null;
        SuspensionReason = null;
        UpdatedAt = now;
        return true;
    }

    /// <summary>How many backups retention keeps (locked ones are kept besides); null keeps them all.</summary>
    public Result SetBackupLimit(int? limit, DateTimeOffset now)
    {
        if (limit is < 1 or > MaxBackupLimit)
        {
            return ServerErrors.BackupLimitInvalid;
        }

        BackupLimit = limit;
        UpdatedAt = now;
        return Result.Success();
    }

    /// <summary>Caps on the server's CPU and memory (docs/architecture/06, "Resource limits"); null removes a cap.</summary>
    public Result SetLimits(int? cpuPercent, int? memoryMb, DateTimeOffset now)
    {
        if (cpuPercent is < 1 or > 100 || memoryMb is < MinMemoryLimitMb or > MaxMemoryLimitMb)
        {
            return ServerErrors.LimitsInvalid;
        }

        CpuLimitPercent = cpuPercent;
        MemoryLimitMb = memoryMb;
        UpdatedAt = now;
        return Result.Success();
    }

    /// <summary>The Steam account SteamCMD signs in with from the next install or update; null: anonymous.</summary>
    public void SetSteamAccount(SteamAccountId? account, DateTimeOffset now)
    {
        SteamAccountId = account;
        UpdatedAt = now;
    }

    /// <summary>The Steam branch the game follows from its next install or update (Pulsar 1.0.14).</summary>
    public Result SetSteamBranch(string branch, DateTimeOffset now)
    {
        if (!GameBranch.IsName(branch))
        {
            return ServerErrors.SteamBranchUnknown;
        }

        SteamBranch = branch;
        UpdatedAt = now;
        return Result.Success();
    }

    /// <summary>Puts back the branch a change that did not end well replaced (null: the template's own).</summary>
    public void RestoreSteamBranch(string? branch, DateTimeOffset now)
    {
        SteamBranch = branch is null || GameBranch.IsName(branch) ? branch : null;
        UpdatedAt = now;
    }

    /// <summary>The database its game uses from its next start; null: the game's own files.</summary>
    public void SetGameDatabase(ServerDatabaseId? database, DateTimeOffset now)
    {
        GameDatabaseId = database;
        UpdatedAt = now;
    }

    /// <summary>How many databases the server may have; lowering it keeps the ones it has.</summary>
    public Result SetDatabaseLimit(int limit, DateTimeOffset now)
    {
        if (limit is < 0 or > MaxDatabaseLimit)
        {
            return ServerErrors.DatabaseLimitInvalid;
        }

        DatabaseLimit = limit;
        UpdatedAt = now;
        return Result.Success();
    }

    /// <summary>Where new backups are copied (null: nowhere); backups already made keep their copies where they are.</summary>
    public void SetBackupStorage(BackupStorageId? storage, DateTimeOffset now)
    {
        BackupStorageId = storage;
        UpdatedAt = now;
    }

    /// <summary>Stop and kill are always allowed: they only ever make things safer.</summary>
    public void RequestStop(DateTimeOffset now)
    {
        DesiredState = DesiredState.Stopped;
        UpdatedAt = now;
    }

    /// <summary>The game asked to stop, or it cannot be kept running: the desired state follows the agent's report.</summary>
    public static bool StopsIntent(ServerStateReason reason) =>
        reason is ServerStateReason.ExitedByItself or ServerStateReason.CrashLoop or ServerStateReason.StartFailed;

    /// <summary>
    /// What the agent reports. Changes older than the last one taken are ignored; a <paramref name="snapshot"/> (the
    /// agent's Hello) is always taken and resets the sequence, since a restarted agent counts from zero again.
    /// </summary>
    public bool Observe(ServerRuntimeState state, ServerStateReason reason, int? exitCode, long sequence, DateTimeOffset at, bool snapshot)
    {
        if (!snapshot && sequence <= StateSequence)
        {
            return false;
        }

        if (state == ServerRuntimeState.Starting && RuntimeState != ServerRuntimeState.Starting)
        {
            LastStartedAt = at;
        }

        if (state is ServerRuntimeState.Offline or ServerRuntimeState.Crashed && RuntimeState is not (ServerRuntimeState.Offline or ServerRuntimeState.Crashed))
        {
            LastStoppedAt = at;
        }

        if (state is ServerRuntimeState.Offline or ServerRuntimeState.Crashed)
        {
            LastExitCode = exitCode ?? LastExitCode;
        }

        if (StopsIntent(reason))
        {
            DesiredState = DesiredState.Stopped;
        }

        if (!snapshot && (state == ServerRuntimeState.Crashed || reason is ServerStateReason.Crashed or ServerStateReason.CrashLoop or ServerStateReason.MemoryLimit))
        {
            DownAfterCrash = true;
        }
        else if (state is ServerRuntimeState.Running or ServerRuntimeState.Offline)
        {
            DownAfterCrash = false;
        }

        RuntimeState = state;
        LastStateReason = reason;
        StateSequence = sequence;
        StateObservedAt = at;
        UpdatedAt = at;
        return true;
    }
}
