using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Pulsar.Manifests;

/// <summary>
/// What the agent starts: a manifest rendered for one server. Built only by <see cref="LaunchPlanRenderer"/>; the panel
/// never sends a command line or an executable path of its own (docs/architecture/03).
/// </summary>
public sealed record LaunchPlan(
    string Executable,
    string WorkingDirectory,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> Environment,
    ConsoleDefinition Console,
    ReadinessDefinition Readiness,
    StopDefinition Stop)
{
    /// <summary>The server's allocations, one per manifest port it was given.</summary>
    public IReadOnlyList<BoundPort> Ports { get; init; } = [];

    /// <summary>Written before every start (<see cref="ConfigFileWriter"/>).</summary>
    public IReadOnlyList<RenderedConfigFile> ConfigFiles { get; init; } = [];

    /// <summary>Where and how the agent reaches the game's remote console (<c>logfile+rcon</c>).</summary>
    public RconEndpoint? Rcon { get; init; }

    /// <summary>Where and how the agent asks the running game for its name, map and players.</summary>
    public QueryEndpoint? Query { get; init; }

    /// <summary>The lines the installed addons need in the game's files, kept before every start (<see cref="LineEditor"/>).</summary>
    public IReadOnlyList<LineEdit> LineEdits { get; init; } = [];

    /// <summary>Workshop items the agent downloads and lists before every start (<see cref="WorkshopDownload"/>).</summary>
    public IReadOnlyList<RenderedWorkshopDownload> WorkshopDownloads { get; init; } = [];

    /// <summary>Console commands sent once the game is ready (<see cref="ReadyDefinition"/>).</summary>
    public IReadOnlyList<string> ReadyCommands { get; init; } = [];

    /// <summary>
    /// What the console must not show: the values of secret variables, the RCON password and the game database's, of
    /// <see cref="MinimumSecretLength"/> characters or more. The agent masks them in the game's output, since some games
    /// print their command line (Unreal Engine's do) or their settings.
    /// </summary>
    public IReadOnlyList<string> Secrets { get; init; } = [];

    /// <summary>Shorter secrets are not masked: hiding every "ab" would garble ordinary text.</summary>
    public const int MinimumSecretLength = 4;

    /// <summary>Where a .NET program finds its runtime (and <c>DOTNET_ROOT_X64</c>, which 64-bit programs read first).</summary>
    public const string DotnetRootVariable = "DOTNET_ROOT";

    /// <summary>The folder of the server the game takes for its user's (<see cref="RuntimeDefinition.UserProfile"/>); null: its account's.</summary>
    public string? UserProfile { get; init; }

    /// <summary>The server's folders a Linux game loads its own libraries from (<see cref="RuntimeDefinition.LibraryPath"/>).</summary>
    public IReadOnlyList<string> LibraryPath { get; init; } = [];

    /// <summary>Libraries of the server's folder a Linux game loads first: its installed addons' (<see cref="AddonLinuxRun.Preload"/>).</summary>
    public IReadOnlyList<string> Preload { get; init; } = [];

    /// <summary>The executable is a Windows program the Linux agent runs with Wine (<see cref="RuntimeDefinition.Wine"/>).</summary>
    public bool Wine { get; init; }

    /// <summary>The Linux agent starts a virtual display for the game (<see cref="RuntimeDefinition.VirtualDisplay"/>).</summary>
    public bool VirtualDisplay { get; init; }

    /// <summary>The platform the plan was rendered for (<see cref="ManifestValidator.WindowsX64"/> when not said).</summary>
    public string Platform { get; init; } = ManifestValidator.WindowsX64;

    // The default would print every argument and environment value, secrets among them (the RCON and database passwords).
    public override string ToString() => $"LaunchPlan {{ Executable = {Executable}, Arguments = {Arguments.Count} }}";
}

/// <summary>An <c>ip:port</c> pair of a node given to a server (both protocols). <c>0.0.0.0</c> means every interface.</summary>
public sealed record PortAssignment(string IpAddress, int Port)
{
    public const string AnyAddress = "0.0.0.0";

    public bool IsValid => Port is >= 1 and <= 65535 && IPAddress.TryParse(IpAddress, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
        && ip.ToString() == IpAddress;
}

/// <param name="Http">The game listens there with Windows' HTTP Server API (<see cref="PortDefinition.Http"/>).</param>
public sealed record BoundPort(string Name, string IpAddress, int Port, IReadOnlyList<PortProtocol> Protocols, bool Http = false);

/// <param name="Address">Loopback when the game listens on every interface.</param>
/// <param name="Former">
/// The server's earlier RCON passwords, newest first (Pulsar 1.2.0, Satisfactory's API only): a game that keeps its admin
/// password itself is logged into with one of them and given <paramref name="Password"/> instead.
/// </param>
public sealed record RconEndpoint(RconProtocol Protocol, string Address, int Port, string Password, IReadOnlyList<string>? Former = null)
{
    // The password is a credential: never in logs or exception messages.
    public override string ToString() => $"{Protocol} rcon at {Address}:{Port}";
}

/// <param name="Address">
/// <see cref="PortAssignment.AnyAddress"/> when the game listens on every interface: the agent asks where it answers
/// (srcds ignores queries from loopback).
/// </param>
public sealed record QueryEndpoint(QueryProtocol Protocol, string Address, int Port);

/// <summary>One line a configuration file gets; an empty <see cref="Value"/> removes the key.</summary>
public sealed record ConfigEntry(string Key, string Value, bool Secret)
{
    /// <summary>What the value is in a JSON file; every other format writes it as text.</summary>
    public ConfigValueKind Kind { get; init; }

    /// <summary>An empty value is written as an empty string rather than removing the member (JSON files only).</summary>
    public bool WriteEmpty { get; init; }

