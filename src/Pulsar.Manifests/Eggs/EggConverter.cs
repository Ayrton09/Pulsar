using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Pulsar.Manifests.Eggs;

/// <summary>Something of the egg the draft does not carry, or carries differently: the administrator reviews it.</summary>
/// <param name="Code">A stable code the panel translates (see <see cref="EggNotes"/>).</param>
/// <param name="Subject">What it is about: a variable, a file, a placeholder; plain text from the egg, never markup.</param>
public sealed record EggNote(string Code, string? Subject = null);

/// <summary>A draft manifest made from an egg, or why none could be made.</summary>
public sealed record EggConversion(string? Manifest, string? Error, IReadOnlyList<EggNote> Notes)
{
    public bool IsSuccess => Manifest is not null;
}

/// <summary>The notes' codes.</summary>
public static class EggNotes
{
    public const string NotAnEgg = "not_an_egg";
    public const string NoSteamApp = "no_steam_app";
    public const string UnsupportedStartup = "unsupported_startup";
    public const string ShellSyntax = "shell_syntax";
    public const string Java = "java";
    public const string UnknownPlaceholder = "unknown_placeholder";
    public const string ScriptNotRun = "script_not_run";
    public const string WindowsBuild = "windows_build";
    public const string GamePortDefault = "game_port_default";
    public const string PortProtocols = "port_protocols";
    public const string VariableDropped = "variable_dropped";
    public const string PatternDefault = "pattern_default";
    public const string RegexRuleIgnored = "regex_rule_ignored";
    public const string DefaultDropped = "default_dropped";
    public const string NumberRange = "number_range";
    public const string EmptyRange = "empty_range";
    public const string DigitsRangeIgnored = "digits_range_ignored";
    public const string DigitsRuleIgnored = "digits_rule_ignored";
    public const string BoundIgnored = "bound_ignored";
    public const string NoAllowedValue = "no_allowed_value";
    public const string ListRuleIgnored = "list_rule_ignored";
    public const string LengthTooLong = "length_too_long";
    public const string LengthCapped = "length_capped";

    /// <summary>A hidden text the egg gives a minimum above a secret's short cap and no maximum: only that exact length is kept.</summary>
    public const string SecretLengthMinimum = "secret_length_minimum";
    public const string PortMoved = "port_moved";
    public const string FileSkipped = "file_skipped";
    public const string EntrySkipped = "entry_skipped";
    public const string NoReadiness = "no_readiness";
    public const string StopCommand = "stop_command";
    public const string ExtraArguments = "extra_arguments";
    public const string ExtraArgumentsLocked = "extra_arguments_locked";
    public const string LiteralCredential = "literal_credential";
    public const string HiddenVariable = "hidden_variable";
}

/// <summary>
/// Turns a Pterodactyl or Pelican egg (PTDL_v1/v2, PLCN_v1/v2) into a draft Pulsar manifest (Pulsar 1.2.0). Nothing of the
/// egg runs: its install script is read only for the SteamCMD app it downloads, its rules' regular expressions are never
/// compiled, and the draft is a manifest like any other, which the template preview validates before it can be imported.
/// What cannot be expressed (scripts, shell syntax, memory placeholders, unsupported parsers) is left out and noted.
/// </summary>
public static partial class EggConverter
{
    // The longest minimum length a converted text keeps ("^[...]{N,}$"): Pulsar's non-backtracking patterns refuse about 2,000.
    private const int MaxMinimumLength = 1000;

    /// <summary>Variables the eggs' SteamCMD images read themselves: Pulsar's steamcmd step does their job.</summary>
    private static readonly HashSet<string> s_systemVariables = new(StringComparer.Ordinal)
    {
        "SRCDS_APPID", "SRCDS_BETAID", "SRCDS_BETAPASS", "SRCDS_VALIDATE", "WINDOWS_INSTALL", "AUTO_UPDATE", "STEAM_USER",
        "STEAM_PASS", "STEAM_AUTH", "INSTALL_FLAGS", "EXTRA_FLAGS", "WINETRICKS_RUN", "INSTALL_LOG", "VALIDATE", "STARTUP",
    };

    /// <summary>The longest text a manifest's variable holds (maxLength): a text the egg leaves unbounded gets it.</summary>
    private const int MaxManifestStringLength = 4096;

    /// <summary>A secret text the egg leaves unbounded: as before 1.2.0's wider texts, so console masking stays cheap.</summary>
    private const int MaxUnboundedSecretLength = 256;

    /// <summary>The largest number a JSON reader keeps exactly (2^53 - 1): an egg's larger bounds are cut to it.</summary>
    private const decimal LargestNumber = 9_007_199_254_740_991m;

    /// <summary>The longest word or settings value taken from an egg, as templates' own.</summary>
    private const int MaxWordLength = 1024;

    public static EggConversion Convert(string json)
    {
        var notes = new List<EggNote>();
        try
        {
            return Convert(json, notes);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or FormatException or OverflowException
            or NotSupportedException or RegexMatchTimeoutException or KeyNotFoundException)
        {
            // A document shaped like no egg (a member of another type, duplicate keys, out-of-range numbers): refused, never a failure.
            return Fail(EggNotes.NotAnEgg, notes);
        }
    }

    private static EggConversion Convert(string json, List<EggNote> notes)
    {
        JsonObject egg;
        try
        {
            egg = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { MaxDepth = 32 }) as JsonObject
                ?? throw new JsonException();
        }
        catch (JsonException)
        {
            return Fail(EggNotes.NotAnEgg, notes);
        }

        var format = Text(egg["meta"]?["version"]);
        if (format is null || !(format.StartsWith("PTDL_", StringComparison.Ordinal) || format.StartsWith("PLCN_", StringComparison.Ordinal))
            || Text(egg["startup"]) is not { Length: > 0 } startup)
        {
            return Fail(EggNotes.NotAnEgg, notes);
        }

        var variables = egg["variables"] as JsonArray ?? [];
        var defaults = variables.OfType<JsonObject>()
            .Select(v => (Env: Text(v["env_variable"]), Default: Scalar(v["default_value"])))
            .Where(v => v.Env is not null)
            .GroupBy(v => v.Env!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Default ?? "", StringComparer.Ordinal);

        var windows = defaults.GetValueOrDefault("WINDOWS_INSTALL") is "1" or "true";
        var appId = SteamAppId(defaults, Text(egg["scripts"]?["installation"]?["script"]));
        if (appId is null)
        {
            return Fail(EggNotes.NoSteamApp, notes);
        }

        notes.Add(new EggNote(EggNotes.ScriptNotRun));
        if (windows)
        {
            notes.Add(new EggNote(EggNotes.WindowsBuild));
        }

