using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Pulsar.Manifests;

/// <summary>
/// The encoders of configuration files (docs/architecture/04, "Configuration files"): each one refuses values that
/// would break out of their line or their value, and writes the declared keys into a file's text.
/// </summary>
public static partial class ConfigFileWriter
{
    /// <summary>Largest configuration file the agent reads and rewrites.</summary>
    public const int MaximumSize = 1024 * 1024;

    /// <summary>The one key of a <see cref="ConfigFileFormat.Text"/> file's <c>set</c>.</summary>
    public const string TextKey = "content";

    /// <summary>Null when <paramref name="value"/> is safe in <paramref name="format"/>, otherwise why not.</summary>
    public static string? ValueError(ConfigFileFormat format, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        // Unicode's line and paragraph separators are no control characters, but YAML readers (SCP: Secret Laboratory's)
        // break lines at them.
        if (value.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
        {
            return "Line breaks and control characters are not allowed.";
        }

        // In Source, ';' separates commands and '"' ends the value: 'hostname "x"; rcon_password y' would run a second command.
        return format switch
        {
            ConfigFileFormat.SourceCfg when value.IndexOfAny(['"', ';']) >= 0 => "Quotes and semicolons are not allowed in Source configuration values.",
            // Unreal reads '\' as an escape inside quotes, and '"' would end the value early.
            ConfigFileFormat.UnrealIni when value.IndexOfAny(['"', '\\']) >= 0 => "Quotes and backslashes are not allowed in Unreal configuration values.",
            // A Lua string is written between quotes, where '\' starts an escape.
            ConfigFileFormat.Lua when value.IndexOfAny(['"', '\\']) >= 0 => "Quotes and backslashes are not allowed in Lua configuration values.",
            // A YAML reader takes these for a list, a map, a quoted text or a comment rather than the value as typed.
            ConfigFileFormat.Colon when value.Length > 0 && (char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1]) || value[0] is '[' or '{' or '"' or '\'' or '#' or '&' or '*' or '!' or '|' or '>' or '%' or '@' or '`'
                || value.StartsWith("- ", StringComparison.Ordinal) || value.Contains(" #", StringComparison.Ordinal) || value.Contains(": ", StringComparison.Ordinal))
                => "This value would not be read as written in this configuration file (it starts or ends with a space, or looks like a list, a map, a quoted text or a comment).",
            _ => null,
        };
    }

    /// <summary>
    /// The new text of the file. <paramref name="existing"/> is its current text (null when missing). Patch mode
    /// changes only the declared keys (the first line setting each one is replaced, repeated ones are removed, missing
    /// ones are appended); an empty value removes the key. Declared keys belong to Pulsar: a value written there by hand
    /// is replaced at the next start. <paramref name="listed"/> holds, by array, the ids the last start wrote into a json
    /// file's lists (<see cref="RenderedConfigFile.Lists"/>), so that only those are taken out.
    /// </summary>
    public static string Apply(RenderedConfigFile file, string? existing, IReadOnlyDictionary<string, IReadOnlyList<string>>? listed = null)
    {
        ArgumentNullException.ThrowIfNull(file);
        foreach (var entry in file.Entries)
        {
            if (ValueError(file.Format, entry.Value) is { } error)
            {
                throw new LaunchPlanException($"{file.Path} {entry.Key}: {error}");
            }
        }

        var newline = existing?.Contains("\r\n", StringComparison.Ordinal) == true ? "\r\n" : "\n";
        if (file.Format == ConfigFileFormat.UnrealIni)
        {
            return Join(UnrealIni(file, file.Mode == ConfigFileMode.Patch ? existing : null, listed), newline);
        }

        if (file.Format == ConfigFileFormat.XmlProperties)
        {
            return Join(XmlProperties(file, existing), newline);
        }

        if (file.Format == ConfigFileFormat.Json)
        {
            return Json(file, existing, listed, newline);
        }

        if (file.Format == ConfigFileFormat.Xml)
        {
            return XmlElements(file, existing, listed);
        }

        if (file.Format == ConfigFileFormat.Lua)
        {
            return Lua(file, existing, newline);
        }

        if (file.Format == ConfigFileFormat.Colon && file.Section is not null)
        {
            return Join(YamlSection(file, existing), newline);
        }

        if (file.Format == ConfigFileFormat.Text)
        {
            // The value is the file; a value kept while empty is not rendered, so the file stays as it is.
            return file.Entries.FirstOrDefault(e => e.Key == TextKey) is { } content ? content.Value : existing ?? "";
        }

        var output = new List<string>();
        var pending = file.Entries.ToDictionary(e => e.Key, StringComparer.OrdinalIgnoreCase);
        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (file.Mode == ConfigFileMode.Patch && existing is not null)
        {
            var lines = existing.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
            if (lines.Count > 0 && lines[^1].Length == 0)
            {
                lines.RemoveAt(lines.Count - 1);
            }

            foreach (var line in lines)
            {
                if (file.Format == ConfigFileFormat.SourceCfg && SourceCommands(line) is { Count: > 1 } split)
                {
                    // Several commands on one line ("echo loaded; rcon_password x"): each is patched like a line of its own,
                    // the others stay.
                    if (PatchSourceCommands(split, pending, written) is { } patched)
                    {
                        output.Add(patched);
                    }

                    continue;
                }

                var key = KeyOf(file.Format, line);
                if (key is null || !pending.TryGetValue(key, out var entry) || Keeps(entry, line, e => Line(file.Format, e)))
                {
                    output.Add(line);
                    continue;
                }

                if (entry.Value.Length > 0 && written.Add(entry.Key))
                {
                    output.Add(Line(file.Format, entry));
                }
            }
        }
        else if (file.Mode == ConfigFileMode.Managed)
        {
            output.Add(file.Format is ConfigFileFormat.SourceCfg or ConfigFileFormat.Space
                ? "// Written by Pulsar before every start: changes made here are lost."
                : "# Written by Pulsar before every start: changes made here are lost.");
        }

        foreach (var entry in file.Entries)
        {
            if (entry.Value.Length > 0 && written.Add(entry.Key))
            {
                output.Add(Line(file.Format, entry));
            }
        }

        return Join(output, newline);
    }

    private static string Join(List<string> lines, string newline)
    {
        var builder = new StringBuilder();
        foreach (var line in lines)
        {
            builder.Append(line).Append(newline);
        }

        return builder.ToString();
    }

    private static List<string> Lines(string? text)
    {
        if (text is null)
        {
            return [];
        }

        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        if (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        return lines;
    }

    /// <summary>
    /// The declared keys written into their section: plain <c>Key=Value</c> lines, or the members of one
    /// <c>Struct=(...)</c> line, whose other members (the users' own settings) stay. Other sections stay as they are.
    /// </summary>
    private static List<string> UnrealIni(RenderedConfigFile file, string? existing, IReadOnlyDictionary<string, IReadOnlyList<string>>? listed = null)
    {
        var lines = Lines(existing);
        if (existing is null && file.Mode == ConfigFileMode.Managed)
        {
            lines.Add("; Written by Pulsar before every start: changes made here are lost.");
        }

        var header = $"[{file.Section}]";
        var start = lines.FindIndex(l => l.Trim().Equals(header, StringComparison.OrdinalIgnoreCase));
        if (start < 0 && file.Struct is null && file.Entries.Count == 0 && file.Lists.All(l => l.Ids.Count == 0))
        {
            // Only first lines (or empty lists): first among what? A section the game has not written yet is left to it, or
            // its own lines of that key (Killing Floor 2's other download managers) would be missing from it.
            return lines;
        }

        if (start < 0)
        {
            if (lines.Count > 0 && lines[^1].Trim().Length > 0 && lines[^1][0] != ';')
            {
                lines.Add("");
            }

            lines.Add(header);
            start = lines.Count - 1;
        }

        var end = lines.FindIndex(start + 1, l => l.TrimStart().StartsWith('['));
        end = end < 0 ? lines.Count : end;
        var section = lines.GetRange(start + 1, end - start - 1);
        var trailing = section.Count - 1 - section.FindLastIndex(l => l.Trim().Length > 0); // blank lines before the next section
        section.RemoveRange(section.Count - trailing, trailing);

        if (file.Struct is { } name)
        {
            var at = section.FindIndex(l => UnrealKey(l)?.Equals(name, StringComparison.OrdinalIgnoreCase) == true);
            List<string> members = at < 0 ? [] : Members(file, section[at]);
            var line = $"{name}=({string.Join(',', Patch(members, file.Entries, UnrealMember))})";
            if (at < 0)
            {
                section.Add(line);
            }
            else
            {
                section[at] = line;
            }
        }
        else
        {
            section = Patch(section, file.Entries, e => $"{e.Key}={e.Value}");
            foreach (var list in file.Lists)
            {
                section = MergeIniList(section, list, listed?.GetValueOrDefault(list.ArrayPath) ?? []);
            }

            foreach (var (key, value) in file.First)
            {
                section = PutFirst(section, key, value);
            }
        }

        section.AddRange(Enumerable.Repeat("", trailing));
        lines.RemoveRange(start + 1, end - start - 1);
        lines.InsertRange(start + 1, section);
        return lines;
    }

    /// <summary>
    /// The declared keys of a YAML file's top-level map (Pulsar 1.1.9: Empyrion's <c>dedicated.yaml</c>, keys under
    /// <c>ServerConfig:</c>): only the lines at the map's own indentation are its keys (deeper ones are values of them), each
    /// replaced with the indentation it had, repeats and empty values removed, missing keys added at the end of the map with
    /// its indentation (a missing map at the end of the file). Comments, other maps and the rest of the file stay.
    /// </summary>
    private static List<string> YamlSection(RenderedConfigFile file, string? existing)
    {
        static bool IsComment(string line) => line.TrimStart().StartsWith('#');
        static string Indentation(string line) => line[..(line.Length - line.TrimStart(' ', '\t').Length)];

        var lines = Lines(existing);
        var start = lines.FindIndex(l => Indentation(l).Length == 0 && !IsComment(l) && KeyOf(ConfigFileFormat.Colon, l) is { } key
            && key.Equals(file.Section, StringComparison.Ordinal) && l[(l.IndexOf(':', StringComparison.Ordinal) + 1)..].Trim() is "" or ['#', ..]);
        if (start < 0)
        {
            if (file.Entries.All(e => e.Value.Length == 0))
            {
                return lines;
            }

            if (lines.Count > 0 && lines[^1].Trim().Length > 0)
            {
                lines.Add("");
            }

            lines.Add($"{file.Section}:");
            start = lines.Count - 1;
        }

        // The map ends at the next line at the left edge that is not a comment: another top-level key.
        var end = lines.FindIndex(start + 1, l => l.Trim().Length > 0 && Indentation(l).Length == 0 && !IsComment(l));
        end = end < 0 ? lines.Count : end;
        var section = lines.GetRange(start + 1, end - start - 1);
        var trailing = section.Count - 1 - section.FindLastIndex(l => l.Trim().Length > 0); // blank lines before the next key
        section.RemoveRange(section.Count - trailing, trailing);

        var first = section.FirstOrDefault(l => l.Trim().Length > 0 && !IsComment(l));
        var indent = first is null ? "    " : Indentation(first);
        string Write(ConfigEntry entry) => indent + Line(ConfigFileFormat.Colon, entry);

        var pending = file.Entries.ToDictionary(e => e.Key, StringComparer.OrdinalIgnoreCase);
        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var output = new List<string>();
        foreach (var line in section)
        {
            var key = Indentation(line) == indent && !IsComment(line) ? KeyOf(ConfigFileFormat.Colon, line) : null;
            if (key is null || !pending.TryGetValue(key, out var entry) || Keeps(entry, line, Write))
            {
                output.Add(line);
            }
            else if (entry.Value.Length > 0 && written.Add(entry.Key))
            {
                output.Add(Write(entry));
            }
        }

        output.AddRange(file.Entries.Where(e => e.Value.Length > 0 && written.Add(e.Key)).Select(Write));
        output.AddRange(Enumerable.Repeat("", trailing));
        lines.RemoveRange(start + 1, end - start - 1);
        lines.InsertRange(start + 1, output);
        return lines;
    }

    /// <summary>
    /// The declared keys as <c>&lt;property name="Key" value="Value"/&gt;</c> elements: the first element (outside
    /// comments) for each key gets the new value and keeps the rest of its line (the game's comment), repeats and
    /// empty values are removed (the rest of their line, a comment included, stays), missing keys go before the root's
    /// closing tag. A missing file starts as an empty root.
    /// </summary>
    private static List<string> XmlProperties(RenderedConfigFile file, string? existing)
    {
        var lines = Lines(existing ?? $"<?xml version=\"1.0\"?>\n<{file.Section}>\n</{file.Section}>\n");
        var pending = file.Entries.ToDictionary(e => e.Key, StringComparer.Ordinal);
        var written = new HashSet<string>(StringComparer.Ordinal);
        var output = new List<string>();
        var inComment = false;
        var close = -1;
        foreach (var line in lines)
        {
            var commented = inComment;
            inComment = InComment(line, line.Length, commented);
            // Every property element of the line that is not inside a comment and sets a declared key.
            var patched = new StringBuilder();
            var last = 0;
            var removed = false;
            foreach (Match match in XmlProperty().Matches(line))
            {
                if (InComment(line, match.Index, commented) || !pending.TryGetValue(match.Groups["key"].Value, out var entry)
                    || Keeps(entry, match.Value, XmlElement))
                {
                    continue;
                }

                patched.Append(line, last, match.Index - last);
                if (entry.Value.Length > 0 && written.Add(entry.Key))
                {
                    patched.Append(XmlElement(entry));
                }
                else
                {
                    removed = true;
                }

                last = match.Index + match.Length;
            }

            var result = patched.Append(line, last, line.Length - last).ToString();
            if (removed && result.Trim().Length == 0)
            {
                continue;
            }

            // Other elements and the comment on the same line stay (a comment may go on over the next lines).
            if (!commented && result.TrimStart().StartsWith($"</{file.Section}>", StringComparison.Ordinal))
            {
                close = output.Count;
            }

            output.Add(result);
        }

        var missing = file.Entries.Where(e => e.Value.Length > 0 && written.Add(e.Key)).Select(e => "\t" + XmlElement(e)).ToList();
        if (missing.Count > 0)
        {
            if (close < 0)
            {
                throw new LaunchPlanException($"{file.Path}: no </{file.Section}> line to add settings before; fix the file or delete it.");
            }

            output.InsertRange(close, missing);
        }

        return output;
    }

    /// <summary>
    /// The declared elements' text (keys are paths from the root, <c>/MyConfigDedicated/ServerName</c>): a missing element
    /// is added at the end of its parent, an empty value removes the element, an element with elements of its own is never
    /// replaced by text. A key ending in <c>/@name</c> (Pulsar 1.1.9) is that attribute of the element before it
    /// (Barotrauma's <c>/serversettings/@ServerName</c>): replaced in place or added after the others, removed when empty. Read without DTDs or external entities; a missing file starts as the root alone.
    /// </summary>
    private static string XmlElements(RenderedConfigFile file, string? existing, IReadOnlyDictionary<string, IReadOnlyList<string>>? listed = null)
    {
        var rootName = file.Entries.Select(e => e.Key).Concat(file.Lists.Select(l => l.ArrayPath)).Select(k => k.Split('/')[1]).FirstOrDefault() ?? "root";
        XDocument document;
        try
        {
            var text = existing?.TrimStart('\uFEFF');
            if (string.IsNullOrWhiteSpace(text))
            {
                document = new XDocument(new XDeclaration("1.0", null, null), new XElement(rootName));
            }
            else
            {
                var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaximumSize };
                using var reader = XmlReader.Create(new StringReader(text), settings);
                document = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
            }
        }
        catch (XmlException)
        {
            throw new LaunchPlanException($"{file.Path} is not valid XML; fix it or delete the file.");
        }

        var root = document.Root!;
        if (root.Name.LocalName != rootName)
        {
            throw new LaunchPlanException($"{file.Path}: its root element is <{root.Name.LocalName}>, not <{rootName}>; fix it or delete the file.");
        }

        foreach (var entry in file.Entries)
        {
            var names = entry.Key.Split('/')[2..];
            // An attribute (Pulsar 1.1.9): the last name is '@' and the attribute's, of the element the names before it reach.
            var attribute = names.Length > 0 && names[^1].StartsWith('@') ? names[^1][1..] : null;
            if (attribute is not null)
            {
                names = names[..^1];
            }

            var remove = entry.Value.Length == 0;
            var element = root;
            foreach (var name in names)
            {
                var child = element.Element(root.Name.Namespace + name);
                if (child is null)
                {
                    if (remove)
                    {
                        element = null;
                        break;
                    }

                    child = new XElement(root.Name.Namespace + name);
                    element.Add(child);
                }

                element = child;
            }

            if (element is null)
            {
                continue;
            }

            if (attribute is not null)
            {
                var name = XName.Get(attribute);
                if (remove && entry.Former is { } formerValue && (string?)element.Attribute(name) != formerValue)
                {
                    continue; // not the value Pulsar wrote: the user's own
                }

                element.SetAttributeValue(name, remove ? null : entry.Value);
                continue;
            }

            if (element.HasElements)
            {
                throw new LaunchPlanException($"{file.Path}: {entry.Key} holds other elements, not a value; fix the manifest or the file.");
            }

            if (remove && entry.Former is { } former && element.Value != former)
            {
                continue; // not the name Pulsar wrote: the user's own
            }

            if (remove)
            {
                element.Remove();
            }
            else
            {
                element.Value = entry.Value;
            }
        }

        foreach (var list in file.Lists)
        {
            MergeXmlList(root, list, listed?.GetValueOrDefault(list.ArrayPath) ?? []);
        }

        using var stream = new MemoryStream();
        using (var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false), OmitXmlDeclaration = document.Declaration is null }))
        {
            document.Save(writer);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>
    /// The declared members of a JSON object, each named by its JSON Pointer (array elements by their index): its value
    /// is replaced in place, or added with the objects or arrays on its way, and an empty one is removed (written as an
    /// empty string when the manifest says so; an array's element is never removed). The game's other members, their
    /// order and their values stay; the file is written again with the indentation it had. A missing file starts as an
    /// empty object.
    /// </summary>
    private static string Json(RenderedConfigFile file, string? existing, IReadOnlyDictionary<string, IReadOnlyList<string>>? listed, string newline)
    {
        JsonObject root;
        try
        {
            var text = existing?.TrimStart('\uFEFF');
            root = string.IsNullOrWhiteSpace(text) ? [] : JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }) as JsonObject
                ?? throw new LaunchPlanException($"{file.Path} is not a JSON object; fix it or delete the file.");
        }
        catch (JsonException)
        {
            throw new LaunchPlanException($"{file.Path} is not valid JSON (comments, repeated members and trailing commas are not kept); fix it or delete the file.");
        }

        foreach (var entry in file.Entries)
        {
            var names = entry.Key[1..].Split('/');
            var remove = entry.Value.Length == 0 && !entry.WriteEmpty;
            JsonNode? parent = root;
            for (var i = 0; i < names.Length - 1 && parent is not null; i++)
            {
                var next = JsonChild(parent, names[i]);
                if (next is null && !remove)
                {
                    // A missing container: an array when the name after it is an index (Enshrouded's userGroups/0).
                    next = JsonIndex(names[i + 1]) is not null ? new JsonArray() : new JsonObject();
                    SetJsonChild(file, entry.Key, parent, names[i], next);
                }
                else if (next is not (null or JsonObject or JsonArray))
                {
                    throw new LaunchPlanException($"{file.Path}: {entry.Key} goes through a value that is neither an object nor an array; fix the file or delete it.");
                }

                parent = next; // null: nothing to remove
            }

            if (parent is null)
            {
                continue;
            }

            if (remove && entry.Former is { } former
                && (JsonChild(parent, names[^1]) is not JsonValue current || current.ToJsonString() != JsonValueOf(file, entry with { Value = former }).ToJsonString()))
            {
                continue; // not the name Pulsar wrote: the user's own
            }

            // The same name in other letters is the same setting to a game that reads names without case (Newtonsoft's
            // default, Eco's): a copy written by hand there would win over the panel's, so it goes.
            if (parent is JsonObject members)
            {
                foreach (var other in members.Select(m => m.Key)
                    .Where(k => !k.Equals(names[^1], StringComparison.Ordinal) && k.Equals(names[^1], StringComparison.OrdinalIgnoreCase)).ToList())
                {
                    members.Remove(other);
                }
            }

            if (remove)
            {
                // An array keeps its elements: removing one would move the others to other indexes.
                (parent as JsonObject)?.Remove(names[^1]);
            }
            else
            {
                SetJsonChild(file, entry.Key, parent, names[^1], JsonValueOf(file, entry));
            }
        }

        foreach (var list in file.Lists)
        {
            MergeJsonList(file, root, list, listed?.GetValueOrDefault(list.ArrayPath) ?? []);
        }

        var (character, size) = JsonIndentation(existing);
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            IndentCharacter = character,
            IndentSize = size,
            NewLine = newline,
            // A file, not a web page: letters stay as they are typed, quotes and control characters are still escaped.
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        try
        {
            return root.ToJsonString(options) + newline;
        }
        catch (JsonException)
        {
            // Members added under a file already nested near the writer's depth limit.
            throw new LaunchPlanException($"{file.Path} is nested too deeply to add the settings to; fix it or delete the file.");
        }
    }

    /// <summary>A member of an object, or an element of an array by its index; null when there is none.</summary>
    private static JsonNode? JsonChild(JsonNode parent, string name) => parent switch
    {
        JsonObject members => members[name],
        JsonArray elements => JsonIndex(name) is { } index && index < elements.Count ? elements[index] : null,
        _ => null,
    };

    /// <summary>
    /// The objects of <paramref name="list"/>'s array, one per id it lists: an object already there keeps its place and its
    /// other members, a missing one is added at the end; the object of an id in <paramref name="previous"/> (the panel's,
    /// last time) that the list no longer has goes; anything else (added by hand) stays. Nothing to list and no array
    /// leaves the file as it is.
    /// </summary>
    private static void MergeJsonList(RenderedConfigFile file, JsonObject root, ConfigList list, IReadOnlyList<string> previous)
    {
        var names = list.ArrayPath[1..].Split('/');
        JsonNode? parent = root;
        for (var i = 0; i < names.Length - 1 && parent is not null; i++)
        {
            var next = JsonChild(parent, names[i]);
            if (next is null && list.Ids.Count > 0)
            {
                next = JsonIndex(names[i + 1]) is not null ? new JsonArray() : new JsonObject();
                SetJsonChild(file, list.ArrayPath, parent, names[i], next);
            }
            else if (next is not (null or JsonObject or JsonArray))
            {
                throw new LaunchPlanException($"{file.Path}: {list.ArrayPath} goes through a value that is neither an object nor an array; fix the file or delete it.");
            }

            parent = next; // null: no array, and nothing to add
        }

        if (parent is null)
        {
            return;
        }

        var array = JsonChild(parent, names[^1]);
        if (array is null)
        {
            if (list.Ids.Count == 0)
            {
                return;
            }

            array = new JsonArray();
            SetJsonChild(file, list.ArrayPath, parent, names[^1], array);
        }

        if (array is not JsonArray elements)
        {
            throw new LaunchPlanException($"{file.Path}: {list.ArrayPath} is not an array; fix the file or delete it.");
        }

        // Plain ids are compared by value: 0123 is the number 123 the file holds, and listed twice it is one id.
        var ids = list.Member is null ? list.Ids.Select(CanonicalId).Distinct(StringComparer.OrdinalIgnoreCase).ToList() : list.Ids;
        var listed = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
        var dropped = new HashSet<string>((list.Member is null ? previous.Select(CanonicalId) : previous).Where(id => !listed.Contains(id)),
            StringComparer.OrdinalIgnoreCase);
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var kept = elements.ToList();
        elements.Clear(); // detached, so the elements kept can go back in
        foreach (var element in kept)
        {
            var id = list.Member is { } member
                ? (element as JsonObject)?[member] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null
                : PlainId(element);
            // A listed id's object stays once; the panel's former id goes; whatever else the file holds stays.
            if (id is not null && (dropped.Contains(id) || (listed.Contains(id) && !present.Add(id))))
            {
                continue;
            }

            elements.Add(element);
        }

        foreach (var id in ids.Where(id => !present.Contains(id)))
        {
            elements.Add(list.Member is { } member ? new JsonObject { [member] = id } : PlainElement(id));
        }
    }

    /// <summary>
    /// The id an element of a list of plain ids holds, by value (<see cref="CanonicalId"/>): a string, or a whole number
    /// however it is written (<c>123</c>, <c>123.0</c>, <c>1.23e2</c>); null for anything else.
    /// </summary>
    private static string? PlainId(JsonNode? element)
    {
        if (element is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<string>(out var text))
        {
            return CanonicalId(text);
        }

        if (value.GetValueKind() != JsonValueKind.Number)
        {
            return null;
        }

        return value.TryGetValue<decimal>(out var number) && number >= 0 && number <= ulong.MaxValue && number == decimal.Truncate(number)
            ? ((ulong)number).ToString(CultureInfo.InvariantCulture)
            : value.ToJsonString();
    }

    /// <summary>An id that is all digits as the number it is (<c>0123</c> is <c>123</c>); any other as it is.</summary>
    private static string CanonicalId(string id) =>
        ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number.ToString(CultureInfo.InvariantCulture) : id;

    /// <summary>An id of a list of plain ids: a number when it is all digits (a Workshop item's), a string otherwise.</summary>
    private static JsonValue PlainElement(string id) =>
        ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? JsonValue.Create(number) : JsonValue.Create(id);

    /// <summary>Sets a member, or an array's element: one that exists, or the one right after its last.</summary>
    private static void SetJsonChild(RenderedConfigFile file, string key, JsonNode parent, string name, JsonNode value)
    {
        if (parent is JsonObject members)
        {
            members[name] = value;
        }
        else if (parent is JsonArray elements && JsonIndex(name) is { } index && index <= elements.Count)
        {
            if (index == elements.Count)
            {
                elements.Add(value);
            }
            else
            {
                elements[index] = value;
            }
        }
        else
        {
            throw new LaunchPlanException($"{file.Path}: {key} names an element past the end of an array, or a member of one; fix the file or delete it.");
        }
    }

    /// <summary>A JSON Pointer array index (RFC 6901): 0, or digits without a leading zero.</summary>
    private static int? JsonIndex(string name) =>
        name.Length is > 0 and <= 6 && name.All(char.IsAsciiDigit) && (name == "0" || name[0] != '0') ? int.Parse(name, CultureInfo.InvariantCulture) : null;

    private static JsonValue JsonValueOf(RenderedConfigFile file, ConfigEntry entry) => entry.Kind switch
    {
        ConfigValueKind.Number when decimal.TryParse(entry.Value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture,
            out var number) => JsonValue.Create(number),
        ConfigValueKind.Boolean when entry.Value is "true" or "false" => JsonValue.Create(entry.Value == "true"),
        ConfigValueKind.Text => JsonValue.Create(entry.Value),
        _ => throw new LaunchPlanException($"{file.Path} {entry.Key}: '{(entry.Secret ? "***" : entry.Value)}' is not a {entry.Kind.ToString().ToLowerInvariant()}."),
    };

    /// <summary>How the file's first indented line is indented (tabs or 1 to 8 spaces), two spaces otherwise.</summary>
    private static (char Character, int Size) JsonIndentation(string? existing)
    {
        foreach (var line in Lines(existing))
        {
            var indent = line.Length - line.TrimStart(' ', '\t').Length;
            if (indent > 0 && indent < line.Length)
            {
                return line[0] == '\t' ? ('\t', 1) : (' ', Math.Min(indent, 8));
            }
        }

        return (' ', 2);
    }

    /// <summary>Whether position <paramref name="end"/> of the line is inside an XML comment (<c>&lt;!-- … --&gt;</c>).</summary>
    private static bool InComment(string line, int end, bool startsInComment)
    {
        var inside = startsInComment;
        for (var i = 0; i < end; i++)
        {
            if (inside && string.CompareOrdinal(line, i, "-->", 0, 3) == 0)
            {
                inside = false;
                i += 2;
            }
            else if (!inside && string.CompareOrdinal(line, i, "<!--", 0, 4) == 0)
            {
                inside = true;
                i += 3;
            }
        }

        return inside;
    }

    private static string XmlElement(ConfigEntry entry) =>
        $"<property name=\"{entry.Key}\" value=\"{System.Security.SecurityElement.Escape(entry.Value)}\"/>";

    [GeneratedRegex("""<property\s+name="(?<key>[^"]+)"\s+value="[^"]*"\s*/>""", RegexOptions.CultureInvariant)]
    private static partial Regex XmlProperty();

    /// <summary>
    /// Whether an empty entry leaves <paramref name="item"/> as it is: it is kept as the file has it, unless it is exactly what
    /// Pulsar wrote there before (<see cref="ConfigEntry.Former"/>).
    /// </summary>
    private static bool Keeps(ConfigEntry entry, string item, Func<ConfigEntry, string> write) =>
        entry.Value.Length == 0 && entry.Former is { } former && item.Trim() != write(entry with { Value = former }).Trim();

    /// <summary>Replaces the first item setting each key, drops its repeats and appends the missing ones; empty values remove the key.</summary>
    private static List<string> Patch(List<string> items, IReadOnlyList<ConfigEntry> entries, Func<ConfigEntry, string> write)
    {
        var pending = entries.ToDictionary(e => e.Key, StringComparer.OrdinalIgnoreCase);
        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var output = new List<string>();
        foreach (var item in items)
        {
            if (UnrealKey(item) is not { } key || !pending.TryGetValue(key, out var entry) || Keeps(entry, item, write))
            {
                output.Add(item);
            }
            else if (entry.Value.Length > 0 && written.Add(entry.Key))
            {
                output.Add(write(entry));
            }
        }

        output.AddRange(entries.Where(e => e.Value.Length > 0 && written.Add(e.Key)).Select(write));
        return output;
    }

    /// <summary>Strings are quoted; numbers, booleans and an enum's words are not, as Unreal writes them.</summary>
    private static string UnrealMember(ConfigEntry entry) =>
        UnrealLiteral().IsMatch(entry.Value) || (entry.Bare && LaunchPlanRenderer.UnrealWord().IsMatch(entry.Value))
            ? $"{entry.Key}={entry.Value}"
            : $"{entry.Key}=\"{entry.Value}\"";

    private static string? UnrealKey(string text)
    {
        var trimmed = text.TrimStart();
        var separator = trimmed.IndexOf('=', StringComparison.Ordinal);
        return trimmed.Length == 0 || trimmed[0] == ';' || separator <= 0 ? null : trimmed[..separator].TrimEnd();
    }

    /// <summary>The members of a <c>Struct=(A=1,B="x, y",C=(D=2))</c> line, split at its top-level commas.</summary>
    private static List<string> Members(RenderedConfigFile file, string line)
    {
        var value = line[(line.IndexOf('=', StringComparison.Ordinal) + 1)..].Trim();
        var members = new List<string>();
        var depth = 0;
        var quoted = false;
        var from = 1;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (quoted)
            {
                quoted = c != '"' || value[i - 1] == '\\';
                continue;
            }

            switch (c)
            {
                case '"':
                    quoted = true;
                    break;
                case '(':
                    depth++;
                    break;
                case ')':
                    if (--depth == 0 && i == value.Length - 1)
                    {
                        if (i > from)
                        {
                            members.Add(value[from..i]);
                        }

                        return members;
                    }

                    break;
                case ',' when depth == 1:
                    members.Add(value[from..i]);
                    from = i + 1;
                    break;
            }

            if (depth <= 0)
            {
                break;
            }
        }

        throw new LaunchPlanException($"{file.Path}: the {file.Struct} line is not a (Key=Value,...) list; fix it or delete the file.");
    }

    // \z, not $: $ also matches before a final line feed.
    [GeneratedRegex(@"^(True|False|-?[0-9]{1,18}(\.[0-9]{1,18})?)\z", RegexOptions.CultureInvariant)]
    private static partial Regex UnrealLiteral();

    private static string Line(ConfigFileFormat format, ConfigEntry entry) => format switch
    {
        ConfigFileFormat.SourceCfg => $"{entry.Key} \"{entry.Value}\"",
        ConfigFileFormat.KeyValue => $"{entry.Key}={entry.Value}",
        ConfigFileFormat.Colon => $"{entry.Key}: {entry.Value}",
        ConfigFileFormat.Space => $"{entry.Key} {entry.Value}",
        _ => $"{entry.Key}={entry.Value.Replace("\\", "\\\\", StringComparison.Ordinal)}",
    };

    /// <summary>
    /// A Source cfg line's commands, split at every semicolon outside quotes: after a <c>//</c> too, since GoldSrc splits
    /// a line before it reads its comments (a comment's piece starts with <c>//</c> and sets nothing).
    /// </summary>
    private static List<string> SourceCommands(string line)
    {
        var commands = new List<string>();
        var quoted = false;
        var start = 0;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '"')
            {
                quoted = !quoted;
            }
            else if (!quoted && c == ';')
            {
                commands.Add(line[start..i]);
                start = i + 1;
            }
        }

        commands.Add(line[start..]);
        return commands;
    }

    /// <summary>The line with its declared commands set or taken out; null when nothing is left of it.</summary>
    private static string? PatchSourceCommands(List<string> commands, Dictionary<string, ConfigEntry> pending,
        HashSet<string> written)
    {
        var kept = new List<string>();
        var changed = false;
        var commented = false;
        foreach (var command in commands)
        {
            var key = KeyOf(ConfigFileFormat.SourceCfg, command);
            if (key is null || !pending.TryGetValue(key, out var entry) || Keeps(entry, command, e => Line(ConfigFileFormat.SourceCfg, e)))
            {
                kept.Add(command);
                commented |= SourceComment(command).Length > 0;
                continue;
            }

            if (commented)
            {
                // After a "//": a comment on Source, a command on GoldSrc. Taken out, never set there: the value goes where
                // the key is set for every engine (a later line of it, or the end of the file).
                changed = true;
                continue;
            }

            // Its comment stays with it: on Source what follows it on the line ("// off; quit") stays a comment.
            changed = true;
            var comment = SourceComment(command);
            if (entry.Value.Length > 0 && written.Add(entry.Key))
            {
                kept.Add((kept.Count > 0 ? " " : "") + Line(ConfigFileFormat.SourceCfg, entry) + comment);
            }
            else if (comment.Length > 0)
            {
                kept.Add((kept.Count > 0 ? " " : "") + comment.TrimStart());
            }

            commented |= comment.Length > 0;
        }

        if (!changed)
        {
            return string.Join(';', commands);
        }

        return kept.All(c => c.Trim().Length == 0) ? null : string.Join(';', kept.Where(c => c.Trim().Length > 0)).TrimStart();
    }

    /// <summary>A command's comment: from the spaces before its <c>//</c> outside quotes, empty when it has none.</summary>
    private static string SourceComment(string command)
    {
        var quoted = false;
        for (var i = 0; i + 1 < command.Length; i++)
        {
            if (command[i] == '"')
            {
                quoted = !quoted;
            }
            else if (!quoted && command[i] == '/' && command[i + 1] == '/')
            {
                var start = i;
                while (start > 0 && char.IsWhiteSpace(command[start - 1]))
                {
                    start--;
                }

                return command[start..];
            }
        }

        return "";
    }

    private const string SourceBreaks = "{}()':\"";

    private static readonly char[] s_sourceSpaces = [.. Enumerable.Range(0, 33).Select(c => (char)c)];

    /// <summary>The key a line sets, or null for comments, blank lines and anything else.</summary>
    public static string? KeyOf(ConfigFileFormat format, string line)
    {
        var text = line.TrimStart();
        if (text.Length == 0)
        {
            return null;
        }

        switch (format)
        {
            case ConfigFileFormat.Space:
                return text.StartsWith("//", StringComparison.Ordinal) ? null : text.Split([' ', '\t'], 2)[0];
            case ConfigFileFormat.SourceCfg:
                // As the engines read it: any byte up to a space is a space, and the name ends at one, at ';' or at the
                // characters their tokenizer breaks at ("rcon_password'x" sets rcon_password).
                text = text.TrimStart(s_sourceSpaces);
                if (text.Length == 0 || text.StartsWith("//", StringComparison.Ordinal))
                {
                    return null;
                }

                var quoted = text[0] == '"';
                var start = quoted ? 1 : 0;
                var end = start;
                while (end < text.Length && (quoted ? text[end] != '"' : text[end] > ' ' && text[end] != ';' && !SourceBreaks.Contains(text[end])))
                {
                    end++;
                }

                return end > start ? text[start..end] : null;
            default:
                if (text[0] is '#' or '!')
                {
                    return null;
                }

                var separator = format switch
                {
                    ConfigFileFormat.KeyValue => text.IndexOf('=', StringComparison.Ordinal),
                    ConfigFileFormat.Colon => text.IndexOf(':', StringComparison.Ordinal),
                    _ => text.IndexOfAny(['=', ':']),
                };
                var key = (separator < 0 ? text : text[..separator]).TrimEnd();
                return key.Length > 0 ? key : null;
        }
    }
}