    /// <summary>
    /// A choice that is a plain word (an enum's value, or what it maps to), which an Unreal Engine struct line takes
    /// without quotes as the game's own files have it (Palworld's <c>DeathPenalty=All</c>); other text is quoted (1.0.8).
    /// </summary>
    public bool Bare { get; init; }

    /// <summary>
    /// For an empty value kept as the file has it: the value Pulsar wrote there before (its own server name, until 1.0.21).
    /// The key goes only while the file still holds that; anything else (the user's own) stays.
    /// </summary>
    public string? Former { get; init; }

    public override string ToString() => Secret ? $"{Key}=***" : $"{Key}={Value}";
}

public enum ConfigValueKind
{
    Text,
    Number,
    Boolean,
}

/// <summary>Workshop items to download before the start, and the game's file that lists them (<see cref="WorkshopDownload"/>).</summary>
/// <param name="Ids">Published file ids, each once, in the variable's order (their load order).</param>
public sealed record RenderedWorkshopDownload(long AppId, IReadOnlyList<ulong> Ids, string ListFile, string Extension)
{
    /// <summary>The most items one server downloads.</summary>
    public const int MaxItems = 128;
}

public sealed record RenderedConfigFile(string Path, ConfigFileFormat Format, ConfigFileMode Mode, IReadOnlyList<ConfigEntry> Entries)
{
    /// <inheritdoc cref="ConfigFileDefinition.Section"/>
    public string? Section { get; init; }

    /// <inheritdoc cref="ConfigFileDefinition.Struct"/>
    public string? Struct { get; init; }

    /// <inheritdoc cref="ConfigFileDefinition.Lists"/>
    public IReadOnlyList<ConfigList> Lists { get; init; } = [];

    /// <inheritdoc cref="ConfigFileDefinition.First"/>
    public IReadOnlyDictionary<string, string> First { get; init; } = new Dictionary<string, string>();
}

/// <summary>A json array of objects and the ids the server's variable lists now, each once (<see cref="ConfigListDefinition"/>).</summary>
public sealed record ConfigList(string ArrayPath, string? Member, IReadOnlyList<string> Ids);

/// <summary>Everything a manifest is rendered with for one server.</summary>
/// <param name="Values">Variable values (defaults fill the gaps); checked again by the renderer, whoever sent them.</param>
/// <param name="Ports">Allocation of each manifest port (optional ports may be missing).</param>
/// <param name="ExtraArguments">Added at the end, one argv element each, when the manifest allows them.</param>
/// <param name="RconPassword">Generated and kept by the agent; required when the manifest has an RCON console.</param>
/// <param name="Directory">The server's absolute folder, known only to the agent; required by {{server.dir}}.</param>
/// <param name="Addons">Keys of the manifest's addons installed on the server.</param>
public sealed record ServerBinding(
    string ShortId,
    IReadOnlyDictionary<string, string?> Values,
    IReadOnlyDictionary<string, PortAssignment>? Ports = null,
    IReadOnlyList<string>? ExtraArguments = null,
    string? RconPassword = null,
    string? Directory = null,
    IReadOnlyList<string>? Addons = null,
    GameDatabaseBinding? Database = null,
    IReadOnlyList<string>? FormerRconPasswords = null)
{
    public override string ToString() => $"ServerBinding {{ ShortId = {ShortId} }}";
}

/// <summary>The panel's database a server was given for its game (Pulsar 1.0.37, <see cref="GameManifest.Database"/>).</summary>
/// <param name="Host">Where the game connects (the host's address for game servers).</param>
public sealed record GameDatabaseBinding(string Host, int Port, string Name, string User, string Password)
{
    // The password is a secret: never print it.
    public override string ToString() => $"GameDatabaseBinding {{ {User}@{Host}:{Port}/{Name} }}";
}

/// <summary>A value that cannot be used for a variable, or a manifest that cannot run on a platform.</summary>
public sealed class LaunchPlanException : Exception
{
    public LaunchPlanException()
        : base("The manifest cannot be rendered.")
    {
    }

    public LaunchPlanException(string message)
        : base(message)
    {
    }

    public LaunchPlanException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Variable values in their canonical text form ("10", "true", "competitive") and their checks.</summary>
public static class VariableValues
{
    /// <summary>The manifest defaults overlaid with <paramref name="values"/>, each checked against its definition.</summary>
    public static IReadOnlyDictionary<string, string?> Resolve(GameManifest manifest, IReadOnlyDictionary<string, string?> values)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(values);
        var definitions = manifest.VariableList.ToDictionary(v => v.Key, StringComparer.Ordinal);
        if (values.Keys.FirstOrDefault(k => !definitions.ContainsKey(k)) is { } unknown)
        {
            throw new LaunchPlanException($"Unknown variable '{unknown}'.");
        }

        var resolved = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var variable in manifest.VariableList)
        {
            var value = values.TryGetValue(variable.Key, out var given) ? given : variable.Default is { } d ? FromJson(d) : null;
            if (Check(variable, value) is { } error)
            {
                throw new LaunchPlanException($"{variable.Key}: {error}");
            }

            // Numbers in their plain form: "+8" after "+maxplayers" would be read as a command of its own.
            if (variable.Type == VariableType.Integer && !string.IsNullOrEmpty(value))
            {
                value = long.Parse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
            }
            else if (variable.Type == VariableType.Number && !string.IsNullOrEmpty(value))
            {
                value = decimal.Parse(value, DecimalStyles, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
            }

            resolved[variable.Key] = value;
        }

        foreach (var variable in manifest.VariableList)
        {
            if (variable.RequiredWhen is { } when && string.IsNullOrEmpty(resolved[variable.Key])
                && string.Equals(resolved.GetValueOrDefault(when.Variable), when.Value, StringComparison.Ordinal))
            {
                throw new LaunchPlanException($"{variable.Key}: A value is required when {definitions[when.Variable].Label} is {Option(definitions[when.Variable], when.Value)}.");
            }
        }

        return resolved;
    }

