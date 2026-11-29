using Pulsar.Agent.Core.Files;
using Pulsar.Agent.Core.Processes;
using Pulsar.Contracts;

namespace Pulsar.Agent.Core.Tests;

/// <summary>A file manager that runs what the test says before passing a read or a delete on (a failure, a server that starts).</summary>
internal sealed class HookedServerFileManager(IServerFileManager inner) : IServerFileManager
{
    /// <summary>Called with the path of each file opened for reading.</summary>
    public Action<string>? OnRead { get; set; }

    /// <summary>Called with the path of each entry about to be deleted; throwing keeps it.</summary>
    public Action<string>? OnDelete { get; set; }

    public FileNaming Naming => inner.Naming;

    public FileListResult List(ProvisionedServer server, string path) => inner.List(server, path);

    public FileListResult ListPage(ProvisionedServer server, string path, string? after) => inner.ListPage(server, path, after);

    public FileEntryResult Stat(ProvisionedServer server, string path) => inner.Stat(server, path);

    public FileEntryResult SetModified(ProvisionedServer server, string path, DateTimeOffset modifiedAt) => inner.SetModified(server, path, modifiedAt);

    public void CreateDirectory(ProvisionedServer server, string path) => inner.CreateDirectory(server, path);

    public void EnsureDirectory(ProvisionedServer server, string path) => inner.EnsureDirectory(server, path);

    /// <summary>Changes what a walk lists (an entry that differs from another only by case, as a case-sensitive folder can hold).</summary>
    public Func<IReadOnlyList<TreeEntry>, IReadOnlyList<TreeEntry>>? OnWalk { get; set; }

    public TreeWalk Walk(ProvisionedServer server)
    {
        var walk = inner.Walk(server);
        if (OnWalk is not { } change)
        {
            return walk;
        }

        var changed = new TreeWalk();
        foreach (var entry in change(walk))
        {
            changed.Add(entry);
        }

        foreach (var path in walk.RefusedSample)
        {
            changed.Refuse(path);
        }

        return changed;
    }

    public void Move(ProvisionedServer server, string path, string destination, bool replace = false) => inner.Move(server, path, destination, replace);

    public void Delete(ProvisionedServer server, string path)
    {
        OnDelete?.Invoke(path);
        inner.Delete(server, path);
    }

    /// <summary>Replaces the content of each file opened for reading (one that changes while it is read).</summary>
    public Func<string, Stream, Stream>? OnOpened { get; set; }

    public OpenedFile OpenRead(ProvisionedServer server, string path, long maxSize)
    {
        OnRead?.Invoke(path);
        var opened = inner.OpenRead(server, path, maxSize);
        return OnOpened is { } replace ? new OpenedFile(replace(path, opened.Content), opened.Info) : opened;
    }

    /// <summary>Called with the path of each file about to be created; throwing keeps it from being written.</summary>
    public Action<string>? OnCreate { get; set; }

    public PendingFile Create(ProvisionedServer server, string path, long size, bool overwrite, string? expectedVersion, bool sizeIsLimit = false)
    {
        OnCreate?.Invoke(path);
        return inner.Create(server, path, size, overwrite, expectedVersion, sizeIsLimit);
    }

    public PendingFile Append(ProvisionedServer server, string path, string? expectedVersion) => inner.Append(server, path, expectedVersion);
}
