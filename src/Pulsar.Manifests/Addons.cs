using System.Text.Json.Serialization;

namespace Pulsar.Manifests;

/// <summary>
/// A mod or mod framework the game supports (docs/architecture/04, "Addons"): where it comes from, where it goes in the
/// server and how it fits with the others. Installed and removed by the agent on request, never at the game's install.
/// </summary>
/// <param name="Key">Unique in the manifest: <c>^[a-z0-9][a-z0-9-]{1,31}$</c>.</param>
/// <param name="License">The addon's licence as its authors state it ("GPL-3.0", "zlib"), shown before installing.</param>
/// <param name="Url">The addon's home page (https), shown with it.</param>
/// <param name="Target">The folder of the server its archive is unpacked into ("" for the server's own folder).</param>
/// <param name="Requires">Addons that must be installed first.</param>
/// <param name="Conflicts">Addons that cannot be installed with it.</param>
/// <param name="ReinstallAfterUpdate">The game's updates overwrite it (Oxide replaces Rust's files): its latest release is installed again after every update.</param>
/// <param name="LineEdits">Lines the addon needs in the game's files, kept there before every start while it is installed.</param>
/// <param name="Linux">What the game needs on a Linux node to load the addon while it is installed (BepInEx's doorstop).</param>
/// <param name="SteamBranch">
/// The game's Steam branch the addon runs on (Pulsar 1.1.0: ReHLDS on HLDS' <c>steam_legacy</c>): it is installed only on a
/// server of that branch, which then keeps it while the addon is installed.
/// </param>
/// <param name="Platforms">
/// The platforms it is offered on; null: all the game's (Pulsar 1.1.0: V Rising's BepInEx on Windows, as its Linux
/// server runs with Wine, which takes no addons).
/// </param>
/// <param name="Keep">
/// Files of the archive (relative to <see cref="Target"/>) written only while they are missing and never removed (Pulsar
/// 1.1.0): the settings the admin edits, which a new release must not put back (SourceMod's <c>admins_simple.ini</c>).
/// </param>
public sealed record AddonDefinition(
    string Key,
    string Name,
    string License,
    string Url,
    AddonSource Source,
    string? Description = null,
    string Target = "",
    IReadOnlyList<string>? Requires = null,
    IReadOnlyList<string>? Conflicts = null,
    bool ReinstallAfterUpdate = false,
    IReadOnlyList<LineEdit>? LineEdits = null,
    AddonLinuxRun? Linux = null,
    IReadOnlyList<string>? Keep = null,
    string? SteamBranch = null,
    IReadOnlyList<string>? Platforms = null)
{
    /// <summary>Whether it is offered on <paramref name="platform"/>.</summary>
    public bool RunsOn(string platform) => Platforms is null || Platforms.Contains(platform);

    /// <summary>At most this many <see cref="Keep"/> files.</summary>
    public const int MaxKeep = 32;

    public IReadOnlyList<string> RequiresList => Requires ?? [];

    public IReadOnlyList<string> KeepList => Keep ?? [];

    public IReadOnlyList<string> ConflictsList => Conflicts ?? [];

    public IReadOnlyList<LineEdit> LineEditList => LineEdits ?? [];
}

/// <summary>
/// How a Linux game loads an installed addon, as the addon's own start script would set it up: libraries of the
/// server's folder put in <c>LD_PRELOAD</c> (BepInEx's <c>doorstop_libs/libdoorstop_x64.so</c>), and variables for them
/// (<c>DOORSTOP_ENABLED</c>, <c>DOORSTOP_TARGET_ASSEMBLY</c>). Only the agent sets <c>LD_PRELOAD</c>, from these paths.
/// </summary>
/// <param name="Preload">Libraries of the server's folder (relative paths), loaded into the game before its own.</param>
/// <param name="Environment">Plain values (no placeholders), set after the runtime's own variables.</param>
public sealed record AddonLinuxRun(IReadOnlyList<string>? Preload = null, IReadOnlyDictionary<string, string>? Environment = null)
{
    public IReadOnlyList<string> PreloadList => Preload ?? [];
}