    private static string Option(VariableDefinition variable, string value) =>
        variable.Options?.FirstOrDefault(o => o.Value == value)?.Label ?? value;

    /// <summary>Null when <paramref name="value"/> is acceptable for <paramref name="variable"/>, otherwise why not.</summary>
    public static string? Check(VariableDefinition variable, string? value)
    {
        ArgumentNullException.ThrowIfNull(variable);
        if (string.IsNullOrEmpty(value))
        {
            return variable.Required ? "A value is required." : null;
        }

        if (value.Any(char.IsControl))
        {
            return "Control characters are not allowed.";
        }

        switch (variable.Type)
        {
            case VariableType.String:
                if (value.Length > (variable.MaxLength ?? 256))
                {
                    return $"At most {variable.MaxLength ?? 256} characters.";
                }

                if (variable.Pattern is not { } pattern)
                {
                    return null;
                }

                try
                {
                    return Regex.IsMatch(value, WholePattern(pattern), RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, ManifestValidator.RegexTimeout)
                        ? null
                        : "Does not match the allowed format.";
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
                {
                    // Refused when the manifest is validated; never an unhandled error for a manifest that skipped it.
                    return "The template's format for this value is not a valid regular expression.";
                }
            case VariableType.Integer:
                return long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
                    && number >= variable.Min && number <= variable.Max
                    ? null
                    : $"An integer between {variable.Min?.ToString(CultureInfo.InvariantCulture)} and {variable.Max?.ToString(CultureInfo.InvariantCulture)}.";
            case VariableType.Number:
                // A plain decimal ("1.5", "-2", "0.25"): no exponent, no thousands separator, at most 6 decimals.
                return value.Length <= 32
                    && decimal.TryParse(value, DecimalStyles, CultureInfo.InvariantCulture, out var number2)
                    && number2.Scale <= 6 && number2 >= variable.Min && number2 <= variable.Max
                    ? null
                    : $"A number between {variable.Min?.ToString(CultureInfo.InvariantCulture)} and {variable.Max?.ToString(CultureInfo.InvariantCulture)}, with up to 6 decimals.";
            case VariableType.Boolean:
                return value is "true" or "false" ? null : "Either true or false.";
            case VariableType.Enum:
                return variable.Options?.Any(o => o.Value == value) == true ? null : "Not one of the options.";
            default:
                return "Unknown variable type.";
        }
    }

    /// <summary>What a number variable's value may look like: a sign and a decimal point, nothing else.</summary>
    private const NumberStyles DecimalStyles = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;

    /// <summary>
    /// A string variable's pattern as it runs: the whole value, anchored or not (a substring match would accept
    /// anything with one matching character). The validator compiles this same text.
    /// </summary>
    internal static string WholePattern(string pattern) => $@"\A(?:{pattern})\z";

    /// <summary>A default value in its canonical text form.</summary>
    public static string? FromJson(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Null => null,
        _ => value.GetRawText(),
    };
}

/// <summary>Renders a manifest's runtime for one server (docs/architecture/04, "Argument templates").</summary>
public static partial class LaunchPlanRenderer
{
    public static LaunchPlan Render(GameManifest manifest, string platform, ServerBinding binding)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(binding);
        if (!manifest.Runtime.TryGetValue(platform, out var runtime))
        {
            throw new LaunchPlanException($"The manifest has no runtime for {platform}.");
        }

        var resolved = VariableValues.Resolve(manifest, binding.Values);
        var definitions = manifest.VariableList.ToDictionary(v => v.Key, StringComparer.Ordinal);
        var ports = BindPorts(manifest, binding.Ports ?? new Dictionary<string, PortAssignment>());
        var rcon = runtime.Console.Rcon is { } rconDefinition
            ? RconEndpointFor(rconDefinition, ports, binding.RconPassword,
                isInternal: manifest.PortList.Any(p => p.Name == rconDefinition.Port && p.Internal)) with
            {
                Former = rconDefinition.Protocol == RconProtocol.Satisfactory ? binding.FormerRconPasswords : null,
            }
            : null;

        string Placeholder(string[] parts) => parts switch
        {
            ["server", "shortId"] => binding.ShortId,
            ["server", "dir"] => binding.Directory ?? throw new LaunchPlanException("The server folder is not known."),
            ["var", var key] => resolved[key] ?? "",
            ["var", var key, var sub] => definitions[key].Options?.FirstOrDefault(o => o.Value == resolved[key])?.Map?.GetValueOrDefault(sub)
                ?? throw new LaunchPlanException($"'{key}' has no value to take '{sub}' from."),
            ["port", var name] => ports.TryGetValue(name, out var port) ? port.Port.ToString(CultureInfo.InvariantCulture) : throw NoAllocation(name),
            ["port", var name, "ip"] => ports.TryGetValue(name, out var port) ? port.IpAddress : throw NoAllocation(name),
            ["rcon", "password"] => rcon?.Password ?? throw new LaunchPlanException("The manifest has no RCON console."),
            _ => throw new LaunchPlanException($"Unsupported placeholder {string.Join('.', parts)}."),
        };

        // A JSON value's type: a lone placeholder gives its own ("{{port.game}}" is a number, "{{var.name}}" a string), a
        // literal true, false or plain number is one; mixed text is a string.
        ConfigValueKind KindOf(string template)
        {
            var placeholders = Placeholders.Parse(template, out _);
            if (placeholders.Count == 0)
            {
                return KindOfChoices([template]);
            }

            if (placeholders.Count > 1 || Placeholders.Strip(template).Length > 0)
            {
                return ConfigValueKind.Text;
            }

            var variable = placeholders[0] is ["var", var key, ..] ? definitions.GetValueOrDefault(key) : null;
            return placeholders[0] switch
            {
                ["port", _] => ConfigValueKind.Number,
                ["var", _] => variable?.Type switch
                {
                    VariableType.Integer or VariableType.Number => ConfigValueKind.Number,
                    VariableType.Boolean => ConfigValueKind.Boolean,
                    VariableType.Enum => KindOfChoices([.. (variable.Options ?? []).Select(o => o.Value)]),
                    _ => ConfigValueKind.Text,
                },
                ["var", _, var sub] => KindOfChoices([.. (variable?.Options ?? []).Select(o => o.Map?.GetValueOrDefault(sub))]),
                _ => ConfigValueKind.Text,
            };
        }

