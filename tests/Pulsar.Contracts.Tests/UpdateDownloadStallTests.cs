using System.Net;

namespace Pulsar.Contracts.Tests;

/// <summary>
/// A download that starts and then goes silent (audit of 1.1.4): the client's timeout ends with the headers, so the
/// panel's daily check hung until the panel restarted, and a node's update for an hour.
/// </summary>
public sealed class UpdateDownloadStallTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ASmallAnswerThatNeverEndsIsAnErrorNotAWait()
    {
        using var client = new HttpClient(new SilentAfterHeaders(firstBytes: 10));
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var error = await Assert.ThrowsAsync<UpdateDownloadException>(() =>
            UpdateDownloads.GetBytesAsync(client, UpdateRelease.LatestManifest, 4096, Ct, TimeSpan.FromMilliseconds(300)));

        Assert.Contains("did not arrive in time", error.Message, StringComparison.Ordinal);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task AFileThatStopsArrivingIsAnErrorAndLeavesNothing()
    {
        using var client = new HttpClient(new SilentAfterHeaders(firstBytes: 1000));
        var path = Path.Combine(Path.GetTempPath(), "pulsar-stall-" + Guid.NewGuid().ToString("N"));

        var error = await Assert.ThrowsAsync<UpdateDownloadException>(() => UpdateDownloads.DownloadAsync(client, UpdateRelease.LatestManifest,
            new UpdateFile("pulsar-1.0.0-windows-x64.zip", 5000, new string('0', 64)), path, Ct, TimeSpan.FromMilliseconds(300)));

        Assert.Contains("stopped arriving", error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task TheCallersOwnCancellationStaysOne()
    {
        using var client = new HttpClient(new SilentAfterHeaders(firstBytes: 10));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        stop.CancelAfter(200);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            UpdateDownloads.GetBytesAsync(client, UpdateRelease.LatestManifest, 4096, stop.Token, TimeSpan.FromSeconds(30)));
    }

    /// <summary>Answers at once with its headers and a few bytes, then never sends another.</summary>
    private sealed class SilentAfterHeaders(int firstBytes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new Silent(firstBytes)) });
    }

    private sealed class Silent(int firstBytes) : Stream
    {
        private int _left = firstBytes;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_left > 0)
            {
                var count = Math.Min(_left, buffer.Length);
                buffer.Span[..count].Clear();
                _left -= count;
                return count;
            }

            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
