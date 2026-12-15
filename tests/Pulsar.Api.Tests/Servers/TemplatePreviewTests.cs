using Pulsar.Application.Servers;
using Pulsar.Domain.Servers;
using Pulsar.Manifests;

namespace Pulsar.Api.Tests.Servers;

/// <summary>What the import preview tells an administrator, without a database (audit of 1.2.0).</summary>
public sealed class TemplatePreviewTests
{
    /// <summary>
    /// The agent repeats the backup's save query every few seconds until the game confirms (GameSave): the preview shows it
    /// apart from the commands sent once, with its interval.
    /// </summary>
    [Fact]
    public void ThePreviewListsTheCommandTheAgentRepeatsToConfirmASave()
    {
        var bytes = File.ReadAllBytes(GamePath("minecraft-bedrock"));
        var result = ManifestParser.Parse(bytes, asWritten: true);
        Assert.True(result.IsValid, string.Join("; ", result.Errors));
        var manifest = result.Manifest!;
        var template = GameTemplate.Create(manifest.Key, manifest.Version, manifest.SchemaVersion, manifest.Name, manifest.Description,
            TemplateSource.Imported, System.Text.Encoding.UTF8.GetString(bytes), result.Sha256, DateTimeOffset.UnixEpoch, manifest.Platforms);

        var capabilities = TemplateCatalog.Details(template, manifest).Capabilities;

        Assert.Contains("save hold", capabilities.Commands!);
        Assert.Contains("save resume", capabilities.Commands!);
        Assert.DoesNotContain("save query", capabilities.Commands!);
        var repeated = Assert.Single(capabilities.RepeatedCommands!);
        Assert.Equal("save query", repeated.Command);
        Assert.Equal(2, repeated.EverySeconds);
    }

    [Fact]
    public void ATemplateWithoutASaveQueryRepeatsNothing()
    {
        var bytes = File.ReadAllBytes(GamePath("terraria"));
        var result = ManifestParser.Parse(bytes, asWritten: true);
        var manifest = result.Manifest!;
        var template = GameTemplate.Create(manifest.Key, manifest.Version, manifest.SchemaVersion, manifest.Name, manifest.Description,
            TemplateSource.Imported, System.Text.Encoding.UTF8.GetString(bytes), result.Sha256, DateTimeOffset.UnixEpoch, manifest.Platforms);

        Assert.Empty(TemplateCatalog.Details(template, manifest).Capabilities.RepeatedCommands!);
    }

    /// <summary>
    /// A new server is made from the highest version by semantic order (the picker's rule), not from the one imported last:
    /// with 2.0.0 installed, importing 1.5.0 and then previewing 1.6.0 must not say it replaces 1.5.0.
    /// </summary>
    [Theory]
    [InlineData("1.6.0", new[] { "2.0.0", "1.5.0" }, "2.0.0", false)] // out-of-order import: 1.5.0 came later but 2.0.0 stays offered
    [InlineData("1.4.0", new[] { "1.5.0" }, "1.5.0", false)] // older
    [InlineData("1.5.0", new[] { "1.5.0", "1.4.0" }, "1.4.0", true)] // already imported: compared with the others
    [InlineData("2.0.0-beta.1", new[] { "1.5.0" }, "1.5.0", true)] // a prerelease is newer than 1.5.0
    [InlineData("2.0.0-beta.1", new[] { "2.0.0", "1.5.0" }, "2.0.0", false)] // but older than its release
    [InlineData("2.0.0", new[] { "2.0.0-beta.2", "2.0.0-beta.10" }, "2.0.0-beta.10", true)] // prerelease order is SemVer's
    [InlineData("2.1.0", new[] { "2.0.0", "1.5.0" }, "2.0.0", true)] // higher
    public void ThePreviewComparesWithTheVersionNewServersGet(string previewed, string[] existing, string offered, bool becomesOffered)
    {
        var (current, replaces) = TemplateCatalog.OfferedVersion([.. existing.Select(Template)], previewed);

        Assert.Equal(offered, current!.Version);
        Assert.Equal(becomesOffered, replaces);
    }

    [Fact]
    public void ThePreviewOfAFirstVersionReplacesNothing()
    {
        var (current, replaces) = TemplateCatalog.OfferedVersion([], "1.0.0");

        Assert.Null(current);
        Assert.True(replaces);
    }

    private static GameTemplate Template(string version) => GameTemplate.Create("game", version, 1, "Game", null, TemplateSource.Imported, "{}",
        new byte[32], DateTimeOffset.UnixEpoch, null);

    private static string GamePath(string game)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Pulsar.slnx")))
        {
            directory = directory.Parent;
        }

        return Path.Combine(directory!.FullName, "games", game, "manifest.json");
    }
}