        // A lone placeholder of an enum whose every choice (or what each maps to) is a plain word.
        bool IsWordChoice(string template)
        {
            var placeholders = Placeholders.Parse(template, out _);
            if (placeholders.Count != 1 || Placeholders.Strip(template).Length > 0
                || placeholders[0] is not ["var", var key, ..] || definitions.GetValueOrDefault(key) is not { Type: VariableType.Enum } variable)
            {
                return false;
            }

            var values = placeholders[0] is [_, _, var sub]
                ? (variable.Options ?? []).Select(o => o.Map?.GetValueOrDefault(sub))
                : (variable.Options ?? []).Select(o => (string?)o.Value);
            return values.All(v => v is not null && UnrealWord().IsMatch(v));
        }

        // Values (a choice's, or what they map to) that are all true or false are a boolean, all plain numbers a number.
        static ConfigValueKind KindOfChoices(IReadOnlyList<string?> values) =>
            values.Count == 0 ? ConfigValueKind.Text
            : values.All(v => v is "true" or "false") ? ConfigValueKind.Boolean
            : values.All(v => v is not null && JsonNumber().IsMatch(v)) ? ConfigValueKind.Number
            : ConfigValueKind.Text;

        bool IsSecret(string template) => Placeholders.Parse(template, out _).Any(p => p is ["rcon", "password"]
            || (p is ["var", var key, ..] && definitions.TryGetValue(key, out var variable) && variable.Secret));

        bool Holds(string condition) => condition.Split('.') switch
        {
            ["var", var key] => resolved.GetValueOrDefault(key) is { Length: > 0 } flag && flag != "false",
            ["var", var key, var sub] => definitions[key].Options?.FirstOrDefault(o => o.Value == resolved.GetValueOrDefault(key))?.Map
                ?.GetValueOrDefault(sub) is { Length: > 0 } mapped && mapped != "false",
            ["port", var name] => ports.ContainsKey(name),
            ["set", var key] => resolved.GetValueOrDefault(key) is { Length: > 0 }, // ready commands: any value, false too
            _ => false,
        };

        var readyCommands = new List<string>();
        void AddCommands(IReadOnlyList<ArgumentTemplate> templates)
        {
            foreach (var template in templates)
            {
                switch (template)
                {
                    case ArgumentText text:
                        var command = Placeholders.Replace(text.Text, Placeholder);
                        // The validator lets only choices and numbers in; a broken value still never reaches the console.
                        readyCommands.Add(command.Length <= ReadyDefinition.MaxLength && !command.Any(char.IsControl)
                            ? command : throw new LaunchPlanException("A ready command is too long or has a control character."));
                        break;
                    case ArgumentCondition condition when Holds(condition.If):
                        AddCommands(condition.Then);
                        break;
                    case ArgumentCondition condition when condition.Else is { } otherwise:
                        AddCommands(otherwise);
                        break;
                }
            }
        }

        AddCommands(manifest.Ready?.Commands ?? []);

        var reserved = ReservedArgumentNames(runtime.ArgumentList);
        var commands = IsCommandLine(runtime, reserved);
        var unrealIni = manifest.ConfigFileList.Any(f => f.Format == ConfigFileFormat.UnrealIni);
        var arguments = new List<string>();
        void Add(IReadOnlyList<ArgumentTemplate> templates)
        {
            foreach (var template in templates)
            {
                switch (template)
                {
                    case ArgumentText text:
                        var values = new List<(int Start, int End, bool Secret)>();
                        var argument = Placeholders.Replace(text.Text, Placeholder, (parts, start, end) =>
                        {
                            if (parts is ["var", var key] && definitions[key].Type == VariableType.String)
                            {
                                values.Add((start, end, definitions[key].Secret));
                            }
                        });
                        foreach (var (start, end, secret) in values)
                        {
                            CheckArgumentValue(argument, start, end, secret, commands);
                        }

                        arguments.Add(argument);
                        break;
                    case ArgumentCondition condition:
                        if (Holds(condition.If))
                        {
                            Add(condition.Then);
                        }
                        else if (condition.Else is { } otherwise)
                        {
                            Add(otherwise);
                        }

                        break;
                }
            }
        }

        Add(runtime.ArgumentList);
        foreach (var extra in binding.ExtraArguments ?? [])
        {
            if (!runtime.AllowExtraArguments)
            {
                throw new LaunchPlanException("This game does not allow extra arguments.");
            }

            if (extra.Length is 0 or > 512 || extra.Any(char.IsControl))
            {
                throw new LaunchPlanException("Extra arguments are single lines of 1 to 512 characters.");
            }

            CheckExtraArgument(extra, runtime, reserved, commands, unrealIni);
            arguments.Add(extra);
        }

        if (commands && binding.ExtraArguments is { Count: > 0 } extras)
        {
            CheckCommandsAfterPlus(string.Join(' ', extras), runtime, reserved);
        }

        var environment = (runtime.Environment ?? new Dictionary<string, string>())
            .ToDictionary(e => e.Key, e => Placeholders.Replace(e.Value, Placeholder), StringComparer.OrdinalIgnoreCase);

        // On Linux, an installed addon's own loader (BepInEx's doorstop): its variables after the runtime's, its libraries preloaded.
        var addonRuns = platform == ManifestValidator.LinuxX64
            ? manifest.AddonList.Where(a => binding.Addons?.Contains(a.Key) == true && a.Linux is not null).Select(a => a.Linux!).ToList()
            : [];
        foreach (var (variable, value) in addonRuns.SelectMany(r => r.Environment ?? new Dictionary<string, string>()))
        {
            environment[variable] = value;
        }

