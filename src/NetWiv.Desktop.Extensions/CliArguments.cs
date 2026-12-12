namespace NetWiv.Desktop.Extensions;

public sealed record CliOption(string Name, bool TakesValue = false, bool Multiple = false);
public sealed record ParsedArguments(IReadOnlyDictionary<string, IReadOnlyList<string>> Options, IReadOnlyList<string> Positionals)
{
    public IReadOnlyList<string> CommandPath { get; init; } = [];
}
public sealed record CliCommand(string Name, IReadOnlyList<CliOption>? Options = null, IReadOnlyList<CliCommand>? Commands = null);

/// <summary>Explicit long-option schema; preserves argument boundaries and accepts -- as the positional separator.</summary>
public static class CliArguments
{
    public static ParsedArguments ParseCommands(IReadOnlyList<string> arguments, CliCommand root)
    {
        ArgumentNullException.ThrowIfNull(root);
        ValidateCommands(root, new(ReferenceEqualityComparer.Instance), 0);
        var selected = root;
        var commandPath = new List<string>();
        var schema = new List<CliOption>(root.Options ?? []);
        var selectedArguments = new List<string>();
        var positionalsStarted = false;
        for (var index = 0; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            if (argument == "--") { selectedArguments.AddRange(arguments.Skip(index)); break; }
            if (argument.StartsWith("--", StringComparison.Ordinal))
            {
                var split = argument.IndexOf('=');
                var name = argument[2..(split < 0 ? argument.Length : split)];
                var option = schema.SingleOrDefault(candidate => candidate.Name == name) ?? throw new ArgumentException("An unknown command option was supplied.", nameof(arguments));
                selectedArguments.Add(argument);
                if (option.TakesValue && split < 0)
                {
                    if (++index >= arguments.Count || arguments[index].StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException("The command option requires a value.", nameof(arguments));
                    selectedArguments.Add(arguments[index]);
                }
                continue;
            }
            var child = positionalsStarted ? null : selected.Commands?.SingleOrDefault(candidate => candidate.Name == argument);
            if (child is not null)
            {
                selected = child;
                commandPath.Add(child.Name);
                foreach (var option in child.Options ?? [])
                {
                    if (schema.Any(existing => existing.Name == option.Name)) throw new ArgumentException("A subcommand option conflicts with an inherited option.", nameof(root));
                    schema.Add(option);
                }
            }
            else
            {
                if (!positionalsStarted && selected.Commands is { Count: > 0 }) throw new ArgumentException("The subcommand is unknown.", nameof(arguments));
                positionalsStarted = true;
                selectedArguments.Add(argument);
            }
        }
        var result = Parse(selectedArguments, schema);
        return result with { CommandPath = commandPath.AsReadOnly() };
    }
    private static void ValidateCommands(CliCommand command, HashSet<CliCommand> visited, int depth)
    {
        if (depth > 16 || visited.Count == 128 || !visited.Add(command)) throw new ArgumentException("The command schema is cyclic, shared or exceeds its bound.");
        if (string.IsNullOrWhiteSpace(command.Name) || command.Name.StartsWith('-') || command.Name.Any(character => !(char.IsAsciiLetterOrDigit(character) || character == '-')))
            throw new ArgumentException("Command names must be ASCII names.");
        Parse([], command.Options ?? []);
        var children = command.Commands ?? [];
        if (children.Select(child => child.Name).Distinct(StringComparer.Ordinal).Count() != children.Count) throw new ArgumentException("A subcommand is declared twice.");
        foreach (var child in children) ValidateCommands(child, visited, depth + 1);
    }
    public static ParsedArguments Parse(IReadOnlyList<string> arguments, IReadOnlyList<CliOption> options)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(options);
        var schema = new Dictionary<string, CliOption>(StringComparer.Ordinal);
        foreach (var option in options)
        {
            if (string.IsNullOrWhiteSpace(option.Name) || option.Name.StartsWith('-') || option.Name.Any(character => !(char.IsAsciiLetterOrDigit(character) || character == '-')))
                throw new ArgumentException("Option names must be ASCII names without a leading --.", nameof(options));
            if (!schema.TryAdd(option.Name, option)) throw new ArgumentException("The option is declared twice.", nameof(options));
        }
        var values = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var positionals = new List<string>();
        var positionalOnly = false;
        for (var index = 0; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            if (positionalOnly || !argument.StartsWith("--", StringComparison.Ordinal)) { positionals.Add(argument); continue; }
            if (argument == "--") { positionalOnly = true; continue; }
            var split = argument.IndexOf('=');
            var name = argument[2..(split < 0 ? argument.Length : split)];
            if (!schema.TryGetValue(name, out var definition)) throw new ArgumentException("An unknown option was supplied.", nameof(arguments));
            if (values.TryGetValue(name, out var supplied) && !definition.Multiple) throw new ArgumentException("The option cannot be repeated.", nameof(arguments));
            if (supplied is null) { supplied = []; values.Add(name, supplied); }
            if (!definition.TakesValue)
            {
                if (split >= 0) throw new ArgumentException("The flag does not accept a value.", nameof(arguments));
                supplied.Add("true");
            }
            else
            {
                if (split >= 0) supplied.Add(argument[(split + 1)..]);
                else if (++index < arguments.Count && !arguments[index].StartsWith("--", StringComparison.Ordinal)) supplied.Add(arguments[index]);
                else throw new ArgumentException("The option requires a value.", nameof(arguments));
            }
        }
        return new(values.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<string>)pair.Value.AsReadOnly(), StringComparer.Ordinal), positionals.AsReadOnly());
    }
}
