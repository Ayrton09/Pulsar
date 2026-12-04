using System.Text.RegularExpressions;

namespace Pulsar.Manifests;

public static partial class ConfigFileWriter
{
    private const string LuaIndent = "    ";

    /// <summary>
    /// The fields of the Lua table <see cref="RenderedConfigFile.Section"/> that the file assigns (Project Zomboid's
    /// <c>SandboxVars = { ... }</c>), one per line as the game writes them. Each key is a field of that table or, with a
    /// dot, of a table inside it (<c>ZombieLore.Speed</c>): a field is replaced where it is (its repeats removed), a missing
    /// one is added at the end of its table, and a missing table (or file) is made. Comments, blank lines and every other
    /// field stay. A line the reader cannot place (a table opened and closed on one line, a field whose value spans lines)
    /// stops the start rather than being written over.
    /// </summary>
    private static string Lua(RenderedConfigFile file, string? existing, string newline)
    {
        var root = file.Section ?? throw new LaunchPlanException($"{file.Path}: the manifest names no table.");
        var lines = Lines(existing);
        var pending = file.Entries.ToDictionary(e => e.Key, StringComparer.Ordinal);
        var written = new HashSet<string>(StringComparer.Ordinal);
        var output = new List<string>();

        // Where each table of the root closes in the output ("" is the root): missing fields go just before.
        var closes = new Dictionary<string, int>(StringComparer.Ordinal);
        var stack = new List<string>();
        var rootSeen = false;
        foreach (var line in lines)
        {
            // Without what follows the code: the patterns below end at the end of the line, and a long run of spaces before
            // it would be tried again from each of them (the file is the game's, and its mods').
            var code = LuaCode(line).TrimEnd();
            if (stack.Count == 0)
            {
                if (!rootSeen && LuaRootOpen().Match(code) is { Success: true } open && open.Groups["name"].Value == root)
                {
                    rootSeen = true;
                    stack.Add("");
                }
                else if (LuaBraces(code) != 0)
                {
                    throw Unreadable(file, line);
                }

                output.Add(line);
                continue;
            }

            if (LuaTableOpen().Match(code) is { Success: true } table)
            {
                if (stack.Count > 1)
                {
                    // Pulsar's keys go one table deep; deeper tables are the game's own and are kept whole.
                    stack.Add(stack[^1] + "." + table.Groups["name"].Value);
                }
                else
                {
                    stack.Add(table.Groups["name"].Value);
                }

                output.Add(line);
                continue;
            }

            if (LuaTableClose().IsMatch(code))
            {
                closes[stack[^1]] = output.Count;
                stack.RemoveAt(stack.Count - 1);
                output.Add(line);
                continue;
            }

            if (LuaBraces(code) != 0)
            {
                throw Unreadable(file, line);
            }

            if (LuaField().Match(code) is not { Success: true } field)
            {
                output.Add(line);
                continue;
            }

            var key = stack.Count == 1 ? field.Groups["name"].Value : stack[^1] + "." + field.Groups["name"].Value;
            if (!pending.TryGetValue(key, out var entry) || Keeps(entry, line, e => LuaLine(e, field.Groups["indent"].Value, field.Groups["name"].Value)))
            {
                output.Add(line);
                continue;
            }

            if (entry.Value.Length > 0 && written.Add(entry.Key))
            {
                output.Add(LuaLine(entry, field.Groups["indent"].Value, field.Groups["name"].Value));
            }
        }

        if (stack.Count > 0)
        {
            throw new LaunchPlanException($"{file.Path}: the table '{root}' is not closed, so Pulsar does not write over it.");
        }

        if (!rootSeen)
        {
            if (output.Any(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith("--", StringComparison.Ordinal)))
            {
                throw new LaunchPlanException($"{file.Path}: the file does not assign the table '{root}', so Pulsar does not write over it.");
            }

            output.Add($"{root} = {{");
            closes[""] = output.Count;
            output.Add("}");
        }

        // Missing fields: at the end of their table, made (at the end of the root) when missing. Inserted from the last
        // place to the first, so the places found above stay right.
        var missing = file.Entries.Where(e => e.Value.Length > 0 && !written.Contains(e.Key)).ToList();
        var inserts = new List<(int At, int Order, string Line)>();
        var order = 0;
        foreach (var group in missing.GroupBy(e => e.Key.Contains('.', StringComparison.Ordinal) ? e.Key[..e.Key.IndexOf('.', StringComparison.Ordinal)] : "",
            StringComparer.Ordinal))
        {
            if (group.Key.Length == 0)
            {
                foreach (var entry in group)
                {
                    inserts.Add((closes[""], order++, LuaLine(entry, LuaIndent, entry.Key)));
                }
            }
            else if (closes.TryGetValue(group.Key, out var close))
            {
                foreach (var entry in group)
                {
                    inserts.Add((close, order++, LuaLine(entry, LuaIndent + LuaIndent, entry.Key[(group.Key.Length + 1)..])));
                }
            }
            else
            {
                inserts.Add((closes[""], order++, $"{LuaIndent}{group.Key} = {{"));
                foreach (var entry in group)
                {
                    inserts.Add((closes[""], order++, LuaLine(entry, LuaIndent + LuaIndent, entry.Key[(group.Key.Length + 1)..])));
                }

                inserts.Add((closes[""], order++, $"{LuaIndent}}},"));
            }
        }

        // The game ends every field with a comma; one edited by hand may not, and a field added after it needs one.
        foreach (var at in inserts.Select(i => i.At).Distinct())
        {
            EndWithComma(output, at);
        }

        foreach (var (at, _, line) in inserts.OrderByDescending(i => i.At).ThenByDescending(i => i.Order))
        {
            output.Insert(at, line);
        }

        return Join(output, newline);
    }