        // Ports first: a variable named like a port becomes one, and placeholders name it as one.
        var ports = new JsonArray
        {
            new JsonObject
            {
                ["name"] = "game", ["label"] = "Game", ["protocols"] = new JsonArray("udp", "tcp"), ["default"] = 27015,
                ["description"] = "Players connect here.",
            },
        };
        notes.Add(new EggNote(EggNotes.GamePortDefault));
        var portOf = new Dictionary<string, string>(StringComparer.Ordinal) { ["SERVER_PORT"] = "game" };
        var variableOf = new Dictionary<string, (string Key, bool Secret)>(StringComparer.Ordinal);
        var manifestVariables = new JsonArray();
        foreach (var variable in variables.OfType<JsonObject>())
        {
            var env = Text(variable["env_variable"]);
            if (env is null || !EnvName().IsMatch(env) || portOf.ContainsKey(env) || variableOf.ContainsKey(env))
            {
                continue;
            }

            if (s_systemVariables.Contains(env))
            {
                continue;
            }

            var rules = Rules(variable["rules"]);
            var label = Clip(Text(variable["name"]) ?? env, 64);
            if (PortName(env) is { } portName && int.TryParse(defaults[env], NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                && number is >= 1 and <= 65535 && ports.Count < 16 && !ports.OfType<JsonObject>().Any(p => Text(p["name"]) == portName))
            {
                var used = ports.OfType<JsonObject>().Skip(1).Select(p => p["default"]!.GetValue<int>()).ToHashSet();
                if (used.Contains(number))
                {
                    // Two eggs' ports with one default: Pulsar gives each its own, the next free one (below it at the top of the range).
                    number = Enumerable.Range(number, 65535 - number + 1).Concat(Enumerable.Range(1, number - 1).Reverse()).First(n => !used.Contains(n));
                    notes.Add(new EggNote(EggNotes.PortMoved, portName));
                }

                ports.Add(new JsonObject { ["name"] = portName, ["label"] = label, ["protocols"] = new JsonArray("udp", "tcp"), ["default"] = number });
                portOf[env] = portName;
                continue;
            }

            if (Variable(env, variable, rules, defaults[env], label, notes) is { } definition)
            {
                if (variable["default_value"] is { } given && Scalar(given) is null)
                {
                    notes.Add(new EggNote(EggNotes.DefaultDropped, Text(definition["key"]))); // a default of another shape: not a value
                }

                variableOf[env] = (Text(definition["key"])!, definition["secret"]?.GetValue<bool>() == true);
                manifestVariables.Add(definition);
            }
        }

        if (ports.Count > 1)
        {
            notes.Add(new EggNote(EggNotes.PortProtocols));
        }

        // The game port's default: the egg has none (the panel allocates it); 27015, or the first one no other port takes.
        var taken = ports.OfType<JsonObject>().Skip(1).Select(p => p["default"]!.GetValue<int>()).ToHashSet();
        var gameDefault = 27015;
        while (taken.Contains(gameDefault))
        {
            gameDefault++;
        }

        ports[0]!["default"] = gameDefault;

        // The command line: words, never a shell. The container's own folder is the server's; ${NAME} and $NAME are {{NAME}}.
        startup = startup.Trim().Replace("/home/container/", "", StringComparison.Ordinal).Replace("\\\"", "\"", StringComparison.Ordinal);
        startup = EnvReference().Replace(startup, m => $"{{{{{(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value)}}}}}");
        if (ShellSyntax().IsMatch(QuotedText().Replace(startup, "\"\"")))
        {
            notes.Add(new EggNote(EggNotes.ShellSyntax, Clip(startup, 200)));
            return Fail(EggNotes.UnsupportedStartup, notes);
        }

        var words = Words(startup);
        // Linux eggs of Windows games run them in Wine under a virtual display; Pulsar runs the Windows build on Windows.
        if (words.Count > 0 && words[0] == "xvfb-run")
        {
            words.RemoveAt(0);
            while (words.Count > 0 && words[0].StartsWith('-'))
            {
                words.RemoveAt(0);
            }
        }

        if (words.Count > 0 && words[0] is "wine" or "wine64")
        {
            words.RemoveAt(0);
        }

        if (words.Count == 0)
        {
            return Fail(EggNotes.UnsupportedStartup, notes);
        }

        var executable = words[0].StartsWith("./", StringComparison.Ordinal) ? words[0][2..] : words[0];
        if (executable is "java" || executable.EndsWith("/java", StringComparison.Ordinal))
        {
            notes.Add(new EggNote(EggNotes.Java));
            return Fail(EggNotes.UnsupportedStartup, notes);
        }

        if (executable is "bash" or "sh" or "env" or "exec" || executable.Contains("{{", StringComparison.Ordinal) || executable.StartsWith('/')
            || executable.Split('/').Any(s => s is ".." or "."))
        {
            notes.Add(new EggNote(EggNotes.ShellSyntax, Clip(words[0], 200)));
            return Fail(EggNotes.UnsupportedStartup, notes);
        }

        var arguments = new JsonArray();
        var extraArguments = false;
        string? previousWord = null;
        foreach (var word in words.Skip(1))
        {
            if (word.Length > MaxWordLength)
            {
                return Fail(EggNotes.UnsupportedStartup, notes);
            }

            if (previousWord is { } before && CredentialWord().IsMatch(before) && !word.Contains("{{", StringComparison.Ordinal) && !word.StartsWith('-') && !word.StartsWith('+'))
            {
                notes.Add(new EggNote(EggNotes.LiteralCredential, Clip(before, 100))); // a password written in the egg's command line
            }

            previousWord = word;
            // A variable of free-form extra arguments ("{{ADDITIONAL_ARGS}}") is what Pulsar's extra arguments are for, unless
            // the egg kept it from its users: Pulsar's extra arguments are anyone's with server.startup.edit, so it is left out.
            if (ExtraArgumentsWord().Match(word) is { Success: true } extra && variableOf.TryGetValue(extra.Groups[1].Value, out var extraVariable))
            {
                var key = extraVariable.Key;
                if (manifestVariables.OfType<JsonObject>().FirstOrDefault(v => Text(v["key"]) == key) is { } folded)
                {
                    manifestVariables.Remove(folded);
                    var locked = folded["userEditable"]?.GetValue<bool>() == false;
                    extraArguments |= !locked;
                    notes.Add(new EggNote(locked ? EggNotes.ExtraArgumentsLocked : EggNotes.ExtraArguments, key));
                }

                continue; // a second mention of the same variable: decided at the first
            }

            if (Placeholders(word, portOf, variableOf, notes, inFile: false) is not { } argument)
            {
                return Fail(EggNotes.UnsupportedStartup, notes);
            }

            arguments.Add(argument);
        }

        // Settings files.
        var configFiles = new JsonArray();
        foreach (var file in ConfigFiles(egg["config"]?["files"], portOf, variableOf, notes))
        {
            configFiles.Add(file);
        }

        // Stop and readiness.
        var stopText = Text(egg["config"]?["stop"]) ?? "^C";
        JsonObject stopStep = stopText is "^C" or "^^C" or "" || stopText.Any(char.IsControl)
            ? new JsonObject { ["type"] = "ctrlC" }
            : new JsonObject { ["type"] = "consoleCommand", ["command"] = Clip(stopText, 200) };
        if (stopStep["type"]!.GetValue<string>() == "consoleCommand")
        {
            notes.Add(new EggNote(EggNotes.StopCommand, Clip(stopText, 200)));
        }

        var done = Done(egg["config"]?["startup"]);
        JsonObject readiness = done is null
            ? new JsonObject { ["type"] = "processAlive", ["graceSeconds"] = 30 }
            : new JsonObject { ["type"] = "logPattern", ["pattern"] = Regex.Escape(Clip(done, 200)).Replace("\\ ", " ", StringComparison.Ordinal), ["timeoutSeconds"] = 600 };
        if (done is null)
        {
            notes.Add(new EggNote(EggNotes.NoReadiness));
        }

        var platform = windows ? "windows-x64" : "linux-x64";
        var runtime = new JsonObject
        {
            ["executable"] = executable,
            ["arguments"] = arguments,
            ["allowExtraArguments"] = extraArguments,
            // Pterodactyl and Pelican run every server on a terminal: games that read their console only from one need it.
            ["console"] = new JsonObject { ["mode"] = "pty", ["encoding"] = "utf-8" },
        };

        var name = Clip(Text(egg["name"]) ?? "Imported game", 64);
        var manifest = new JsonObject
        {
            ["$schema"] = "../../schemas/manifest.v1.schema.json",
            ["schemaVersion"] = 1,
            ["key"] = Key(name),
            ["version"] = "1.0.0",
            ["name"] = name,
            ["description"] = Clip(Text(egg["description"]) is { Length: > 0 } d ? OneLine(d) : $"{name}, imported from an egg.", 500),
            ["platforms"] = new JsonArray(platform),
            ["variables"] = manifestVariables,
            ["ports"] = ports,
            ["install"] = new JsonObject { ["steps"] = new JsonArray(Steam(appId.Value)) },
            ["update"] = new JsonObject { ["steps"] = new JsonArray(Steam(appId.Value)) },
            ["runtime"] = new JsonObject { [platform] = runtime },
            ["configFiles"] = configFiles,
            ["readiness"] = readiness,
            ["stop"] = new JsonObject { ["steps"] = new JsonArray(stopStep), ["timeoutSeconds"] = 60 },
        };

        return new EggConversion(manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }), null, notes);

        static JsonObject Steam(long id) => new() { ["type"] = "steamcmd", ["appId"] = id };
    }

    private static EggConversion Fail(string error, List<EggNote> notes) => new(null, error, notes);

    private static long? SteamAppId(Dictionary<string, string> defaults, string? script)
    {
        if (long.TryParse(defaults.GetValueOrDefault("SRCDS_APPID"), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id is > 0 and < 100_000_000)
        {
            return id;
        }

        // A script that names its app outright: read, never run.
        if (script is not null && AppUpdate().Match(script) is { Success: true } match
            && long.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id is > 0 and < 100_000_000)
        {
            return id;
        }

        return null;
    }

    private sealed record ParsedRules(bool Required, bool Nullable, bool Numeric, bool Boolean, bool Text, decimal? Min, decimal? Max,
        IReadOnlyList<string>? In, bool Regex, bool AlphaNum, bool AlphaDash, bool Whole = false, (int Min, int Max)? Digits = null,
        bool DigitsInvalid = false, BigInteger? HugeMin = null, BigInteger? HugeMax = null, bool BoundUnreadable = false,
        string? MinWritten = null, string? MaxWritten = null);

    /// <summary>The largest whole number a decimal holds: a bound beyond it is kept as digits.</summary>
    private static readonly BigInteger s_decimalLimit = new(decimal.MaxValue);

    /// <summary>The most digits a digit-count rule keeps as a pattern (the manifest's string variables hold 256 characters by default).</summary>
    private const int MaxDigits = 256;

    /// <summary>Laravel validation rules, as a string ("required|string|max:20") or, in Pelican eggs, an array.</summary>
    private static ParsedRules Rules(JsonNode? node)
    {
        var parts = node switch
        {
            JsonArray array => array.Select(Text).OfType<string>().ToList(),
            JsonValue value when Text(value) is { } joined => [.. joined.Split('|')],
            _ => [],
        };

        bool required = false, nullable = false, numeric = false, whole = false, boolean = false, text = false, regex = false, alphaNum = false, alphaDash = false;
        decimal? min = null, max = null;
        List<string>? values = null;
        (int Min, int Max)? digits = null;
        var digitsInvalid = false;
        BigInteger? hugeMin = null, hugeMax = null;
        string? minWritten = null, maxWritten = null;
        var unreadable = false;
        foreach (var raw in parts)
        {
            var part = raw.Trim();
            var (rule, argument) = part.IndexOf(':') is var colon and >= 0 ? (part[..colon], part[(colon + 1)..]) : (part, "");
            switch (rule.ToLowerInvariant())
            {
                case "required": required = true; break;
                case "nullable": nullable = true; break;
                case "numeric": numeric = true; break;
                case "integer" or "int": numeric = whole = true; break; // `numeric` allows decimals; these do not
                case "digits" or "digits_between":
                    // A count of digits is a text with a length ("0042"): kept as a pattern. Unusable arguments leave a whole number.
                    numeric = whole = true;
                    var counts = argument.Split(',').Select(c => int.TryParse(c.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var count) ? count : -1).ToList();
                    (int Min, int Max)? counted = null;
                    if (rule.Equals("digits", StringComparison.OrdinalIgnoreCase) && counts is [>= 1 and <= MaxDigits and var exact])
                    {
                        counted = (exact, exact);
                    }
                    else if (rule.Equals("digits_between", StringComparison.OrdinalIgnoreCase) && counts is [>= 0 and <= MaxDigits and var low, >= 1 and <= MaxDigits and var high] && low <= high)
                    {
                        counted = (Math.Max(low, 1), high); // a value has a digit at least
                    }

                    if (counted is { } lengths && !digitsInvalid)
                    {
                        // Every digit-count rule applies: the lengths they all allow (empty when they disagree).
                        digits = digits is { } earlier ? (Math.Max(earlier.Min, lengths.Min), Math.Min(earlier.Max, lengths.Max)) : lengths;
                    }
                    else
                    {
                        digits = null;
                        digitsInvalid = true; // one unusable argument: the whole count is dropped, and said
                    }

                    break;
                case "boolean" or "bool": boolean = true; break;
                case "string": text = true; break;
                case "alpha_num": alphaNum = true; break;
                case "alpha_dash": alphaDash = true; break;
                case "regex" or "not_regex": regex = true; break;
                // Two lists: only the values both allow (none when they share no value: the variable then allows nothing).
                case "in":
                    // Distinct and through a set: linear, whatever the lists' sizes (an egg is at most 256 KiB).
                    List<string> listed = [.. argument.Split(',').Select(v => v.Trim()).Where(v => v.Length > 0).Distinct(StringComparer.Ordinal)];
                    if (listed.Count > 0)
                    {
                        var allowed = listed.ToHashSet(StringComparer.Ordinal);
                        values = values is null ? listed : [.. values.Where(allowed.Contains)];
                    }

                    break;
                // Every bound applies: two of one kind keep the stricter. One that cannot be read as a number is noted, never
                // dropped silently (the range would be wider than the egg's).
                case "max": Bound(argument, false); break;
                case "min": Bound(argument, true); break;
                case "between":
                    var range = argument.Split(',');
                    if (range.Length == 2)
                    {
                        Bound(range[0], true);
                        Bound(range[1], false);
                    }
                    else
                    {
                        unreadable = true;
                    }

                    break;
            }
        }

        return new ParsedRules(required, nullable, numeric, boolean, text, min, max, values, regex, alphaNum, alphaDash, whole, digits, digitsInvalid, hugeMin, hugeMax, unreadable, minWritten, maxWritten);

        // A bound that fits a decimal is one; a whole number beyond a decimal's range is kept exactly (HugeMin/HugeMax), so
        // that the stricter of two keeps its meaning and a value as long is compared with it as digits.
        void Bound(string argumentText, bool lower)
        {
            var written = argumentText.Trim();
            if (written.Length == 0)
            {
                return; // nothing was said
            }

            // Only a plain number: what the parsers would also take (a NUL after it, a sign twice) is noted, never read.
            if (!DecimalNumber().IsMatch(written))
            {
                unreadable = true;
                return;
            }

            // Every bound read keeps its written form, whatever its size: a listed value is compared with the strictest one
            // exactly, so the order of the bounds and their size never change which listed values stay.
            KeepWritten(written, lower);

            if (decimal.TryParse(written, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n))
            {
                // More digits than a decimal keeps ("1.00000000000000000000000000001"): rounded the wrong way it would let
                // in what the egg keeps out (1), so it moves inward by the decimal's last digit, never outward.
                var exact = CompareExact(written, n.ToString(CultureInfo.InvariantCulture));
                try
                {
                    if (lower && exact > 0)
                    {
                        n += new decimal(1, 0, 0, false, n.Scale);
                    }
                    else if (!lower && exact < 0)
                    {
                        n -= new decimal(1, 0, 0, false, n.Scale);
                    }
                }
                catch (OverflowException)
                {
                    // Beyond a decimal's last value: no number a decimal holds meets it, as with a bound that long.
                    // A stricter bound read before stays (min:90000000000000000000000000000 then this one).
                    if (lower)
                    {
                        hugeMin = BigInteger.Max(hugeMin ?? s_decimalLimit + 1, s_decimalLimit + 1);
                    }
                    else
                    {
                        hugeMax = BigInteger.Min(hugeMax ?? -(s_decimalLimit + 1), -(s_decimalLimit + 1));
                    }

                    return;
                }

                if (lower)
                {
                    min = Tighter(min, n, Math.Max);
                }
                else
                {
                    max = Tighter(max, n, Math.Min);
                }

                return;
            }

            if (!DecimalNumber().IsMatch(written))
            {
                unreadable = true;
                return;
            }

            // Only whole values meet a bound that long: rounded inward (a minimum up, a maximum down).
            var point = written.IndexOf('.', StringComparison.Ordinal);
            var integerPart = BigInteger.Parse(point < 0 ? written : written[..point], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            var fraction = point >= 0 && written[(point + 1)..].Any(c => c != '0');
            var negative = written[0] == '-';
            var rounded = fraction ? (lower && !negative ? integerPart + 1 : !lower && negative ? integerPart - 1 : integerPart) : integerPart;
            if (BigInteger.Abs(rounded) <= s_decimalLimit)
            {
                // Long to write (leading zeros) but a decimal's size: an ordinary bound.
                if (lower)
                {
                    min = Tighter(min, (decimal)rounded, Math.Max);
                }
                else
                {
                    max = Tighter(max, (decimal)rounded, Math.Min);
                }

                return;
            }

            if (lower)
            {
                hugeMin = hugeMin is { } kept ? BigInteger.Max(kept, rounded) : rounded;
            }
            else
            {
                hugeMax = hugeMax is { } kept ? BigInteger.Min(kept, rounded) : rounded;
            }
        }

        // One exact comparison per bound, however many the egg repeats.
        void KeepWritten(string written, bool lower)
        {
            if (lower)
            {
                minWritten = minWritten is null || CompareExact(written, minWritten) > 0 ? written : minWritten;
            }
            else
            {
                maxWritten = maxWritten is null || CompareExact(written, maxWritten) < 0 ? written : maxWritten;
            }
        }

        static decimal? Tighter(decimal? current, decimal? given, Func<decimal, decimal, decimal> stricter) =>
            current is { } kept && given is { } added ? stricter(kept, added) : given ?? current;
    }

    /// <summary>
    /// The values an egg's <c>in:</c> list allows once its other rules are applied (digit count, whole number or number, bounds,
    /// letters): exactly those meeting every rule, as written ("0042" stays "0042"). Null without a list, or when what is left
    /// cannot be an option list (more than 64 values, or characters a value of Pulsar's does not take: <c>Unusable</c>);
    /// empty when no value of the list meets the other rules, or when two lists share none.
    /// </summary>
    private static (IReadOnlyList<string>? Values, bool Unusable) Choices(ParsedRules rules)
    {
        if (rules.In is not { } list)
        {
            return (null, false);
        }

        var allowed = list.Where(value => MeetsOtherRules(value, rules)).Distinct(StringComparer.Ordinal).ToList();
        if (allowed.Count == 0)
        {
            return (allowed, false);
        }

        return allowed.Count <= 64 && allowed.All(o => OptionValue().IsMatch(o)) ? (allowed, false) : (null, true);
    }

    /// <summary>Whether a value of an <c>in:</c> list also meets the rest of the variable's rules.</summary>
    private static bool MeetsOtherRules(string value, ParsedRules rules)
    {
        if (rules.Digits is { } digits && (value.Length < digits.Min || value.Length > digits.Max || !value.All(char.IsAsciiDigit)))
        {
            return false;
        }

        if (rules.Whole && !WholeNumber().IsMatch(value))
        {
            return false;
        }

        if (rules.Numeric)
        {
            // The bounds are the number's.
            if (!WithinBounds(value, rules))
            {
                return false;
            }
        }
        else if ((rules.Min is { } minLength && value.Length < minLength) || (rules.Max is { } maxLength && value.Length > maxLength)
            || rules.HugeMin is { Sign: > 0 } || rules.HugeMax is { Sign: < 0 })
        {
            return false; // a text's size is its length
        }

        return (!rules.Boolean || value is "true" or "false" or "1" or "0")
            && (!rules.AlphaNum || value.All(char.IsAsciiLetterOrDigit))
            && (!rules.AlphaDash || value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'));
    }

    /// <summary>
    /// Compares two plain decimal numbers written as text ("-12.50", "0.000...1") exactly, whatever their number of digits:
    /// above zero when <paramref name="left"/> is the larger.
    /// </summary>
    private static int CompareExact(string left, string right)
    {
        var (a, aScale) = Digits(left);
        var (b, bScale) = Digits(right);
        var scale = Math.Max(aScale, bScale);
        return (a * BigInteger.Pow(10, scale - aScale)).CompareTo(b * BigInteger.Pow(10, scale - bScale));

        static (BigInteger Value, int Scale) Digits(string text)
        {
            var point = text.IndexOf('.', StringComparison.Ordinal);
            var fraction = point < 0 ? "" : text[(point + 1)..].TrimEnd('0');
            var whole = point < 0 ? text : text[..point];
            var sign = whole.StartsWith('-') ? -1 : 1;
            var digits = whole.TrimStart('+', '-') + fraction;
            return (sign * BigInteger.Parse(digits.Length == 0 ? "0" : digits, NumberStyles.None, CultureInfo.InvariantCulture), fraction.Length);
        }
    }

    /// <summary>
    /// Whether a number written as text is within the egg's bounds. A whole number longer than a decimal holds (a 32-digit code)
    /// is compared as digits, with no overflow: it is beyond every bound a decimal holds on its side, and exactly comparable
    /// with a bound as long. A bound that long excludes every number a decimal holds on its side.
    /// </summary>
    private static bool WithinBounds(string value, ParsedRules rules)
    {
        // A plain number is compared exactly with the strictest bounds as the egg wrote them, whatever the size or digits of
        // either (79228162514264337593543950335.9 under max:79228162514264337593543950335.9 stays).
        if (ListedNumber().IsMatch(value))
        {
            return (rules.MinWritten is not { } lowest || CompareExact(value, lowest) >= 0)
                && (rules.MaxWritten is not { } highest || CompareExact(value, highest) <= 0);
        }

        if (decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number))
        {
            // A value with more digits than a decimal keeps ("1.00000000000000000000000000001") is compared as written, never
            // rounded first: rounded, it would meet a bound it is beyond (max:1).
            // It is compared with the strictest bound as the egg wrote it, not as moved inward: a value exactly on a bound with more
            // digits than a decimal keeps meets it.
            var plain = ListedNumber().IsMatch(value);
            return (rules.Min is not { } min || (plain && rules.MinWritten is { } lowWritten ? CompareExact(value, lowWritten) >= 0 : number >= min))
                && (rules.Max is not { } max || (plain && rules.MaxWritten is { } highWritten ? CompareExact(value, highWritten) <= 0 : number <= max))
                && rules.HugeMin is not { Sign: > 0 } && rules.HugeMax is not { Sign: < 0 };
        }

        if (!WholeNumber().IsMatch(value))
        {
            return false;
        }

        var big = BigInteger.Parse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        if (big.Sign < 0 ? rules.Min is not null : rules.Max is not null)
        {
            return false; // beyond the decimal bound on its side
        }

        return (rules.HugeMin is not { } low || big >= low) && (rules.HugeMax is not { } high || big <= high);
    }

    private static JsonObject? Variable(string env, JsonObject egg, ParsedRules rules, string value, string label, List<EggNote> notes)
    {
        var key = VariableKey(env);
        var definition = new JsonObject { ["key"] = key, ["label"] = label };
        var description = Text(egg["description"]);
        var secret = IsSecret(env, label, description);
        var (choices, listUnusable) = Choices(rules);
        if (choices is { Count: 0 })
        {
            notes.Add(new EggNote(EggNotes.NoAllowedValue, key)); // the list's values all break another rule: nothing is left to allow
            return null;
        }

        if (rules.BoundUnreadable)
        {
            notes.Add(new EggNote(EggNotes.BoundIgnored, key)); // a minimum or maximum that is not a number: not kept, so said
        }

        if (listUnusable)
        {
            notes.Add(new EggNote(EggNotes.ListRuleIgnored, key));
        }

        if (egg["user_viewable"] is JsonValue viewable && viewable.TryGetValue<bool>(out var visible) && !visible && !secret
            && !((rules.Numeric && rules.Digits is null) || rules.Boolean || choices is not null))
        {
            // Hidden from users in the egg: whatever it holds (a credential named oddly included) stays write-only in Pulsar.
            secret = true;
            notes.Add(new EggNote(EggNotes.HiddenVariable, key));
        }
        if (choices is { } options)
        {
            definition["type"] = "enum";
            definition["options"] = new JsonArray([.. options.Select(o => (JsonNode)new JsonObject { ["value"] = o, ["label"] = o })]);
            secret = false;
        }
        else if (rules.Boolean)
        {
            var (on, off) = value is "true" or "false" ? ("true", "false") : ("1", "0");
            definition["type"] = "enum";
            definition["options"] = new JsonArray(new JsonObject { ["value"] = on, ["label"] = "On" }, new JsonObject { ["value"] = off, ["label"] = "Off" });
            secret = false;
        }
        else if (rules.Digits is { } digits)
        {
            if (digits.Min > digits.Max)
            {
                notes.Add(new EggNote(EggNotes.EmptyRange, key)); // the digit counts the egg asks for have none in common
                return null;
            }

            if (rules.HugeMax is { Sign: < 0 } || rules.HugeMin is { } floor && floor >= BigInteger.Pow(10, digits.Max))
            {
                notes.Add(new EggNote(EggNotes.EmptyRange, key)); // no number of that many digits is as large (or as small) as the egg asks
                return null;
            }

            // "0042" is not 42: a count of digits stays text, whose length is the rule's (`digits:4`, `digits_between:2,4`).
            definition["type"] = "string";
            definition["maxLength"] = digits.Max;
            definition["pattern"] = digits.Min == digits.Max ? $"^[0-9]{{{digits.Min}}}$" : $"^[0-9]{{{digits.Min},{digits.Max}}}$";
            if (rules.Min is not null || rules.Max is not null || rules.HugeMin is not null || rules.HugeMax is not null)
            {
                notes.Add(new EggNote(EggNotes.DigitsRangeIgnored, key)); // the length is kept, the value's bounds are not
            }

            // Text, so it can be a secret: a PIN or a numeric password named or hidden as one stays write-only, without
            // the egg's default.
        }
        else if (rules.Numeric)
        {
            if (rules.DigitsInvalid)
            {
                notes.Add(new EggNote(EggNotes.DigitsRuleIgnored, key));
            }

            if (rules.HugeMin is { Sign: > 0 } || rules.HugeMax is { Sign: < 0 })
            {
                notes.Add(new EggNote(EggNotes.EmptyRange, key)); // a bound beyond what a number here holds leaves no value
                return null;
            }

            // `numeric` allows decimals, `integer` does not (an egg's whole-number variables say so).
            definition["type"] = rules.Whole ? "integer" : "number";
            var given = decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n) ? n : 0;
            // A number needs a range: the egg's, or one wide enough for its default; kept within what a JSON number holds exactly.
            // A bound the egg left out is at the usual distance from the one it gave: a lone "max:-5" does not admit 0.
            var wanted = (Min: rules.Min ?? Math.Min(0, given), Max: rules.Max ?? Math.Max(1_000_000_000, given));
            // Never beyond a decimal: a bound that far is already beyond what a JSON number holds (an empty range below).
            if (rules.Min is null && rules.Max is { } givenMax && wanted.Min > givenMax)
            {
                wanted.Min = givenMax < -LargestNumber ? givenMax : givenMax - 1_000_000_000;
            }
            else if (rules.Max is null && rules.Min is { } givenMin && wanted.Max < givenMin)
            {
                wanted.Max = givenMin > LargestNumber ? givenMin : givenMin + 1_000_000_000;
            }

            if (wanted.Min > LargestNumber || wanted.Max < -LargestNumber)
            {
                notes.Add(new EggNote(EggNotes.EmptyRange, key)); // every value is beyond what a JSON number holds exactly
                return null;
            }

            var min = Math.Clamp(wanted.Min, -LargestNumber, LargestNumber);
            var max = Math.Clamp(wanted.Max, -LargestNumber, LargestNumber);
            var restricted = rules.Min is null || rules.Max is null || min != wanted.Min || max != wanted.Max;
            if (rules.Whole)
            {
                (min, max) = (Math.Ceiling(min), Math.Floor(max)); // only whole values satisfy both: nothing is lost
            }
            else
            {
                // At most 6 decimals: the range shrinks inward, never admitting a value the egg refused.
                var (inwardMin, inwardMax) = (Math.Round(min, 6, MidpointRounding.ToPositiveInfinity), Math.Round(max, 6, MidpointRounding.ToNegativeInfinity));
                restricted |= inwardMin != min || inwardMax != max;
                (min, max) = (inwardMin, inwardMax);
            }

            if (min > max)
            {
                // No whole or 6-decimal value satisfies the egg's bounds: any range here would admit values it refuses, so the variable is left out.
                notes.Add(new EggNote(EggNotes.EmptyRange, key));
                return null;
            }

            definition["min"] = min;
            definition["max"] = max;
            if (restricted)
            {
                notes.Add(new EggNote(EggNotes.NumberRange, key));
            }

            secret = false;
        }
        else
        {
            // A text's size is its length: the egg's longest (a fraction rounds down; none: as long as Pulsar keeps, 4,096) and
            // shortest (a fraction rounds up). A manifest string has no minimum of its own: it goes in the pattern's
            // repetition ("{4,}"; the maximum is maxLength), so a value shorter than the egg allows is refused like a longer one.
            // A huge maximum counts only below zero, or when no ordinary one is given (the stricter of two wins).
            long? longest = rules.HugeMax is { Sign: < 0 } ? -1
                : rules.Max is { } m ? (m < 1 ? -1 : m >= 1_000_000 ? long.MaxValue : (long)Math.Floor(m))
                : rules.HugeMax is not null ? long.MaxValue : null;
            long shortest = rules.HugeMin is { Sign: > 0 } ? long.MaxValue
                : rules.Min is { } lowest && lowest > 1 ? (lowest >= 1_000_000 ? long.MaxValue : (long)Math.Ceiling(lowest)) : 1;
            if (longest is < 1 || (longest is { } most && shortest > most))
            {
                notes.Add(new EggNote(EggNotes.EmptyRange, key)); // no length satisfies the egg's minimum and maximum
                return null;
            }

            if (shortest > MaxMinimumLength)
            {
                // A pattern of that many repetitions is more than Pulsar's regular expressions take: left out, said so.
                notes.Add(new EggNote(EggNotes.LengthTooLong, key));
                return null;
            }

            if (longest > MaxManifestStringLength)
            {
                notes.Add(new EggNote(EggNotes.LengthCapped, key)); // the egg allows longer: Pulsar keeps up to 4,096
            }

            // A secret the egg gives no maximum stays short: the agent masks each one in every line the game prints. Never
            // shorter than the egg's minimum, though (min:300): a required field with no length left would take no value at all.
            int length;
            if (longest is null && secret && shortest > MaxUnboundedSecretLength)
            {
                length = (int)shortest; // at most MaxMinimumLength, checked above
                notes.Add(new EggNote(EggNotes.SecretLengthMinimum, key)); // the egg allows longer: Pulsar keeps only the minimum's length
            }
            else
            {
                length = (int)Math.Min(longest ?? (secret ? MaxUnboundedSecretLength : MaxManifestStringLength), MaxManifestStringLength);
            }
            var repeat = shortest > 1 ? $"{{{shortest},}}" : "+";
            definition["type"] = "string";
            definition["maxLength"] = length;
            if (rules.AlphaNum)
            {
                definition["pattern"] = $"^[A-Za-z0-9]{repeat}$";
            }
            else if (rules.AlphaDash)
            {
                definition["pattern"] = $"^[A-Za-z0-9_-]{repeat}$";
            }
            else
            {
                // Words and common punctuation; no quotes, backslashes, ';', '$', nor '?', '=' or '&', which would add options to an
                // Unreal-style word ("Map?MaxPlayers=..."), its own or the template's.
                definition["pattern"] = $"^[A-Za-z0-9 _.,:/@#()+!'%*-]{repeat}$";
                notes.Add(new EggNote(EggNotes.PatternDefault, key));
            }

            if (rules.Regex)
            {
                notes.Add(new EggNote(EggNotes.RegexRuleIgnored, key));
            }
        }

        if (rules.Required && !rules.Nullable)
        {
            definition["required"] = true;
        }

        if (egg["user_editable"] is JsonValue editable && editable.TryGetValue<bool>(out var canEdit) && !canEdit)
        {
            definition["userEditable"] = false;
        }

        if (secret)
        {
            definition["secret"] = true;
            if (value.Length > 0)
            {
                notes.Add(new EggNote(EggNotes.DefaultDropped, key)); // a secret has no default: every server sets its own
            }
        }
        else if (value.Length > 0)
        {
            if (Accepts(definition, value))
            {
                definition["default"] = definition["type"]!.GetValue<string>() switch
                {
                    "integer" or "number" => JsonValue.Create(decimal.Parse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture)
                        / 1.0000000000000000000000000000m), // without trailing zeros: 1.50 as 1.5, 2.0 as 2
                    _ => JsonValue.Create(value),
                };
            }
            else
            {
                notes.Add(new EggNote(EggNotes.DefaultDropped, key));
            }
        }

        if (description is { Length: > 0 })
        {
            definition["description"] = Clip(OneLine(description), 512);
        }

        return definition;
    }

    /// <summary>Whether the egg's default fits the variable as converted (Pulsar checks a default like a value users type).</summary>
    private static bool Accepts(JsonObject definition, string value)
    {
        switch (definition["type"]!.GetValue<string>())
        {
            case "enum":
                return definition["options"]!.AsArray().Any(o => Text(o!["value"]) == value);
            case "integer":
            case "number":
                if (!decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n)
                    || definition["type"]!.GetValue<string>() == "integer" && n % 1 != 0 || Math.Round(n, 6) != n) // a number keeps 6 decimals
                {
                    return false;
                }

                return Math.Abs(n) <= LargestNumber && (definition["min"] is null || n >= definition["min"]!.GetValue<decimal>())
                    && (definition["max"] is null || n <= definition["max"]!.GetValue<decimal>());
            default:
                // The converter's own patterns (character set and minimum length; the maximum is maxLength's), checked as Pulsar
                // checks a value.
                if (value.Length < 1 || value.Length > definition["maxLength"]!.GetValue<int>())
                {
                    return false;
                }

                try
                {
                    return Regex.IsMatch(value, VariableValues.WholePattern(Text(definition["pattern"])!), RegexOptions.NonBacktracking | RegexOptions.CultureInvariant,
                        TimeSpan.FromMilliseconds(100));
                }
                catch (Exception ex) when (ex is NotSupportedException or RegexMatchTimeoutException or ArgumentException)
                {
                    return false; // the default is dropped (and said so), never the whole egg
                }
        }
    }

    /// <summary>
    /// Replaces the egg's placeholders in a word or a settings value: <c>{{SERVER_PORT}}</c>, <c>{{SERVER_IP}}</c>, a variable
    /// (<c>{{NAME}}</c>, <c>{{env.NAME}}</c>, <c>{{server.build.env.NAME}}</c>) and, in files, <c>{{server.build.default.port}}</c>
    /// and <c>{{server.build.default.ip}}</c>. Anything else (memory, the server's id) has no Pulsar equivalent: null.
    /// </summary>
    private static string? Placeholders(string text, Dictionary<string, string> portOf, Dictionary<string, (string Key, bool Secret)> variableOf,
        List<EggNote> notes, bool inFile = false)
    {
        var failed = false;
        var result = Placeholder().Replace(text, match =>
        {
            var inner = match.Groups[1].Value.Trim();
            var name = inner.StartsWith("server.build.env.", StringComparison.Ordinal) ? inner["server.build.env.".Length..]
                : inner.StartsWith("env.", StringComparison.Ordinal) ? inner["env.".Length..]
                : inner;
            switch (name)
            {
                case "server.build.default.port":
                    return "{{port.game}}";
                case "SERVER_IP" or "server.build.default.ip":
                    return "{{port.game.ip}}";
            }

            if (portOf.TryGetValue(name, out var port))
            {
                return $"{{{{port.{port}}}}}";
            }

            if (variableOf.TryGetValue(name, out var variable))
            {
                return $"{{{{var.{variable.Key}}}}}";
            }

            notes.Add(new EggNote(s_systemVariables.Contains(name) ? EggNotes.VariableDropped : EggNotes.UnknownPlaceholder, Clip(inner, 100)));
            failed = true;
            return match.Value;
        });

        return failed || result.Contains("{{", StringComparison.Ordinal) && !PulsarPlaceholdersOnly().IsMatch(result) ? null : result;
    }

    private static IEnumerable<JsonObject> ConfigFiles(JsonNode? node, Dictionary<string, string> portOf,
        Dictionary<string, (string Key, bool Secret)> variableOf, List<EggNote> notes)
    {
        // Pterodactyl keeps the object as a JSON string; Pelican as the object itself.
        JsonObject? files = node switch
        {
            JsonObject o => o,
            JsonValue v when Text(v) is { Length: > 0 } text => Parse(text),
            _ => null,
        };

        foreach (var (rawPath, value) in files ?? [])
        {
            var path = rawPath.TrimStart('/');
            if (value is not JsonObject spec || path.Length is 0 or > 260 || path.Contains('\\', StringComparison.Ordinal) || path.Contains("{{", StringComparison.Ordinal)
                || path.Split('/').Any(s => s is "" or "." or "..") || path.Any(char.IsControl))
            {
                notes.Add(new EggNote(EggNotes.FileSkipped, Clip(rawPath, 100)));
                continue;
            }

            var parser = Text(spec["parser"]);
            var find = spec["find"] as JsonObject ?? [];
            var entries = new List<(string Key, string Value)>();
            foreach (var (rawKey, raw) in find)
            {
                var key = rawKey.Trim();
                if (Text(raw) is not { } template || template.Length > MaxWordLength || key.Length is 0 or > 256 || key.Contains('*', StringComparison.Ordinal) || key.Any(char.IsControl)
                    || Placeholders(template, portOf, variableOf, notes, inFile: true) is not { } converted)
                {
                    notes.Add(new EggNote(EggNotes.EntrySkipped, Clip($"{path}: {key}", 160)));
                    continue;
                }

                entries.Add((key, converted));
            }

            foreach (var file in File(path, parser, entries, notes))
            {
                yield return file;
            }
        }

        static JsonObject? Parse(string text)
        {
            try
            {
                return JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { MaxDepth = 16 }) as JsonObject;
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }

    private static IEnumerable<JsonObject> File(string path, string? parser, List<(string Key, string Value)> entries, List<EggNote> notes)
    {
        if (entries.Count == 0)
        {
            yield break;
        }

        switch (parser)
        {
            case "properties":
                yield return Patch(path, "properties", null, entries);
                break;
            case "json":
                yield return Patch(path, "json", null, [.. entries.Select(e => ("/" + e.Key.Replace(".", "/", StringComparison.Ordinal), e.Value))]);
                break;
            case "yaml" when entries.All(e => !e.Key.Contains('.', StringComparison.Ordinal)):
                yield return Patch(path, "colon", null, entries);
                break;
            case "ini":
                foreach (var section in entries.GroupBy(e => e.Key.LastIndexOf('.') is var dot and > 0 ? e.Key[..dot].Trim('[', ']') : ""))
                {
                    if (section.Key.Length == 0)
                    {
                        notes.Add(new EggNote(EggNotes.FileSkipped, path));
                        continue;
                    }

                    if (section.Key.Length == 0 || section.Key.Any(c => c is '[' or ']'))
                    {
                        notes.Add(new EggNote(EggNotes.FileSkipped, path));
                        continue;
                    }

                    yield return Patch(path, "unreal-ini", section.Key, [.. section.Select(e => (e.Key[(e.Key.LastIndexOf('.') + 1)..], e.Value))]);
                }

                break;
            case "file":
                // A line starting with the key is replaced by the whole value: "Key=value" and "Key value" lines are patchable.
                var separator = entries.All(e => e.Value.StartsWith(e.Key + "=", StringComparison.Ordinal)) ? "=" :
                    entries.All(e => e.Value.StartsWith(e.Key + " ", StringComparison.Ordinal)) ? " " : null;
                if (separator is null)
                {
                    notes.Add(new EggNote(EggNotes.FileSkipped, path));
                    break;
                }

                var colon = separator == " " && entries.All(e => e.Key.EndsWith(':'));
                yield return Patch(path, separator == "=" ? "key-value" : colon ? "colon" : "space", null,
                    [.. entries.Select(e => (colon ? e.Key[..^1] : e.Key, e.Value[(e.Key.Length + 1)..]))]);
                break;
            default:
                notes.Add(new EggNote(EggNotes.FileSkipped, path));
                break;
        }
    }

    private static JsonObject Patch(string path, string format, string? section, IReadOnlyList<(string Key, string Value)> entries)
    {
        var set = new JsonObject();
        var keep = new JsonArray();
        foreach (var (key, value) in entries)
        {
            if (set.ContainsKey(key))
            {
                continue;
            }

            set[key] = value;
            if (value.Contains("{{var.", StringComparison.Ordinal))
            {
                keep.Add(key); // the egg wrote an empty value; Pulsar keeps the game's line instead of removing it
            }
        }

        var file = new JsonObject { ["path"] = path, ["format"] = format, ["mode"] = "patch" };
        if (section is not null)
        {
            file["section"] = section;
        }

        file["set"] = set;
        if (keep.Count > 0)
        {
            file["keepIfEmpty"] = keep;
        }

        return file;
    }

    private static string? Done(JsonNode? node)
    {
        JsonObject? startup = node switch
        {
            JsonObject o => o,
            JsonValue v when Text(v) is { Length: > 0 } text => TryParse(text),
            _ => null,
        };

        return startup?["done"] switch
        {
            JsonArray array => array.Select(Text).FirstOrDefault(t => t is { Length: > 0 }),
            JsonValue value => Text(value) is { Length: > 0 } text ? text : null,
            _ => null,
        };

        static JsonObject? TryParse(string text)
        {
            try
            {
                return JsonNode.Parse(text) as JsonObject;
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }

    /// <summary>Words of a command line, quotes kept together as a shell would without its expansions.</summary>
    private static List<string> Words(string text)
    {
        var words = new List<string>();
        var current = new StringBuilder();
        char? quote = null;
        var any = false;
        foreach (var c in text)
        {
            if (quote is { } q)
            {
                if (c == q)
                {
                    quote = null;
                }
                else
                {
                    current.Append(c);
                }
            }
            else if (c is '"' or '\'')
            {
                quote = c;
                any = true;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (current.Length > 0 || any)
                {
                    words.Add(current.ToString());
                    current.Clear();
                    any = false;
                }
            }
            else
            {
                current.Append(c);
            }
        }

        if (current.Length > 0 || any)
        {
            words.Add(current.ToString());
        }

        return words;
    }

    private static string? PortName(string env)
    {
        if (!env.EndsWith("_PORT", StringComparison.Ordinal) && env != "PORT")
        {
            return null;
        }

        var name = env == "PORT" ? "port" : env[..^"_PORT".Length].ToLowerInvariant();
        name = new string([.. name.Where(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_')]);
        return name.Length is > 0 and <= 32 && char.IsAsciiLetterLower(name[0]) && name != "game" ? name : null;
    }

    private static string VariableKey(string env)
    {
        var parts = env.ToLowerInvariant().Split('_', StringSplitOptions.RemoveEmptyEntries);
        var key = string.Concat(parts.Select((p, i) => i == 0 ? p : char.ToUpperInvariant(p[0]) + p[1..]));
        if (key.Length == 0 || !char.IsAsciiLetter(key[0]))
        {
            key = "v" + key;
        }

        return Clip(key, 64);
    }

    private static string Key(string name)
    {
        var key = new StringBuilder();
        foreach (var c in name.ToLowerInvariant())
        {
            key.Append(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) ? c : '-');
        }

        var text = MultipleDashes().Replace(key.ToString(), "-").Trim('-');
        text = text.Length > 48 ? text[..48].TrimEnd('-') : text;
        return text.Length >= 2 ? text + "-egg" : "imported-egg";
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>
    /// An egg's default as the text Pterodactyl would pass: a string, or a JSON number or boolean written as one (eggs give
    /// <c>1.5</c> as often as <c>"1.5"</c>). Null for anything else, or a number a decimal cannot hold.
    /// </summary>
    private static string? Scalar(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }

        return value.GetValueKind() switch
        {
            System.Text.Json.JsonValueKind.String => Text(value),
            System.Text.Json.JsonValueKind.True => "true",
            System.Text.Json.JsonValueKind.False => "false",
            System.Text.Json.JsonValueKind.Number when decimal.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                => Plain(number),
            _ => null,
        };
    }

    /// <summary>A number without trailing zeros or an exponent: <c>1.50</c> as <c>1.5</c>.</summary>
    private static string Plain(decimal number) => number.ToString("0.############################", CultureInfo.InvariantCulture);

    /// <summary>Text copied from the egg, without control, format or direction characters (a name that reads otherwise), cut to a length.</summary>
    private static string Clip(string text, int length)
    {
        var clean = new string([.. text.Where(c => !char.IsControl(c) && CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.Format)]);
        return clean.Length <= length ? clean : clean[..length];
    }

    private static bool IsSecret(string env, string label, string? description)
    {
        if (SecretName().IsMatch(env) || env.Split('_').Any(s_secretWords.Contains))
        {
            return true;
        }

        return SecretText().IsMatch(label) || description is not null && SecretText().IsMatch(description);
    }

    private static readonly HashSet<string> s_secretWords = new(StringComparer.Ordinal)
    {
        "PW", "PWD", "PASSWD", "RCON", "GSLT", "CRED", "CREDS", "PSK", "PIN", "APIKEY", "WEBHOOK", "CODE", "ACC", "LOGIN",
    };

    private static string OneLine(string text) => WhiteSpaceRun().Replace(text, " ").Trim();

    [GeneratedRegex(@"^[A-Z][A-Z0-9_]{0,63}$", RegexOptions.None, 1000)]
    private static partial Regex EnvName();

    [GeneratedRegex(@"PASS|PWD|TOKEN|SECRET|GSLT|APIKEY|WEBHOOK|(^|_)KEY($|_)|AUTH", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex SecretName();

    [GeneratedRegex(@"password|passphrase|token|secret|api ?key|webhook|gslt|login", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex SecretText();

    [GeneratedRegex(@"pass|pwd|token|secret|rcon", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex CredentialWord();

    [GeneratedRegex(@"\$\(|`|&&|\|\||[|;<>]|\$\{|\$[A-Za-z_]|\\", RegexOptions.None, 1000)]
    private static partial Regex ShellSyntax();

    [GeneratedRegex(@"\+app_update\s+(\d{1,8})\b", RegexOptions.None, 1000)]
    private static partial Regex AppUpdate();

    [GeneratedRegex(@"\{\{([^{}]{1,120})\}\}", RegexOptions.None, 1000)]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"^(?:[^{]|\{(?!\{)|\{\{(?:port|var)\.[A-Za-z0-9_.]+\}\})*$", RegexOptions.None, 1000)]
    private static partial Regex PulsarPlaceholdersOnly();

    [GeneratedRegex("\"[^\"]*\"|'[^']*'", RegexOptions.None, 1000)]
    private static partial Regex QuotedText();

    [GeneratedRegex(@"\$\{([A-Z][A-Z0-9_]{0,63})\}|\$([A-Z][A-Z0-9_]{0,63})\b", RegexOptions.None, 1000)]
    private static partial Regex EnvReference();

    [GeneratedRegex(@"^\{\{\s*([A-Z0-9_]*(?:ARGS|ARGUMENTS|FLAGS|PARAMS|PARAMETERS)[A-Z0-9_]*)\s*\}\}$", RegexOptions.None, 1000)]
    private static partial Regex ExtraArgumentsWord();

    [GeneratedRegex(@"^[A-Za-z0-9_.-]{1,64}$", RegexOptions.None, 1000)]
    private static partial Regex OptionValue();

    [GeneratedRegex(@"^[+-]?[0-9]+$", RegexOptions.None, 1000)]
    private static partial Regex WholeNumber();

    [GeneratedRegex(@"^[+-]?[0-9]+(\.[0-9]+)?$", RegexOptions.None, 1000)]
    private static partial Regex DecimalNumber();

    /// <summary>Every way a listed value is read as a number (".5", "-.5", "5."): each is compared exactly as written.</summary>
    [GeneratedRegex(@"\A[+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)\z", RegexOptions.None, 1000)]
    private static partial Regex ListedNumber();

    [GeneratedRegex("-{2,}", RegexOptions.None, 1000)]
    private static partial Regex MultipleDashes();

    [GeneratedRegex(@"\s+", RegexOptions.None, 1000)]
    private static partial Regex WhiteSpaceRun();
}