        // The .NET runtime the install put in the server's folder (Pulsar 1.0.12): the game's .NET programs run on it, not
        // on what the node has installed. Only the agent sets these: a manifest's environment cannot name DOTNET_ variables.
        if ((manifest.Install?.Steps ?? []).OfType<DotnetRuntimeStep>().Any())
        {
            var root = $"{binding.Directory ?? throw new LaunchPlanException("The server folder is not known.")}/{DotnetRuntimeStep.Folder}";
            environment[LaunchPlan.DotnetRootVariable] = root;
            environment[LaunchPlan.DotnetRootVariable + "_X64"] = root;
        }

        // The game's database (Pulsar 1.0.37), when the server was given one: its variables, set last (the runtime's own
        // environment names none of them).
        var database = manifest.Database is not null ? binding.Database : null;
        if (database is not null)
        {
            foreach (var (variable, template) in manifest.Database!.Environment)
            {
                environment[variable] = Placeholders.Replace(template, parts => parts switch
                {
                    ["database", "host"] => database.Host,
                    ["database", "port"] => database.Port.ToString(CultureInfo.InvariantCulture),
                    ["database", "name"] => database.Name,
                    ["database", "user"] => database.User,
                    ["database", "password"] => database.Password,
                    _ => throw new LaunchPlanException($"database.environment.{variable}: unknown placeholder."),
                });
            }
        }

        // A value made of options all left empty is empty, whatever text goes around them (Squad's quotes around its name).
        string Setting(string template) =>
            Placeholders.Parse(template, out _) is { Count: > 0 } used && used.All(p => p is ["var", var key] && string.IsNullOrEmpty(resolved[key]))
                ? ""
                : Placeholders.Replace(template, Placeholder);

        // The server name Pulsar gave this game before 1.0.21, while it is left empty now: its line goes only while it holds it.
        var former = FormerServerNames.Of(manifest.Key) is { } name && string.IsNullOrEmpty(resolved.GetValueOrDefault(name.Variable)) ? name : ((string Variable, string Value)?)null;
        string? Former(string template) =>
            former is { } name && Placeholders.Parse(template, out _).Any(p => p is ["var", var key] && key == name.Variable)
                ? Placeholders.Replace(template, p => p is ["var", var key] && key == name.Variable ? name.Value : Placeholder(p))
                : null;

        // A key kept when empty (an option left unset) is not written at all: its line stays as the file has it.
        // A path's variables (1.1.0, Space Engineers' world) each fill one name: no separator, no way up or out.
        // The whole path filled in is then checked as the file manager checks one, and never in Pulsar's own folder.
        string PathOf(string template)
        {
            if (Placeholders.Parse(template, out _).Count == 0)
            {
                return template;
            }

            var path = Placeholders.Replace(template, p =>
                Placeholder(p) is { Length: > 0 and <= 128 } name && name.IndexOfAny(['/', '\\', ':']) < 0 && name.Trim('.', ' ').Length > 0 && name == name.Trim()
                    ? name
                    : throw new LaunchPlanException($"{template}: a variable in it is not one name of a folder or file."));
            return path.Length <= 260 && (ManifestValidator.RelativePathError(path) ?? ManifestValidator.PulsarFolderError(path)) is null
                ? path
                : throw new LaunchPlanException($"{template}: a variable in it is not one name of a folder or file.");
        }

