using System.Security;
using System.Text;
using System.Text.RegularExpressions;

namespace NetWiv.Toolchain;

internal static partial class DeveloperCommands
{
    private const string Commands = "init dev build bundle audit plugin permissions info completions icon mcp";

    public static void Info(string directory, DesktopConfiguration? configuration = null)
    {
        var config = configuration ?? DesktopConfiguration.Load(directory);
        Console.WriteLine("NetWiv desktop toolchain " + ToolchainCli.CurrentPackageVersion);
        Console.WriteLine("Configuration: schema 1, valid application project");
        Console.WriteLine("Application: " + config.Application.Identifier + " " + config.Application.Version);
        Console.WriteLine("Deployment: " + (config.Deployment.Formats.Length == 0 ? "host desktop defaults" : string.Join(", ", config.Deployment.Formats)));
    }

    public static string Completions(string shell) => shell switch
    {
        "bash" => "complete -W '" + Commands + "' netwiv\n",
        "zsh" => "#compdef netwiv\n_arguments '1:command:(" + Commands + ")'\n",
        "fish" => string.Join('\n', Commands.Split(' ').Select(command => "complete -c netwiv -f -a " + command)) + "\n",
        "powershell" => "Register-ArgumentCompleter -Native -CommandName netwiv -ScriptBlock { param($wordToComplete) '" +
            Commands.Replace(" ", "','", StringComparison.Ordinal) + "' | Where-Object { $_ -like \"$wordToComplete*\" } }\n",
        "elvish" => "set edit:completion:arg-completer[netwiv] = {|@words| put " + Commands + " }\n",
        _ => throw new ArgumentException("Supported completion shells are bash, zsh, fish, powershell and elvish.")
    };

    public static void CreatePlugin(string directory, string name, string identifier, string version, string? frameworkSource)
    {
        var root = Path.GetFullPath(directory);
        if (name.Length > 64 || !ClassName().IsMatch(name)) throw new ArgumentException("Plugin names must be ASCII identifiers of at most 64 characters; Plugin is appended to the class name.");
        new ApplicationIdentity { Identifier = identifier }.Validate(root);
        if (!PackageVersion().IsMatch(version)) throw new ArgumentException("Supply a literal NuGet package version.");
        if (File.Exists(root) || Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any()) throw new IOException("The plugin destination must be empty.");
        var references = new StringBuilder();
        foreach (var project in new[] { "NetWiv.Desktop.Extensions", "NetWiv.Desktop.Generators" })
        {
            var generator = project.EndsWith(".Generators", StringComparison.Ordinal);
            if (frameworkSource is null)
                references.AppendLine($"    <PackageReference Include=\"{project}\" Version=\"{version}\"{(generator ? " PrivateAssets=\"all\"" : "")} />");
            else
            {
                var source = Path.Combine(Path.GetFullPath(frameworkSource), "src", project, project + ".csproj");
                if (!File.Exists(source)) throw new ArgumentException("--framework-source must contain the independent desktop extensions and generator projects.");
                references.AppendLine($"    <ProjectReference Include=\"{SecurityElement.Escape(ToolchainCli.EscapeMsBuild(Path.GetRelativePath(root, source)))}\"{(generator ? " OutputItemType=\"Analyzer\" ReferenceOutputAssembly=\"false\" GlobalPropertiesToRemove=\"RuntimeIdentifier;SelfContained;PublishAot\"" : "")} />");
            }
        }
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, name + "Plugin.csproj"), $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net8.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
                <IsAotCompatible>true</IsAotCompatible>
                <PackageId>{{identifier}}</PackageId>
              </PropertyGroup>
              <ItemGroup>
            {{references}}  </ItemGroup>
            </Project>
            """ + "\n");
        File.WriteAllText(Path.Combine(root, name + "Plugin.cs"), $$"""
            using NetWiv.Desktop;
            using NetWiv.Desktop.Extensions;

            namespace ApplicationPlugins;

            public sealed class {{name}}Plugin : IDesktopPlugin
            {
                public string Id => "{{identifier}}";
                public void Register(DesktopPluginRegistration registration) => NetWiv.Desktop.Generated.DesktopEndpoints.Register(registration.Endpoints);
                public ValueTask StartAsync(DesktopPluginContext context, CancellationToken cancellation) => ValueTask.CompletedTask;
                public ValueTask StopAsync(CancellationToken cancellation) => ValueTask.CompletedTask;
            }

            public static class {{name}}Commands
            {
                [DesktopEndpoint("{{identifier}}.echo")]
                public static string Echo(string value) => value;
            }

            public static class {{name}}Registration
            {
                [DesktopPlugin]
                public static void Register(DesktopPluginRegistry plugins) => plugins.Add(new {{name}}Plugin());
            }

            // Registration grants no guest access. Call this only for explicitly trusted local pages.
            public static class {{name}}Permissions
            {
                public static void AllowLocal(EndpointPermissions permissions) => permissions.AllowLocal("{{identifier}}.echo");
            }
            """ + "\n");
        File.WriteAllText(Path.Combine(root, ".gitignore"), "bin/\nobj/\n");
    }

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)] private static partial Regex ClassName();
    [GeneratedRegex("^[0-9]+\\.[0-9]+\\.[0-9]+(?:-[0-9A-Za-z.-]+)?(?:\\+[0-9A-Za-z.-]+)?$", RegexOptions.CultureInvariant)] private static partial Regex PackageVersion();
}
