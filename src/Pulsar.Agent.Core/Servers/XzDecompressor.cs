using System.Diagnostics;
using Pulsar.Agent.Core.Processes;

namespace Pulsar.Agent.Core.Servers;

/// <summary>
/// Decompresses a checked .tar.xz into a tar with the node's own xz (Linux): .NET has no xz decompressor. Factorio's server
/// and a <c>download</c> step's archive (Pulsar 1.1.9). The agent then reads the tar itself, with its archive rules.
/// </summary>
public static class XzDecompressor
{
    /// <summary>Where the node's xz may be: the system's own folders only, never one found through a search path.</summary>
    private static readonly string[] s_xzPaths = ["/usr/bin/xz", "/bin/xz"];

    /// <summary>The longest a decompression may take.</summary>
    private static readonly TimeSpan s_xzTimeout = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The node's xz (by its full path in the system's folders, with none of the agent's environment, for at most
    /// <see cref="s_xzTimeout"/>): reads the archive on its standard input, writes the tar on its standard output.
    /// </summary>
    public static async Task DecompressAsync(Stream archive, Stream tar, string code, string what, string archiveName, CancellationToken cancellationToken)
    {
        var xz = s_xzPaths.FirstOrDefault(File.Exists)
            ?? throw Failed($"{code}.no_xz", $"{what} comes as a .tar.xz, and this node has no xz to decompress it: install xz-utils.");
        var start = new ProcessStartInfo(xz)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = "/",
        };
        start.Environment.Clear();
        start.Environment["PATH"] = "/usr/bin:/bin";
        start.Environment["LC_ALL"] = "C";
        foreach (var argument in new[] { "--decompress", "--stdout", "--quiet", "--memlimit-decompress=1GiB" })
        {
            start.ArgumentList.Add(argument);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(s_xzTimeout);
        try
        {
            await RunXzAsync(start, archive, tar, code, what, archiveName, limit.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw Failed($"{code}.bad_archive", $"xz took too long to decompress {archiveName}.");
        }
    }

    private static async Task RunXzAsync(ProcessStartInfo start, Stream archive, Stream tar, string code, string what, string archiveName,
        CancellationToken cancellationToken)
    {

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException("xz did not start.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw Failed($"{code}.no_xz", $"{what} comes as a .tar.xz, and this node has no xz to decompress it: install xz-utils.", ex);
        }

        using (process)
        {
            Task? feed = null;
            try
            {
                feed = Task.Run(async () =>
                {
                    try
                    {
                        await archive.CopyToAsync(process.StandardInput.BaseStream, cancellationToken);
                    }
                    finally
                    {
                        process.StandardInput.Close();
                    }
                }, cancellationToken);
                var errors = process.StandardError.ReadToEndAsync(cancellationToken);
                await process.StandardOutput.BaseStream.CopyToAsync(tar, cancellationToken);
                IOException? fed = null;
                try
                {
                    await feed;
                }
                catch (IOException ex)
                {
                    fed = ex; // xz stopped reading: what it says, or its exit code, tells why
                }

                await process.WaitForExitAsync(cancellationToken);
                if (process.ExitCode != 0 || fed is not null)
                {
                    var message = (await errors).Trim();
                    throw Failed($"{code}.bad_archive",
                        $"xz could not decompress {archiveName}{(message.Length > 0 ? $": {message[..Math.Min(message.Length, 200)]}" : ".")}");
                }
            }
            catch
            {
                if (!process.HasExited)
                {
                    process.Kill();
                }

                if (feed is not null)
                {
                    try
                    {
                        await feed; // observed, so it never fails on a disposed process later
                    }
                    catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException or ObjectDisposedException)
                    {
                        // the decompression failed already
                    }
                }

                throw;
            }
        }
    }

    private static GameProcessException Failed(string code, string message, Exception? inner = null) => new(code, message, inner);
}

/// <summary>Writes to another stream up to a number of bytes in all; writing further throws what <c>tooLarge</c> makes.</summary>
internal sealed class BoundedWriteStream(Stream inner, long maximum, Func<Exception> tooLarge) : Stream
{
    private long _written;

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => _written;
        set => throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        Count(buffer.Length);
        inner.Write(buffer);
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Count(buffer.Length);
        await inner.WriteAsync(buffer, cancellationToken);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush() => inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    private void Count(int length)
    {
        _written += length;
        if (_written > maximum)
        {
            throw tooLarge();
        }
    }
}
