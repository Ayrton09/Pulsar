using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Pulsar.Agent.Core.Servers;

namespace Pulsar.Agent.Core.Tests;

/// <summary>An archive entry is read no further than its header says (the installers' size limits count on it).</summary>
public sealed class BoundedEntryStreamTests
{
    [Fact]
    public async Task AnEntryAsLongAsItsHeaderSaysIsReadWhole()
    {
        using var archive = new ZipArchive(new MemoryStream(Zip("hello world")), ZipArchiveMode.Read);
        await using var content = BoundedEntryStream.Open(archive.Entries.Single());
        using var reader = new StreamReader(content);

        Assert.Equal("hello world", await reader.ReadToEndAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// Never more than the header says: this stream refuses the rest, and since .NET 10.0.16 the runtime itself stops a
    /// stored entry at its declared size (it ends there, without an error). Either way, nothing past 2 bytes is read.
    /// </summary>
    [Theory]
    [InlineData(CompressionLevel.NoCompression)]
    [InlineData(CompressionLevel.Optimal)]
    public async Task AnEntryLongerThanItsHeaderSaysIsNeverReadPastIt(CompressionLevel level)
    {
        var zip = Zip("hello world, and some more of it", level);
        // The central directory says 2 bytes; the entry holds more.
        var central = zip.AsSpan().LastIndexOf("PK\u0001\u0002"u8);
        BinaryPrimitives.WriteUInt32LittleEndian(zip.AsSpan(central + 24), 2);
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        await using var content = BoundedEntryStream.Open(archive.Entries.Single());
        using var copy = new MemoryStream();

        try
        {
            await content.CopyToAsync(copy, TestContext.Current.CancellationToken);
        }
        catch (InvalidDataException)
        {
            // Refused.
        }

        Assert.True(copy.Length <= 2, $"{copy.Length} bytes were read.");
    }

    private static byte[] Zip(string text, CompressionLevel level = CompressionLevel.NoCompression)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = zip.CreateEntry("a.txt", level).Open();
            entry.Write(Encoding.UTF8.GetBytes(text));
        }

        return buffer.ToArray();
    }
}
