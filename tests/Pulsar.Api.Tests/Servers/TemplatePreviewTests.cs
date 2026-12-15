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
    [InlineData("2.0.0-beta.1", new[] { "1.5.0" }, "1.5.0", true)] // a prerelease is newer than 1.5.0
    [InlineData("2.0.0-beta.1", new[] { "2.0.0", "1.5.0" }, "2.0.0", false)] // but older than its release
    [InlineData("2.0.0", new[] { "2.0.0-beta.2", "2.0.0-beta.10" }, "2.0.0-beta.10", true)] // prerelease order is SemVer's
    [InlineData("2.1.0", new[] { "2.0.0", "1.5.0" }, "2.0.0", true)] // higher
    public void ThePreviewComparesWithTheVersionNewServersGet(string previewed, string[] existing, string offered, bool becomesOffered)
    {
        var (current, replaces) = TemplateCatalog.OfferedVersion([.. existing.Select(version => Template(version))], previewed);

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

    private const string Windows = "windows-x64";
    private const string Linux = "linux-x64";

    /// <summary>
    /// Which version new servers get depends on the node's platform: with 2.0.0 for Windows and 1.5.0 for Linux installed, an import
    /// for Linux alone is compared with 1.5.0, and it never claims to replace the version Windows nodes keep.
    /// </summary>
    [Fact]
    public void ALinuxOnlyImportIsComparedWithTheVersionLinuxNodesGet()
    {
        var installed = new[] { Template("2.0.0", Windows), Template("1.5.0", Linux) };

        var (platforms, reference, everywhere) = TemplateCatalog.PreviewOffers(installed, [Linux], "1.6.0");

        Assert.Equal([new TemplatePlatformOffer(Linux, "1.5.0", true)], platforms);
        Assert.Equal("1.5.0", reference!.Version);
        Assert.True(everywhere);
    }

    [Fact]
    public void AnImportForBothPlatformsSaysWhatChangesOnEachAndIsNotUniversal()
    {
        var installed = new[] { Template("2.0.0", Windows), Template("1.5.0", Linux) };

        var (platforms, reference, everywhere) = TemplateCatalog.PreviewOffers(installed, [Windows, Linux], "1.6.0");

        Assert.Equal([new TemplatePlatformOffer(Windows, "2.0.0", false), new TemplatePlatformOffer(Linux, "1.5.0", true)], platforms);
        Assert.False(everywhere); // Windows nodes keep 2.0.0
        Assert.Equal("1.5.0", reference!.Version); // the version it replaces, where it replaces one
    }

    [Fact]
    public void AnImportThatReplacesNothingIsComparedWithTheHighestVersionKept()
    {
        var installed = new[] { Template("2.0.0", Windows), Template("1.5.0", Linux), Template("2.1.0", Windows, Linux) };

        var (platforms, reference, everywhere) = TemplateCatalog.PreviewOffers(installed, [Windows, Linux], "1.6.0");

        Assert.Equal([new TemplatePlatformOffer(Windows, "2.1.0", false), new TemplatePlatformOffer(Linux, "2.1.0", false)], platforms);
        Assert.Equal("2.1.0", reference!.Version);
        Assert.False(everywhere);
    }

    [Fact]
    public void AGameWithNoVersionForAPlatformYetOffersTheImportThere()
    {
        var installed = new[] { Template("2.0.0", Windows) };

        var (platforms, reference, everywhere) = TemplateCatalog.PreviewOffers(installed, [Windows, Linux], "1.6.0");

        Assert.Equal([new TemplatePlatformOffer(Windows, "2.0.0", false), new TemplatePlatformOffer(Linux, null, true)], platforms);
        Assert.Null(reference); // it replaces no version, and Windows keeps 2.0.0, which it is not compared with
        Assert.False(everywhere);
    }

    /// <summary>
    /// A version already registered cannot be imported: the preview never says it becomes offered or replaces anything (not even
    /// on a platform the registered copy does not run on), and diffs against the registered copy of that same version.
    /// </summary>
    [Theory]
    [InlineData(new[] { "1.4.0" }, new[] { Linux })]
    [InlineData(new string[0], new[] { Linux })] // nothing else to compare with: no "first version" either
    [InlineData(new[] { "2.0.0" }, new[] { Windows, Linux })]
    [InlineData(new string[0], new[] { Windows, Linux })] // a duplicate draft that adds a platform: nothing is "offered first" there
    public void AVersionAlreadyRegisteredAnnouncesNothing(string[] others, string[] draftPlatforms)
    {
        var installed = new[] { Template("1.5.0", Linux) }.Concat(others.Select(version => Template(version, Windows, Linux))).ToArray();

        var (platforms, reference, everywhere) = TemplateCatalog.PreviewOffers(installed, draftPlatforms, "1.5.0");

        Assert.Empty(platforms);
        Assert.False(everywhere);
        Assert.Equal("1.5.0", reference!.Version);
        Assert.Same(installed[0], reference);
    }

    [Fact]
    public void AVersionNotRegisteredStillAnnouncesEachPlatform()
    {
        var installed = new[] { Template("1.5.0", Linux) };

        var (platforms, _, everywhere) = TemplateCatalog.PreviewOffers(installed, [Windows, Linux], "1.6.0");

        Assert.Equal([new TemplatePlatformOffer(Windows, null, true), new TemplatePlatformOffer(Linux, "1.5.0", true)], platforms);
        Assert.True(everywhere);
    }

    [Fact]
    public void AFirstVersionIsTheOneOfferedOnEveryPlatformItRunsOn()
    {
        var (platforms, reference, everywhere) = TemplateCatalog.PreviewOffers([], [Windows, Linux], "1.0.0");

        Assert.Equal([new TemplatePlatformOffer(Windows, null, true), new TemplatePlatformOffer(Linux, null, true)], platforms);
        Assert.Null(reference);
        Assert.True(everywhere);
    }

    private static GameTemplate Template(string version, params string[] platforms) => GameTemplate.Create("game", version, 1, "Game", null,
        TemplateSource.Imported, "{}", new byte[32], DateTimeOffset.UnixEpoch, platforms.Length == 0 ? null : platforms);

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
