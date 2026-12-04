using Pulsar.Agent.Core.Files;
using Pulsar.Contracts;

namespace Pulsar.Agent.Core.Tests;

/// <summary>
/// What a file error tells a panel user or an SFTP client (audit of 1.1.4): what went wrong with the path they gave,
/// never where the node keeps its servers.
/// </summary>
public sealed class FileErrorMessageTests
{
    [Theory]
    [InlineData(@"The filename, directory name, or volume label syntax is incorrect. : 'C:\PulsarServers\ab12cd34\world\x'", "The filename, directory name, or volume label syntax is incorrect.")]
    [InlineData("Invalid argument : '/var/lib/pulsar/servers/ab12cd34/world/x'", "Invalid argument")]
    [InlineData("The device is not ready.", "The device is not ready.")]
    public void TheSystemsOwnWordsStayWithoutTheNodesPath(string message, string expected) =>
        Assert.Equal(expected, ServerFileRules.WithoutNodePaths(message, unchecked((int)0x8007007B)));

    [Theory]
    [InlineData(@"Could not find a part of the path 'C:\PulsarServers\ab12cd34\world'.")]
    [InlineData(@"The process cannot access the file \\?\C:\PulsarServers\ab12cd34\x because it is being used.")]
    [InlineData("Read-only file system: /var/lib/pulsar/servers/ab12cd34/world")]
    [InlineData("")]
    public void AMessageThatNamesAPathAnywayIsReplacedByItsErrorCode(string message)
    {
        var text = ServerFileRules.WithoutNodePaths(message, unchecked((int)0x8007007B));

        Assert.Equal("the system refused it (error 0x8007007B).", text);
    }

    [Fact]
    public void AnErrorOfTheFileApisNamesOnlyThePathTheUserGave()
    {
        var error = ServerFileRules.Translate("world/x", new IOException(@"Something odd. : 'C:\PulsarServers\ab12cd34\world\x'", unchecked((int)0x8007054F)))!;

        Assert.Equal(FileErrors.Failed, error.Code);
        Assert.Equal("'world/x': Something odd.", error.Message);
    }
}
