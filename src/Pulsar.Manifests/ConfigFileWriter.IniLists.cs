namespace Pulsar.Manifests;

public static partial class ConfigFileWriter
{
    /// <summary>
    /// One <c>Key=id</c> line per id of <paramref name="list"/> in an ini section (Killing Floor 2's
    /// <c>ServerSubscribedWorkshopItems</c>): a listed id's line stays once where it is, a missing one is added after the
    /// key's last line (or at the end of the section), the line of an id in <paramref name="previous"/> (the panel's, last
    /// time) that the list no longer has goes, and any other line (added by hand) stays. Ids are compared by value, as in
    /// json lists.
    /// </summary>
    private static List<string> MergeIniList(List<string> section, ConfigList list, IReadOnlyList<string> previous)
    {
        var ids = list.Ids.Select(CanonicalId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var listed = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
        var dropped = new HashSet<string>(previous.Select(CanonicalId).Where(id => !listed.Contains(id)), StringComparer.OrdinalIgnoreCase);
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var output = new List<string>();
        var last = -1;
        foreach (var line in section)
        {
            if (UnrealKey(line)?.Equals(list.ArrayPath, StringComparison.OrdinalIgnoreCase) != true)
            {
                output.Add(line);
                continue;
            }

            var id = CanonicalId(line[(line.IndexOf('=', StringComparison.Ordinal) + 1)..].Trim());
            if (dropped.Contains(id) || (listed.Contains(id) && !present.Add(id)))
            {
                continue;
            }

            output.Add(line);
            last = output.Count - 1;
        }

        var missing = ids.Where(id => !present.Contains(id)).Select(id => $"{list.ArrayPath}={id}").ToList();
        output.InsertRange(last < 0 ? output.Count : last + 1, missing);
        return output;
    }

    /// <summary>
    /// <c>Key=Value</c> first among the lines of its key in an ini section, the others kept (Killing Floor 2's Workshop
    /// download manager before its other ones): the line already there elsewhere moves, a missing one is added before the
    /// key's first line (or at the end of the section).
    /// </summary>
    private static List<string> PutFirst(List<string> section, string key, string value)
    {
        var line = $"{key}={value}";
        var output = section.Where(l => !(UnrealKey(l)?.Equals(key, StringComparison.OrdinalIgnoreCase) == true
            && l.Trim().Equals(line, StringComparison.OrdinalIgnoreCase))).ToList();
        var first = output.FindIndex(l => UnrealKey(l)?.Equals(key, StringComparison.OrdinalIgnoreCase) == true);
        output.Insert(first < 0 ? output.Count : first, line);
        return output;
    }
}