        var configFiles = manifest.ConfigFileList.Where(file => file.WrittenOn(platform)).Select(file => new RenderedConfigFile(PathOf(file.Path), file.Format, file.Mode,
        [
            .. file.Set.Where(entry => file.KeepIfEmpty?.Contains(entry.Key, StringComparer.OrdinalIgnoreCase) != true
                    || Setting(entry.Value).Length > 0 || Former(entry.Value) is not null)
                .Select(entry =>
            {
                var value = Setting(entry.Value);
                var secret = IsSecret(entry.Value);
                if (ConfigFileWriter.ValueError(file.Format, value) is { } error)
                {
                    throw new LaunchPlanException(secret ? $"{file.Path} {entry.Key}: {error}" : $"{file.Path} {entry.Key}: {error} ('{value}')");
                }

                return new ConfigEntry(entry.Key, value, secret)
                {
                    Kind = file.Format is ConfigFileFormat.Json or ConfigFileFormat.Lua ? KindOf(entry.Value) : ConfigValueKind.Text,
                    WriteEmpty = file.WriteIfEmpty?.Contains(entry.Key, StringComparer.Ordinal) == true,
                    Bare = file.Format == ConfigFileFormat.UnrealIni && file.Struct is not null && IsWordChoice(entry.Value),
                    Former = value.Length == 0 ? Former(entry.Value) : null,
                };
            }),
        ])
        {
            Section = file.Section,
            Struct = file.Struct,
            First = file.First ?? new Dictionary<string, string>(),
            Lists = [.. (file.Lists ?? new Dictionary<string, ConfigListDefinition>()).Select(list =>
            {
                var ids = (resolved[list.Value.Variable] ?? "").Split(definitions[list.Value.Variable].ListSeparator ?? ",",
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (ids.Select(id => ConfigFileWriter.ValueError(file.Format, id)).FirstOrDefault(e => e is not null) is { } error)
                {
                    throw new LaunchPlanException($"{file.Path} {list.Key}: {error}");
                }

                return new ConfigList(list.Key, list.Value.Key, ids);
            })],
        }).ToList();

        return new LaunchPlan(runtime.Executable, runtime.WorkingDirectory ?? "", arguments, environment, runtime.Console, manifest.Readiness, runtime.Stop ?? manifest.Stop)
        {
            // Internal ports (a console only the agent uses) are never opened in the firewall.
            Ports = [.. manifest.PortList.Where(p => ports.ContainsKey(p.Name) && !p.Internal).Select(p => new BoundPort(p.Name, ports[p.Name].IpAddress, ports[p.Name].Port, p.Protocols, p.Http))],
            ConfigFiles = configFiles,
            Rcon = rcon,
            Query = manifest.Query is { } query ? QueryEndpointFor(query, ports) : null,
            LineEdits = [.. manifest.AddonList.Where(a => binding.Addons?.Contains(a.Key) == true).SelectMany(a => a.LineEditList)],
            WorkshopDownloads = [.. manifest.VariableList.Where(v => v.Workshop?.Download is not null).Select(v =>
            {
                var ids = new List<ulong>();
                foreach (var text in (resolved.GetValueOrDefault(v.Key) ?? "").Split(v.Workshop!.Separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    // Digits only: each id goes on SteamCMD's command line.
                    if (text.Length > 20 || !text.All(char.IsAsciiDigit) || !ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id == 0)
                    {
                        throw new LaunchPlanException($"{v.Key}: '{text}' is not a Workshop item's id.");
                    }

                    if (!ids.Contains(id))
                    {
                        ids.Add(id);
                    }
                }

                return ids.Count <= RenderedWorkshopDownload.MaxItems
                    ? new RenderedWorkshopDownload(v.Workshop.AppId, ids, v.Workshop.Download!.ListFile, v.Workshop.Download.Extension)
                    : throw new LaunchPlanException($"{v.Key}: at most {RenderedWorkshopDownload.MaxItems} Workshop items.");
            })],
            ReadyCommands = readyCommands,
            UserProfile = runtime.UserProfile,
            LibraryPath = runtime.LibraryPath ?? [],
            Preload = [.. addonRuns.SelectMany(r => r.PreloadList).Distinct(StringComparer.Ordinal)],
            Wine = runtime.Wine,
            VirtualDisplay = runtime.VirtualDisplay,
            Platform = platform,
            Secrets = [.. manifest.VariableList.Where(v => v.Secret).Select(v => resolved.GetValueOrDefault(v.Key)).Append(rcon?.Password)
                .Append(database?.Password).OfType<string>().Where(s => s.Length >= LaunchPlan.MinimumSecretLength).Distinct(StringComparer.Ordinal)],
        };
    }

    /// <summary>Whether <paramref name="binding"/> renders, without the agent's own RCON password (the panel's check).</summary>
    public static string? Check(GameManifest manifest, string platform, ServerBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        try
        {
            // The panel checks without the agent's secrets and paths: stand-ins take their place.
            _ = Render(manifest, platform, binding with
            {
                RconPassword = binding.RconPassword ?? new string('x', 32),
                Directory = binding.Directory ?? "C:/Pulsar/servers/" + binding.ShortId,
            });
            return null;
        }
        catch (LaunchPlanException ex)
        {
            return ex.Message;
        }
    }

    private static Dictionary<string, PortAssignment> BindPorts(GameManifest manifest, IReadOnlyDictionary<string, PortAssignment> given)
    {
        var definitions = manifest.PortList.ToDictionary(p => p.Name, StringComparer.Ordinal);
        if (given.Keys.FirstOrDefault(k => !definitions.ContainsKey(k)) is { } unknown)
        {
            throw new LaunchPlanException($"Unknown port '{unknown}'.");
        }

        if (definitions.Values.FirstOrDefault(p => p.Required && !given.ContainsKey(p.Name)) is { } missing)
        {
            throw NoAllocation(missing.Name);
        }

        if (given.FirstOrDefault(p => !p.Value.IsValid) is { Key: not null } invalid)
        {
            throw new LaunchPlanException($"Port '{invalid.Key}' has an invalid allocation.");
        }

        if (given.Values.GroupBy(p => p.Port).Any(g => g.Count() > 1))
        {
            throw new LaunchPlanException("Two ports of the server have the same port number.");
        }

        foreach (var (name, assignment) in given)
        {
            if (definitions[name].Follows is { } follow
                && (!given.TryGetValue(follow.Port, out var followed) || followed.IpAddress != assignment.IpAddress || assignment.Port != followed.Port + follow.Offset))
            {
                throw new LaunchPlanException($"Port '{name}' must be port '{follow.Port}' + {follow.Offset} on the same address.");
            }
        }

        return given.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
    }

    private static QueryEndpoint QueryEndpointFor(QueryDefinition definition, Dictionary<string, PortAssignment> ports)
    {
        if (!ports.TryGetValue(definition.Port, out var port))
        {
            throw NoAllocation(definition.Port);
        }

        return new QueryEndpoint(definition.Protocol, port.IpAddress, port.Port);
    }

    private static RconEndpoint RconEndpointFor(RconDefinition definition, Dictionary<string, PortAssignment> ports, string? password, bool isInternal)
    {
        if (string.IsNullOrEmpty(password))
        {
            throw new LaunchPlanException("The RCON password is missing.");
        }

        if (!ports.TryGetValue(definition.Port, out var port))
        {
            throw NoAllocation(definition.Port);
        }

        // A port only the agent uses, on the node (PortDefinition.Internal), is reached there: its game listens on every
        // address or on this one alone (Squad, V Rising, Soulmask and Insurgency keep their RCON to 127.0.0.1), whatever
        // address the allocation that reserves its number has.
        var address = isInternal || port.IpAddress == PortAssignment.AnyAddress ? IPAddress.Loopback.ToString() : port.IpAddress;
        return new RconEndpoint(definition.Protocol, address, port.Port, password);
    }

    // The manifest's own switches and commands ("-port", "+rcon_password"…): extra arguments come after them and would win.
    private static HashSet<string> ReservedArgumentNames(IReadOnlyList<ArgumentTemplate> templates)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var template in templates)
        {
            switch (template)
            {
                case ArgumentText { Text: ['-' or '+', ..] text } when !ArgumentName(text).Contains("{{", StringComparison.Ordinal):
                    names.Add(ArgumentName(text));
                    break;
                case ArgumentText text:
                    // URL options ("Map?listen?SessionName=…?Port=…"), as Unreal Engine games take their settings.
                    names.UnionWith(UrlOptionKeys(text.Text).Where(k => !k.Contains("{{", StringComparison.Ordinal)).Select(k => $"?{k}"));
                    break;
                case ArgumentCondition condition:
                    names.UnionWith(ReservedArgumentNames(condition.Then));
                    names.UnionWith(ReservedArgumentNames(condition.Else ?? []));
                    break;
            }
        }