/// <summary>Where an addon's archive comes from: a closed set, like install steps.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type", UnknownDerivedTypeHandling = JsonUnknownDerivedTypeHandling.FailSerialization)]
[JsonDerivedType(typeof(GitHubReleaseSource), "githubRelease")]
[JsonDerivedType(typeof(ThunderstoreSource), "thunderstore")]
public abstract record AddonSource;

/// <summary>
/// A zip asset of a GitHub release, checked against the SHA-256 GitHub publishes for it (an asset without one is
/// refused). The latest release, or the one with <see cref="Tag"/>; <see cref="Prerelease"/> takes the newest release
/// even when it is marked as a pre-release (Metamod:Source publishes its builds so).
/// </summary>
/// <param name="Repo"><c>owner/name</c>.</param>
/// <param name="Asset">A regular expression the asset's file name must match (one asset of the release).</param>
/// <param name="LinuxAsset">
/// The asset a Linux node takes instead (Metamod:Source's <c>-linux.tar.gz</c>): an addon of a manifest that runs on
/// Linux must name one, since the Windows asset's programs do not run there.
/// </param>
/// <param name="Within">
/// The archive's folder whose content is unpacked into the target, as its root (Pulsar 1.1.0: ReHLDS' <c>bin/win32</c>);
/// all of it when null.
/// </param>
/// <param name="LinuxWithin">The folder a Linux node unpacks instead (ReHLDS' <c>bin/linux32</c>); <see cref="Within"/> when null.</param>
/// <param name="Sha256">
/// The asset's SHA-256 (64 hexadecimal digits), for a fixed <see cref="Tag"/> whose asset GitHub publishes none for
/// (Pulsar 1.1.0: Metamod-R's releases came before GitHub did); when GitHub publishes one too, both must agree.
/// </param>
public sealed record GitHubReleaseSource(string Repo, string Asset, string? Tag = null, bool Prerelease = false, string? LinuxAsset = null,
    string? Within = null, string? LinuxWithin = null, string? Sha256 = null) : AddonSource
{
    /// <summary>The source as a node of <paramref name="platform"/> downloads it: its own asset and folder in place of Windows' ones.</summary>
    public GitHubReleaseSource For(string platform) => platform == ManifestValidator.LinuxX64
        ? this with { Asset = LinuxAsset ?? Asset, LinuxAsset = null, Within = LinuxWithin ?? Within, LinuxWithin = null }
        : this;
}

/// <summary>
/// Keeps <see cref="Line"/> right after the first line of <see cref="Path"/> that starts with <see cref="After"/> (both
/// compared without leading and trailing spaces, runs of spaces and tabs as one). Metamod's line in CS2's
/// <c>gameinfo.gi</c>, which the game's updates overwrite.
/// </summary>
/// <summary>
/// A Thunderstore package's newest version (Pulsar 1.0.14): a mod loader such as BepInEx's pack for Valheim, whose zip
/// holds it in a folder of its own beside Thunderstore's files about it. Thunderstore publishes no checksum: the agent
/// takes it over HTTPS from Thunderstore's own hosts only (docs/architecture/08, T52).
/// </summary>
/// <param name="Package">Its namespace and name: <c>denikson-BepInExPack_Valheim</c>.</param>
/// <param name="Folder">The zip's folder whose content is unpacked into the target (<c>BepInExPack_Valheim</c>); empty for the whole zip.</param>
public sealed record ThunderstoreSource(string Package, string Folder = "") : AddonSource;

/// <param name="After">The line it goes after (the first one starting with it); null with <see cref="Replace"/>, or to add it at the end.</param>
/// <param name="Replace">
/// A line the addon's replaces, put back when the addon is removed (Pulsar 1.1.0: Metamod-R's <c>gamedll</c> line in
/// <c>liblist.gam</c>). Without it and <see cref="After"/>, the line goes at the end of the file, which is made when missing
/// (a Metamod plugin's line in <c>addons/metamod/plugins.ini</c>).
/// </param>
public sealed record LineEdit(string Path, string Line, string? After = null, string? Replace = null)
{
    /// <summary>The line goes at the end of the file, which may be missing.</summary>
    public bool Appends => After is null && Replace is null;
}