    /// <summary>Adds the comma a table's last field (or table) left out, the one before line <paramref name="at"/>.</summary>
    private static void EndWithComma(List<string> output, int at)
    {
        for (var i = at - 1; i >= 0; i--)
        {
            var code = LuaCode(output[i]).TrimEnd();
            if (code.Trim().Length == 0)
            {
                continue; // blank, or a comment only
            }

            if (!code.EndsWith(',') && !code.EndsWith('{') && !code.EndsWith(';'))
            {
                output[i] = code + "," + output[i][code.Length..];
            }

            return;
        }
    }

    private static string LuaLine(ConfigEntry entry, string indent, string name) =>
        $"{indent}{name} = {(entry.Kind is ConfigValueKind.Number or ConfigValueKind.Boolean ? entry.Value : $"\"{entry.Value}\"")},";

    private static LaunchPlanException Unreadable(RenderedConfigFile file, string line) =>
        new($"{file.Path}: Pulsar cannot read the line '{(line.Length > 80 ? line[..80] + "..." : line)}', so it does not write over the file.");

    /// <summary>The line without its comment (<c>--</c> outside a string).</summary>
    private static string LuaCode(string line)
    {
        char? quote = null;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quote is { } q)
            {
                if (c == '\\')
                {
                    i++;
                }
                else if (c == q)
                {
                    quote = null;
                }
            }
            else if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (c == '-' && i + 1 < line.Length && line[i + 1] == '-')
            {
                return line[..i];
            }
        }

        return line;
    }

    /// <summary>How many more tables a line opens than it closes, outside its strings.</summary>
    private static int LuaBraces(string code)
    {
        var depth = 0;
        char? quote = null;
        for (var i = 0; i < code.Length; i++)
        {
            var c = code[i];
            if (quote is { } q)
            {
                if (c == '\\')
                {
                    i++;
                }
                else if (c == q)
                {
                    quote = null;
                }
            }
            else if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (c == '{')
            {
                depth++;
            }
            else if (c == '}')
            {
                depth--;
            }
        }

        return depth;
    }

    [GeneratedRegex(@"^\s*(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*\{\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex LuaRootOpen();

    [GeneratedRegex(@"^\s*(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*\{\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex LuaTableOpen();

    [GeneratedRegex(@"^\s*\}\s*,?$", RegexOptions.CultureInvariant)]
    private static partial Regex LuaTableClose();

    // Only where the field starts: what its value is, the line that replaces it does not ask.
    [GeneratedRegex(@"^(?<indent>\s*)(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*[^{\s]", RegexOptions.CultureInvariant)]
    private static partial Regex LuaField();
}