        return names;
    }

    /// <summary>
    /// An extra argument may not set what the manifest sets, nor a sensitive setting (it would be kept in clear in the
    /// server's settings). On command lines (Source) ';' would start another command. Pulsar's RCON is off limits on every
    /// console with RCON (1.2.0): a switch, a bare <c>NAME=value</c> word (Unreal's <c>RCONPORT=</c>) or a URL option naming
    /// it would move or reopen the game's console (another port squatted, a password the user chose); and for a game whose
    /// settings Pulsar patches in Unreal ini files, Unreal's own overrides of those files (<c>-ini:</c>, <c>-iniFile=</c>).
    /// </summary>
    private static void CheckExtraArgument(string extra, RuntimeDefinition runtime, HashSet<string> reserved, bool commands, bool unrealIni)
    {
        var rcon = commands || runtime.Console.Rcon is not null;
        if (commands && extra.Contains(';', StringComparison.Ordinal))
        {
            throw new LaunchPlanException($"The extra argument '{extra}' has a ';', which starts another command.");
        }

        // The manifest's switches however they are spelt, as the game may take any spelling for its own.
        var switches = reserved.Where(n => n is ['-' or '+', ..]).Select(SwitchName).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Every word: one argument may still be split at spaces by the game.
        foreach (var word in extra.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (word is not ['-' or '+' or '/', ..])
            {
                if (rcon && word.Split('=', '?')[0].Contains("rcon", StringComparison.OrdinalIgnoreCase) && word.Contains('='))
                {
                    throw new LaunchPlanException($"The extra argument '{ArgumentName(word)}' is set by Pulsar or by the game's settings.");
                }

                continue;
            }

            var name = ArgumentName(word);
            var setting = SwitchName(word);
            if (unrealIni && (setting.Equals("ini", StringComparison.OrdinalIgnoreCase) || setting.StartsWith("inifile", StringComparison.OrdinalIgnoreCase)))
            {
                throw new LaunchPlanException($"The extra argument '{name}' would override the game's settings files, which Pulsar patches.");
            }

            if (switches.Contains(setting) || IsSensitive(setting, runtime, rcon))
            {
                throw new LaunchPlanException($"The extra argument '{name}' is set by Pulsar or by the game's settings.");
            }
        }

        // The URL options in a word ("?Port=7778", "Map?ServerAdminPassword=x") are settings like any other.
        foreach (var key in extra.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).SelectMany(UrlOptionKeys))
        {
            if (reserved.Contains($"?{key}") || IsSensitive(key, runtime, rcon))
            {
                throw new LaunchPlanException($"The extra argument option '?{key}' is set by Pulsar or by the game's settings.");
            }
        }
    }

    /// <summary>
    /// On a console of commands, the command after every '+' of the extra arguments, all of them read as one line: the
    /// engine's command line may start one at a '+' inside a word ("x+rcon_password known") or before a space ("+ map x").
    /// </summary>
    private static void CheckCommandsAfterPlus(string extras, RuntimeDefinition runtime, HashSet<string> reserved)
    {
        var switches = reserved.Where(n => n is ['-' or '+', ..]).Select(SwitchName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var plus = extras.IndexOf('+', StringComparison.Ordinal); plus >= 0; plus = extras.IndexOf('+', plus + 1))
        {
            var start = plus + 1;
            while (start < extras.Length && (char.IsWhiteSpace(extras[start]) || extras[start] == '+'))
            {
                start++;
            }

            var end = start;
            while (end < extras.Length && !char.IsWhiteSpace(extras[end]) && extras[end] != '+')
            {
                end++;
            }

            if (end > start && "+" + extras[start..end] is var command && (switches.Contains(SwitchName(command)) || IsSensitive(SwitchName(command), runtime, true)))
            {
                throw new LaunchPlanException($"The extra argument '{ArgumentName(command)}' is set by Pulsar or by the game's settings.");
            }
        }
    }

    /// <summary>
    /// A switch's name without how it is written ("-port", "--port", "+port" and "/port" are "port"): many engines take one
    /// spelling for another, so an extra argument cannot set the manifest's own switch by spelling it differently.
    /// </summary>
    /// <remarks>
    /// The name ends at the first character that is no letter, digit, '_', '.' or '-': engines end a word there too (a quote,
    /// a bracket, a colon), so "-port'27099" sets "port" as "-port 27099" does.
    /// </remarks>
    private static string SwitchName(string word)
    {
        var name = ArgumentName(word).TrimStart('-', '+', '/');
        var end = 0;
        while (end < name.Length && (char.IsAsciiLetterOrDigit(name[end]) || name[end] is '_' or '.' or '-'))
        {
            end++;
        }

        return name[..end];
    }

    private static bool IsSensitive(string setting, RuntimeDefinition runtime, bool commands) =>
        (runtime.Console.SensitiveCommandPrefixes ?? []).Any(p => setting.StartsWith(p, StringComparison.OrdinalIgnoreCase))
        || (commands && setting.Contains("rcon", StringComparison.OrdinalIgnoreCase));

    /// <summary>The names of the <c>?Name=value</c> options of a word (also <c>&amp;</c>-separated); what comes before the first '?' is not one.</summary>
    private static IEnumerable<string> UrlOptionKeys(string word) =>
        word.Split('?', '&').Skip(1).Select(option => option.Split('=')[0].Trim()).Where(key => key.Length > 0);

