using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace NetWiv.Toolchain;

/// <summary>Read-only stdio tools. Never evaluate projects, load app assemblies or run build hooks.</summary>
internal static class ProjectTools
{
    private const string ProjectSchema = """{"type":"object","properties":{"directory":{"type":"string","description":"Subdirectory of the selected root"}},"additionalProperties":false}""";
    private static readonly string[] Guides = ["toolchain", "endpoints", "bindings"];

    internal static async Task RunAsync(string root, CancellationToken cancellation)
    {
        if (!Directory.Exists(root)) throw new ArgumentException("The selected MCP directory does not exist.");
        await using var server = McpServer.Create(new StdioServerTransport("netwiv"), new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "netwiv", Version = ToolchainCli.CurrentPackageVersion },
            Handlers = new McpServerHandlers
            {
                ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = [
                    Describe("netwiv_project_info", "Read the selected application's static configuration.", ProjectSchema),
                    Describe("netwiv_commands", "Read the generated endpoint and event schema from a previous build.", ProjectSchema),
                    Describe("netwiv_capabilities", "Inspect permissions.json authoring rules, without inferring runtime grants.", ProjectSchema),
                    Describe("netwiv_docs_search", "Search bundled desktop guides.",
                        """{"type":"object","properties":{"query":{"type":"string"}},"required":["query"]}"""),
                    Describe("netwiv_docs_read", "Read a bundled guide, or omit name to list guides.",
                        """{"type":"object","properties":{"name":{"type":"string"}}}""")
                ] }),
                CallToolHandler = (request, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    var args = request.Params?.Arguments;
                    string? Get(string key) => args is not null && args.TryGetValue(key, out var arg) ? arg.GetString() : null;
                    try
                    {
                        var text = request.Params?.Name switch
                        {
                            "netwiv_docs_read" => Get("name") is { } name ? Guide(name) : string.Join('\n', Guides),
                            "netwiv_docs_search" => Search(Get("query")),
                            var tool => ReadProject(root, Get("directory"), tool)
                        };
                        return ValueTask.FromResult(Result(text, false));
                    }
                    catch (Exception e) when (e is ArgumentException or InvalidDataException or InvalidOperationException
                        or IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
                    {
                        return ValueTask.FromResult(Result("Check the selected project, tool arguments and generated contract.", true));
                    }
                }
            }
        });
        await server.RunAsync(cancellation).ConfigureAwait(false);
    }

    private static Tool Describe(string name, string description, string schema) => new()
    {
        Name = name, Description = description, InputSchema = JsonElement.Parse(schema),
        Annotations = new ToolAnnotations { ReadOnlyHint = true, OpenWorldHint = false }
    };

    private static CallToolResult Result(string text, bool error) => new()
    {
        IsError = error, Content = [new TextContentBlock { Text = text.Length <= 60_000 ? text : text[..60_000] + "\n[Truncated]" }]
    };

    private static string Guide(string name)
    {
        if (!Guides.Contains(name)) throw new ArgumentException("Unknown guide.");
        using var stream = typeof(ProjectTools).Assembly.GetManifestResourceStream("guide." + name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string Search(string? query)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        var matches = Guides.SelectMany(name => Guide(name).Split('\n')
            .Where(line => line.Contains(query, StringComparison.OrdinalIgnoreCase)).Select(line => name + ": " + line.Trim()));
        return string.Join('\n', matches.Take(20));
    }

    internal static string ReadProject(string root, string? directory, string? tool)
    {
        var app = directory is null or "." ? root : DesktopConfiguration.ResolveChild(root, directory);
        var config = DesktopConfiguration.Load(app);
        if (tool == "netwiv_project_info")
            return $"NetWiv {ToolchainCli.CurrentPackageVersion}\n{config.Application.Identifier} {config.Application.Version}\nProject: {config.Project}\nAssets: {config.AssetsDirectory}";
        if (tool == "netwiv_capabilities")
        {
            var path = DesktopConfiguration.ResolveChild(app, "permissions.json");
            return File.Exists(path) ? PermissionCommands.Inspect(File.ReadAllText(path))
                : "No permissions.json. Explicit application registrations determine runtime grants.";
        }
        if (tool != "netwiv_commands") throw new ArgumentException("Unknown project tool.");
        if (config.FrontendContractDirectory is { } output)
            return ReadContract(DesktopConfiguration.ResolveChild(app, Path.Combine(output, "endpoints.schema.json")));

        var obj = DesktopConfiguration.ResolveChild(app, Path.Combine(Path.GetDirectoryName(config.Project) ?? "", "obj"));
        var files = Directory.EnumerateFiles(obj, "endpoints.schema.json", new EnumerationOptions
            { RecurseSubdirectories = true, MaxRecursionDepth = 5, AttributesToSkip = FileAttributes.ReparsePoint })
            .Where(file => Path.GetFileName(Path.GetDirectoryName(file)) == "netwiv-frontend");
        return ReadContract(files.MaxBy(File.GetLastWriteTimeUtc) ?? throw new InvalidOperationException("Build the project first."));
    }

    private static string ReadContract(string file)
    {
        if (new FileInfo(file).Length > 16 * 1024 * 1024) throw new InvalidDataException("Contract exceeds the build limit.");
        using var schema = JsonDocument.Parse(File.ReadAllBytes(file));
        if (schema.RootElement.ValueKind != JsonValueKind.Object ||
            !schema.RootElement.TryGetProperty("endpoints", out var endpoints) ||
            endpoints.ValueKind != JsonValueKind.Array) throw new InvalidDataException();
        return schema.RootElement.GetRawText();
    }
}
