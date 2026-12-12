namespace NetWiv.Toolchain;

internal static class UnixNativeLinkerArguments
{
    internal static string[] Rewrite(IReadOnlyList<string> arguments, IEnumerable<string> nativeLibraries)
    {
        var libraries = new HashSet<string>(nativeLibraries, StringComparer.Ordinal);
        return arguments.Select(argument => libraries.Contains(argument) ? Quote(argument) : argument).ToArray();
    }

    internal static string Quote(string argument) => "'" + argument.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";

    internal static string EscapeMsBuild(string value) => string.Concat(value.Select(character => character switch
    {
        '%' => "%25", '$' => "%24", '@' => "%40", '(' => "%28", ')' => "%29",
        ';' => "%3B", '\'' => "%27", '*' => "%2A", '?' => "%3F", '\\' => "%5C", _ => character.ToString()
    }));
}