    /// <summary>
    /// Source-like command lines ('+' arguments are console commands, as on RCON consoles): ';' starts another command
    /// there, a '"' ends the quoted text, and RCON is Pulsar's.
    /// </summary>
    private static bool IsCommandLine(RuntimeDefinition runtime, HashSet<string> reserved) =>
        runtime.Console.Mode == ManifestConsoleMode.LogfileRcon || reserved.Any(n => n.StartsWith('+'));

    // "-port=27015" and "-port 27015" set the same thing: the name is what comes before '=' or a space.
    private static string ArgumentName(string text) => text.Split(' ', '=')[0];

    private static LaunchPlanException NoAllocation(string port) => new($"Port '{port}' has no allocation.");

    /// <summary>
    /// A string value placed in an argument never becomes a flag or a Source console command (docs/architecture/04),
    /// whatever pattern the manifest declared: it is one argument, but a game may split it at spaces, so no word of it
    /// may read as one either ('-' or '+' before a letter; "EU - 24/7" and "+1" stay text), with the template's text
    /// after it ("x -" before "?Port=7777"); on command lines it has no ';' or '"' either.
    /// </summary>
    /// <param name="argument">The rendered argument; the value is <c>argument[start..end]</c>.</param>
    private static void CheckArgumentValue(string argument, int start, int end, bool secret, bool commands)
    {
        var value = argument[start..end];
        if (value.Length > 0 && (char.IsWhiteSpace(value[0]) || value[0] is '-' or '+'))
        {
            throw new LaunchPlanException(secret
                ? "An argument value cannot start with '-', '+' or whitespace."
                : $"An argument value cannot start with '-', '+' or whitespace: '{value}'.");
        }

        if (commands && value.AsSpan().IndexOfAny(';', '"') >= 0)
        {
            throw new LaunchPlanException(secret
                ? "An argument value of this game cannot have a ';' or a '\"': it would start another console command."
                : $"An argument value of this game cannot have a ';' or a '\"': it would start another console command: '{value}'.");
        }

        // In a word of URL options ("Map?MaxPlayers=10", "SessionName={{name}}?Port=7777"), a '?' or '&' of the value would add
        // options, its own or ones the template sets (1.2.0): the game reads the word, not where Pulsar put the value.
        if (value.AsSpan().IndexOfAny('?', '&') >= 0 && (argument.AsSpan(0, start).Contains('?') || argument.AsSpan(end).Contains('?')))
        {
            throw new LaunchPlanException(secret
                ? "An argument value placed among '?' options cannot have a '?' or a '&': it would add options."
                : $"An argument value placed among '?' options cannot have a '?' or a '&': it would add options: '{value}'.");
        }

        // Up to the first character after the value: a word the value's last space starts in the template's text counts.
        for (var i = start + 1; i <= end && i < argument.Length - 1; i++)
        {
            if (argument[i] is '-' or '+' && char.IsWhiteSpace(argument[i - 1]) && !char.IsWhiteSpace(argument[i + 1]) && !char.IsAsciiDigit(argument[i + 1]))
            {
                throw new LaunchPlanException(secret
                    ? "No word of an argument value can start with '-' or '+'."
                    : $"No word of an argument value can start with '-' or '+': '{value}'.");
            }
        }
    }

    /// <summary>A plain JSON number: an optional minus, no leading zeros, up to 6 decimals.</summary>
    [GeneratedRegex(@"^-?(0|[1-9][0-9]{0,17})(\.[0-9]{1,6})?\z", RegexOptions.CultureInvariant)]
    private static partial Regex JsonNumber();

    /// <summary>A word Unreal reads as an enum's value without quotes: a letter, then letters, digits or underscores.</summary>
    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]{0,63}\z", RegexOptions.CultureInvariant)]
    internal static partial Regex UnrealWord();
}

/// <summary>
/// The server names Pulsar's bundled games had by default until 1.0.21 ("Pulsar CS:S"), when the name became empty unless
/// the user sets one. Left empty, a game's files lose that name, and keep any other.
/// </summary>
public static class FormerServerNames
{
    private static readonly Dictionary<string, (string Variable, string Value)> s_names = new(StringComparer.Ordinal)
    {
        ["7dtd"] = ("serverName", "Pulsar 7 Days to Die"),
        ["conan-exiles"] = ("name", "Pulsar Conan Exiles"),
        ["cs16"] = ("hostname", "Pulsar CS 1.6"),
        ["cs2"] = ("hostname", "Pulsar CS2"),
        ["css"] = ("hostname", "Pulsar CS:S"),
        ["dst"] = ("name", "Pulsar Don't Starve Together"),
        ["enshrouded"] = ("name", "Pulsar Enshrouded"),
        ["hl2dm"] = ("hostname", "Pulsar HL2:DM"),
        ["hldm"] = ("hostname", "Pulsar HL Deathmatch"),
        ["kf2"] = ("name", "Pulsar Killing Floor 2"),
        ["l4d2"] = ("hostname", "Pulsar L4D2"),
        ["minecraft-bedrock"] = ("serverName", "Pulsar Bedrock"),
        ["palworld"] = ("name", "Pulsar Palworld"),
        ["project-zomboid"] = ("publicName", "Pulsar Project Zomboid"),
        ["pvkii"] = ("hostname", "Pulsar PVKII"),
        ["scpsl"] = ("serverName", "Pulsar SCP SL"),
        ["sotf"] = ("name", "Pulsar Sons of the Forest"),
        ["space-engineers"] = ("name", "Pulsar Space Engineers"),
        ["squad"] = ("name", "Pulsar Squad"),
        ["terraria"] = ("name", "Pulsar Terraria"),
        ["tf2"] = ("hostname", "Pulsar TF2"),
        ["unturned"] = ("name", "Pulsar Unturned"),
    };

    public static (string Variable, string Value)? Of(string game) => s_names.TryGetValue(game, out var name) ? name : null;
}
