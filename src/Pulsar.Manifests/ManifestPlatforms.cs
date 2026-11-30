using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pulsar.Manifests;

/// <summary>
/// A manifest as one node reads it (docs/architecture/04, "Platforms"): the panel sends each agent only its own
/// platform's runtime and configuration files. On Windows that also leaves out what only Linux reads (an addon's Linux
/// asset and loader, a step's Windows-first install on Linux), so an agent released before the Linux agent, whose
/// parser refuses any member it does not know, still reads the manifest of a game that also runs on Linux.
/// </summary>
public static class ManifestPlatforms
{
    /// <summary>
    /// <paramref name="manifest"/> for a node of <paramref name="platform"/>; the text itself when it is not a JSON object,
    /// does not run there (the agent refuses it, as before), or has nothing of another platform to leave out. Agents
    /// 1.0.49 to 1.0.51 compare the text they are sent with the one a server was installed with: a manifest that only ever
    /// ran here, as every one before 1.0.49, goes byte for byte as it was.
    /// </summary>
    public static string For(string manifest, string platform)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(platform);
        if (Read(manifest) is not { } root)
        {
            return manifest;
        }

        var before = root.DeepClone().AsObject();
        try
        {
            if (Strip(root, platform) is not { } stripped)
            {
                return manifest;
            }

            return OnlyFor(before, root, platform) ? manifest : stripped;
        }
        catch (InvalidOperationException)
        {
            // A member of another JSON type than a manifest's (the panel sends only manifests that parsed): left as it is.
            return manifest;
        }
    }

    /// <summary>
    /// One text for one game as a node of <paramref name="platform"/> reads it, however the manifest was written or sent:
    /// what an agent compares to tell a spec of the server's own game from another game's.
    /// </summary>
    public static string Canonical(string manifest, string platform)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(platform);
        if (Read(manifest) is not { } root)
        {
            return manifest;
        }

        try
        {
            return Strip(root, platform) ?? root.ToJsonString();
        }
        catch (InvalidOperationException)
        {
            return manifest;
        }
    }

    private static JsonObject? Read(string manifest)
    {
        try
        {
            return JsonNode.Parse(manifest) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether leaving the other platforms out changed nothing but the list of platforms: no other runtime, file or member
    /// was there, and the manifest named no platform (a Windows one, before 1.0.49) or only this one.
    /// </summary>
    private static bool OnlyFor(JsonObject before, JsonObject after, string platform)
    {
        var named = before["platforms"]?.DeepClone();
        var compared = after.DeepClone().AsObject();
        before.Remove("platforms");
        compared.Remove("platforms");
        return JsonNode.DeepEquals(before, compared)
            && (named is null ? platform == ManifestValidator.WindowsX64 : JsonNode.DeepEquals(named, new JsonArray(platform)));
    }

    private static string? Strip(JsonObject root, string platform)
    {
        if (root["runtime"] is not JsonObject runtime || !runtime.ContainsKey(platform))
        {
            return null;
        }

        foreach (var other in runtime.Select(r => r.Key).Where(key => key != platform).ToList())
        {
            runtime.Remove(other);
        }

        root["platforms"] = new JsonArray(platform);
        if (root["configFiles"] is JsonArray configFiles)
        {
            foreach (var file in configFiles.OfType<JsonObject>().ToList())
            {
                if (file["platforms"] is JsonArray platforms && !platforms.Any(p => p?.GetValue<string>() == platform))
                {
                    configFiles.Remove(file);
                }
                else
                {
                    file.Remove("platforms");
                }
            }
        }

        // An addon of other platforms (1.1.0) is not the node's; no node reads the member itself.
        if (root["addons"] is JsonArray addons)
        {
            foreach (var addon in addons.OfType<JsonObject>().ToList())
            {
                if (addon["platforms"] is JsonArray platforms && !platforms.Any(p => p?.GetValue<string>() == platform))
                {
                    addons.Remove(addon);
                }
                else
                {
                    addon.Remove("platforms");
                }
            }
        }

        // A catalog typed by the addons (Thunderstore's BepInEx mods) keeps the types of the node's addons, and goes with none.
        if (root["mods"] is JsonArray catalogs)
        {
            var kept = (root["addons"] as JsonArray ?? []).OfType<JsonObject>().Select(a => a["key"]?.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
            foreach (var catalog in catalogs.OfType<JsonObject>().ToList())
            {
                if (catalog["addonTypes"]?.GetValue<bool>() != true || catalog["types"] is not JsonObject types)
                {
                    continue;
                }

                foreach (var type in types.Select(t => t.Key).Where(k => !kept.Contains(k)).ToList())
                {
                    types.Remove(type);
                }

                if (types.Count == 0)
                {
                    catalogs.Remove(catalog);
                }
            }

            if (catalogs.Count == 0)
            {
                root.Remove("mods");
            }
        }

        // A Linux node is given the step of its own app; no node reads the member itself.
        foreach (var section in (string[])["install", "update"])
        {
            foreach (var step in (root[section]?["steps"] as JsonArray ?? []).OfType<JsonObject>())
            {
                if (step["linuxAppId"] is { } linuxApp && platform == ManifestValidator.LinuxX64)
                {
                    step["appId"] = linuxApp.DeepClone();
                }

                step.Remove("linuxAppId");
            }
        }

        if (platform != ManifestValidator.LinuxX64)
        {
            foreach (var addon in (root["addons"] as JsonArray ?? []).OfType<JsonObject>())
            {
                addon.Remove("linux");
                (addon["source"] as JsonObject)?.Remove("linuxAsset");
            }

            foreach (var section in (string[])["install", "update"])
            {
                foreach (var step in (root[section]?["steps"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    step.Remove("windowsFirstOnLinux");
                    step.Remove("linuxAsset");
                }
            }
        }

        return root.ToJsonString();
    }
}
