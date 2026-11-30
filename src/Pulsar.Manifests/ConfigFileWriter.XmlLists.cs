using System.Xml.Linq;

namespace Pulsar.Manifests;

public static partial class ConfigFileWriter
{
    /// <summary>
    /// One <c>&lt;Key&gt;id&lt;/Key&gt;</c> child per id of <paramref name="list"/> in the element at its path (Space
    /// Engineers' world mods, <c>&lt;Mods&gt;&lt;ModItem&gt;&lt;PublishedFileId&gt;</c>, Pulsar 1.1.0; the id is the child's text, or with
    /// <c>Item/Child</c> the text of the item's child),
    /// merged as the json and ini lists are: a listed id's child stays once where it is, a missing one is added at the end,
    /// the child of an id the panel wrote last time (<paramref name="previous"/>) and no longer lists goes, and any other
    /// child stays. The element (and the ones on its way) is made when missing and something is listed. Ids are compared by
    /// value.
    /// </summary>
    private static void MergeXmlList(XElement root, ConfigList list, IReadOnlyList<string> previous)
    {
        var member = list.Member ?? throw new LaunchPlanException($"{list.ArrayPath}: an xml list names its items' element.");
        // The id is the item's text, or (Space Engineers' ModItem/PublishedFileId) the text of one of its children.
        var item = root.Name.Namespace + member.Split('/')[0];
        var idChild = member.Contains('/', StringComparison.Ordinal) ? root.Name.Namespace + member.Split('/')[1] : null;
        string IdOf(XElement element) => CanonicalId((idChild is null ? element.Value : element.Element(idChild)?.Value ?? "").Trim());
        XElement New(string id) => idChild is null ? new XElement(item, id) : new XElement(item, new XElement(idChild, id));
        var ids = list.Ids.Select(CanonicalId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var listed = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
        var dropped = new HashSet<string>(previous.Select(CanonicalId).Where(id => !listed.Contains(id)), StringComparer.OrdinalIgnoreCase);

        var container = root;
        foreach (var name in list.ArrayPath.Split('/')[2..])
        {
            var child = container.Element(root.Name.Namespace + name);
            if (child is null)
            {
                if (ids.Count == 0)
                {
                    return;
                }

                child = new XElement(root.Name.Namespace + name);
                container.Add(child);
            }

            container = child;
        }

        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var element in container.Elements(item).ToList())
        {
            var id = IdOf(element);
            if (dropped.Contains(id) || (listed.Contains(id) && !present.Add(id)))
            {
                // The line it was on goes with it: the whitespace before it.
                if (element.PreviousNode is XText space && string.IsNullOrWhiteSpace(space.Value))
                {
                    space.Remove();
                }

                element.Remove();
            }
        }

        // New children as the others are laid out: the whitespace before the last one, or none.
        var indent = container.Elements(item).LastOrDefault()?.PreviousNode is XText { Value: var before } && string.IsNullOrWhiteSpace(before) ? before : null;
        var last = container.Elements(item).LastOrDefault();
        foreach (var id in ids.Where(id => !present.Contains(id)))
        {
            var added = New(id);
            if (last is not null)
            {
                last.AddAfterSelf(added);
                if (indent is not null)
                {
                    last.AddAfterSelf(new XText(indent));
                }
            }
            else
            {
                container.Add(added);
            }

            last = added;
        }
    }
}
