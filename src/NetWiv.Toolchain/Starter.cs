using System.Security;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NetWiv.Toolchain;

public static partial class Starter
{
    public const string DefaultFramework = "net10.0";

    public static void Create(string directory, string packageVersion, string? frameworkSource = null, string? source = null,
        string framework = DefaultFramework, bool blazor = false) =>
        CreateCore(directory, packageVersion, frameworkSource, source, framework: framework, blazor: blazor);

    private static void CreateCore(string directory, string packageVersion, string? frameworkSource, string? source,
        string? referenceDirectory = null, string? applicationDirectory = null, string framework = DefaultFramework, bool blazor = false)
    {
        if (framework is not ("net8.0" or "net9.0" or "net10.0")) throw new ArgumentException("Select net8.0, net9.0 or net10.0.");
        if (!PackageVersion().IsMatch(packageVersion)) throw new ArgumentException("Supply a literal NuGet package version.");
        var root = Path.GetFullPath(directory);
        var feed = source is null ? null : ResolveFeed(applicationDirectory ?? root, source);
        if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any())
            throw new IOException("The starter destination must be empty.");
        if (File.Exists(root)) throw new IOException("The starter destination must be a directory.");
        var projects = new[] { "NetWiv.Desktop", "NetWiv.Desktop.Assets", "NetWiv.Desktop.Windows", "NetWiv.Desktop.Linux", "NetWiv.Desktop.MacOS", "NetWiv.Desktop.Sdk", "NetWiv.Desktop.Generators" };
        if (blazor) projects = [.. projects, "NetWiv.Desktop.Blazor"];
        if (frameworkSource is not null)
        {
            frameworkSource = Path.GetFullPath(frameworkSource);
            foreach (var project in projects)
                if (!File.Exists(Path.Combine(frameworkSource, "src", project, project + ".csproj")))
                    throw new ArgumentException("--framework-source must contain the independent NetWiv desktop projects.");
        }
        string SourcePath(string project, string suffix) => SecurityElement.Escape(ToolchainCli.EscapeMsBuild(Path.GetRelativePath(referenceDirectory ?? root,
            Path.Combine(frameworkSource!, "src", project, suffix)).Replace('\\', '/')))!;
        var references = new List<string>();
        foreach (var project in projects)
        {
            var rid = project switch { "NetWiv.Desktop.Windows" => "win-x64", "NetWiv.Desktop.Linux" => "linux-x64", "NetWiv.Desktop.MacOS" => "osx-arm64", _ => null };
            var condition = rid is null ? "" : rid == "linux-x64" ? " Condition=\"'$(RuntimeIdentifier)' == 'linux-x64' or '$(RuntimeIdentifier)' == 'linux-arm64'\"" : $" Condition=\"'$(RuntimeIdentifier)' == '{rid}'\"";
            references.Add(frameworkSource is null
                ? $"    <PackageReference Include=\"{project}\" Version=\"{packageVersion}\"{condition}{(project.EndsWith(".Sdk", StringComparison.Ordinal) || project.EndsWith(".Generators", StringComparison.Ordinal) ? " PrivateAssets=\"all\"" : "")} />"
                : $"    <ProjectReference Include=\"{SourcePath(project, project + ".csproj")}\"{condition}{(project.EndsWith(".Generators", StringComparison.Ordinal) ? " OutputItemType=\"Analyzer\" ReferenceOutputAssembly=\"false\" GlobalPropertiesToRemove=\"RuntimeIdentifier;SelfContained;PublishAot;PublishTrimmed\"" : project.EndsWith(".Sdk", StringComparison.Ordinal) ? " ReferenceOutputAssembly=\"false\" GlobalPropertiesToRemove=\"RuntimeIdentifier;SelfContained;PublishAot;PublishTrimmed\"" : "")} />");
        }
        var propsImport = frameworkSource is null ? "" : $"  <Import Project=\"{SourcePath("NetWiv.Desktop.Sdk", "buildTransitive/NetWiv.Desktop.Sdk.props")}\" />\n";
        var import = frameworkSource is null ? "" : $"  <Import Project=\"{SourcePath("NetWiv.Desktop.Sdk", "buildTransitive/NetWiv.Desktop.Sdk.targets")}\" />\n";
        if (blazor && frameworkSource is not null)
            import += $"  <Import Project=\"{SourcePath("NetWiv.Desktop.Blazor", "buildTransitive/NetWiv.Desktop.Blazor.targets")}\" />\n";
        var projectText = $$"""
            <Project Sdk="{{(blazor ? "Microsoft.NET.Sdk.Razor" : "Microsoft.NET.Sdk")}}">
            {{propsImport}}  <PropertyGroup>
                <OutputType>WinExe</OutputType>
                <TargetFramework>{{framework}}</TargetFramework>
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>
                <RuntimeIdentifier Condition="'$(RuntimeIdentifier)' == ''">$(NETCoreSdkRuntimeIdentifier)</RuntimeIdentifier>
                <DefineConstants Condition="'$(RuntimeIdentifier)' == 'win-x64'">$(DefineConstants);NETWIV_WINDOWS</DefineConstants>
                <DefineConstants Condition="'$(RuntimeIdentifier)' == 'linux-x64' or '$(RuntimeIdentifier)' == 'linux-arm64'">$(DefineConstants);NETWIV_LINUX</DefineConstants>
                <DefineConstants Condition="'$(RuntimeIdentifier)' == 'osx-arm64'">$(DefineConstants);NETWIV_MACOS</DefineConstants>
                <PublishAot>false</PublishAot>
              </PropertyGroup>
              <PropertyGroup Condition="'$(PublishAot)' == 'true' and '$(RuntimeFrameworkVersion)' == ''">
                <RuntimeFrameworkVersion Condition="'$(TargetFramework)' == 'net8.0'">8.0.34</RuntimeFrameworkVersion>
                <RuntimeFrameworkVersion Condition="'$(TargetFramework)' == 'net9.0'">9.0.23</RuntimeFrameworkVersion>
                <RuntimeFrameworkVersion Condition="'$(TargetFramework)' == 'net10.0'">10.0.16</RuntimeFrameworkVersion>
              </PropertyGroup>
              <ItemGroup>
            {{string.Join("\n", references)}}
              </ItemGroup>
            {{import}}  <Target Name="ValidateDesktopRid" BeforeTargets="PrepareForBuild">
                <Error Condition="'$(RuntimeIdentifier)' != 'win-x64' and '$(RuntimeIdentifier)' != 'linux-x64' and '$(RuntimeIdentifier)' != 'linux-arm64' and '$(RuntimeIdentifier)' != 'osx-arm64'" Text="NetWiv supports win-x64, linux-x64, linux-arm64 and osx-arm64." />
              </Target>
            </Project>
            """;
        Directory.CreateDirectory(Path.Combine(root, "wwwroot"));
        File.WriteAllText(Path.Combine(root, "App.csproj"), projectText + "\n");
        File.WriteAllText(Path.Combine(root, "netwiv.conf.json"), JsonSerializer.Serialize(new DesktopConfiguration { SchemaVersion = 1 }, ConfigurationJsonContext.Default.DesktopConfiguration) + "\n");
        if (blazor) WriteBlazorStarter(root);
        else WriteWebStarter(root);
        if (frameworkSource is null)
            File.WriteAllText(Path.Combine(root, "dotnet-tools.json"), $$"""
                {
                  "version": 1,
                  "isRoot": true,
                  "tools": {
                    "netwiv.toolchain": {
                      "version": "{{JsonEncodedText.Encode(packageVersion)}}",
                      "commands": ["netwiv"]
                    }
                  }
                }
                """ + "\n");
        if (feed is not null)
            File.WriteAllText(Path.Combine(root, "NuGet.Config"), "<configuration><config><add key=\"globalPackagesFolder\" value=\".netwiv/packages\"/></config><fallbackPackageFolders><clear/></fallbackPackageFolders>" +
                "<packageSources><clear/><add key=\"netwiv\" value=\"" + SecurityElement.Escape(feed) + "\"/><add key=\"nuget\" value=\"https://api.nuget.org/v3/index.json\"/></packageSources>" +
                "<packageSourceMapping><clear/><packageSource key=\"netwiv\"><package pattern=\"NetWiv.*\"/></packageSource><packageSource key=\"nuget\"><package pattern=\"*\"/></packageSource></packageSourceMapping></configuration>\n");
        File.WriteAllText(Path.Combine(root, ".gitignore"), "bin/\nobj/\nartifacts/\n.netwiv/\nipc.seed\nipc.contract.json\n");
    }

    private static void WriteWebStarter(string root)
    {
        File.WriteAllText(Path.Combine(root, "Program.cs"), ProgramSource);
        File.WriteAllText(Path.Combine(root, "wwwroot", "index.html"), """
            <!doctype html>
            <html lang="en">
            <head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>NetWiv</title></head>
            <body><main><h1>NetWiv</h1><p>This application uses the independent .NET desktop runtime.</p><p id="status">Local assets loaded.</p></main><script type="module" src="app.js"></script></body>
            </html>
            """ + "\n");
        File.WriteAllText(Path.Combine(root, "wwwroot", "app.js"), """
            import { connectDesktopClient, defineEndpoint } from './netwiv-desktop.js';
            const status = document.getElementById('status');
            let client;
            try {
              client = await connectDesktopClient({ timeoutMs: 10000 });
              status.textContent = await client.invoke(defineEndpoint('greet'), 'World');
            } catch (error) {
              status.textContent = `Desktop endpoint failed: ${error.message}`;
            } finally {
              client?.dispose();
            }
            """ + "\n");
        using (var sdk = typeof(Starter).Assembly.GetManifestResourceStream("netwiv-desktop.js")
            ?? throw new InvalidOperationException("The embedded frontend SDK is missing."))
        using (var output = File.Create(Path.Combine(root, "wwwroot", "netwiv-desktop.js"))) sdk.CopyTo(output);
        foreach (var name in typeof(Starter).Assembly.GetManifestResourceNames().Where(name => name.StartsWith("netwiv-desktop/", StringComparison.Ordinal)))
        {
            var path = DesktopConfiguration.ResolveChild(root, "wwwroot/" + name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var module = typeof(Starter).Assembly.GetManifestResourceStream(name)!;
            using var output = File.Create(path); module.CopyTo(output);
        }
    }

    public static void Integrate(string directory, string assetsDirectory, string packageVersion,
        string? frameworkSource = null, string? source = null, string framework = DefaultFramework)
    {
        var root = Path.GetFullPath(directory);
        if (!Directory.Exists(root)) throw new IOException("Integration requires an existing application directory.");
        var assets = DesktopConfiguration.ResolveChild(root, assetsDirectory);
        if (File.Exists(assets) || Path.GetRelativePath(root, assets).Split(Path.DirectorySeparatorChar)[0].Equals("src-netwiv", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The frontend assets must be a separate application directory.");
        var rootFiles = new List<string> { "netwiv.conf.json" };
        if (source is not null) rootFiles.Add("NuGet.Config");
        var existing = Directory.EnumerateFileSystemEntries(root).Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (existing.Contains("src-netwiv") || rootFiles.Any(existing.Contains))
            throw new IOException("Integration would overwrite an existing host, configuration or NuGet source file.");
        if (frameworkSource is null)
        {
            const string manifest = "dotnet-tools.json";
            if (existing.Contains(manifest) || Path.Exists(DesktopConfiguration.ResolveChild(root, ".config/" + manifest)))
                throw new IOException("Integration would conflict with an existing local tool manifest.");
            rootFiles.Add(manifest);
        }
        var host = DesktopConfiguration.ResolveChild(root, "src-netwiv");
        var temporary = DesktopConfiguration.ResolveChild(root, ".netwiv-init-" + Guid.NewGuid().ToString("N"));
        var movedHost = false;
        var movedFiles = new List<string>();
        try
        {
            CreateCore(temporary, packageVersion, frameworkSource, source, host, root, framework);
            var project = System.Xml.Linq.XDocument.Load(Path.Combine(temporary, "App.csproj"));
            var properties = new System.Xml.Linq.XElement("PropertyGroup");
            properties.Add(new System.Xml.Linq.XElement("NetWivApplicationRoot", "$(MSBuildProjectDirectory)/.."),
                new System.Xml.Linq.XElement("NetWivConfigPath", "$(NetWivApplicationRoot)/netwiv.conf.json"),
                new System.Xml.Linq.XElement("NetWivAssetsDirectory", "$(NetWivApplicationRoot)/" + ToolchainCli.EscapeMsBuild(assetsDirectory.Replace('\\', '/'))));
            project.Root!.AddFirst(properties);
            project.Save(Path.Combine(temporary, "App.csproj"));
            var config = new DesktopConfiguration { SchemaVersion = 1, Project = "src-netwiv/App.csproj", AssetsDirectory = assetsDirectory.Replace('\\', '/') };
            File.WriteAllText(Path.Combine(temporary, "netwiv.conf.json"), JsonSerializer.Serialize(config, ConfigurationJsonContext.Default.DesktopConfiguration) + "\n");
            Directory.Move(Path.Combine(temporary, "wwwroot"), Path.Combine(temporary, "frontend"));
            File.WriteAllText(Path.Combine(temporary, "README.md"), """
                # Existing frontend integration

                The application root is the parent directory. Run `netwiv dev --directory ..`
                or `netwiv build --directory .. --aot`. Build your existing frontend into the
                assetsDirectory declared in the root netwiv.conf.json before publishing,
                or configure its explicit beforeBuild command/devServer there.

                frontend/netwiv-desktop.js and frontend/netwiv-desktop/ contain the owned
                frontend SDK. Bundle that module from your frontend source to call the
                registered greet endpoint. The included frontend/app.js is a small example;
                existing frontend sources and package.json have not been rewritten.
                Configure exact origin permissions in Program.cs for a loopback dev server.
                Add artifacts/, .netwiv/, src-netwiv/bin/ and src-netwiv/obj/ to your own
                ignore rules as needed. Existing ignore and NuGet configuration are preserved.
                """ + "\n");
            var stagedHost = Path.Combine(temporary, "host"); Directory.CreateDirectory(stagedHost);
            foreach (var name in new[] { "App.csproj", "Program.cs", ".gitignore", "README.md", "frontend" })
            {
                var from = Path.Combine(temporary, name); var to = Path.Combine(stagedHost, name);
                if (Directory.Exists(from)) Directory.Move(from, to); else File.Move(from, to);
            }
            Directory.Move(stagedHost, host); movedHost = true;
            foreach (var name in rootFiles)
            {
                var target = Path.Combine(root, name);
                File.Move(Path.Combine(temporary, name), target); movedFiles.Add(target);
            }
        }
        catch
        {
            foreach (var file in movedFiles) File.Delete(file);
            if (movedHost) Directory.Delete(host, recursive: true);
            throw;
        }
        finally
        {
            if (Directory.Exists(temporary)) Directory.Delete(temporary, recursive: true);
        }
    }

    private static string ResolveFeed(string root, string source)
    {
        if (Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.UserInfo.Length == 0) return uri.AbsoluteUri;
        var local = Path.GetFullPath(source);
        if (!Directory.Exists(local)) throw new ArgumentException("--source must name an existing local NuGet feed directory or an HTTPS feed URL without embedded credentials.");
        return Path.GetRelativePath(root, local).Replace('\\', '/');
    }

    [GeneratedRegex("^[0-9]+\\.[0-9]+\\.[0-9]+(?:-[0-9A-Za-z.-]+)?(?:\\+[0-9A-Za-z.-]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex PackageVersion();

    private static void WriteBlazorStarter(string root)
    {
        File.WriteAllText(Path.Combine(root, "Program.cs"), """
            using Microsoft.Extensions.DependencyInjection;
            using NetWiv.Desktop.Blazor;

            """ + "\n" + ProgramHeader + """
                var services = new ServiceCollection().AddNetWivDesktopBlazor().BuildServiceProvider();
                var host = new BlazorDesktopHost(builder, services);
                var plugins = NetWiv.Desktop.Generated.InstalledPlugins.Install(builder);
                try
                {
                    using var app = builder.Build();
                    app.Run(async session =>
                    {
                        var assets = AssetBundle.FromApplication(typeof(Program).Assembly, resourceDirectory, new AssetBundleOptions
                        { ContentSecurityPolicy = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self'; object-src 'none'; base-uri 'self'; frame-ancestors 'none'" });
                        var options = new BlazorWindowOptions(assets);
                        options.AddRoot<Starter.Counter>("#app");
                        await host.CreateWindowAsync(session, new WindowOptions { Title = "NetWiv Blazor" }, options);
                    });
                }
                finally
                {
                    try { host.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
                    finally
                    {
                        try { plugins?.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
                        finally { services.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
                    }
                }
            }
        }
        """ + "\n");
        File.WriteAllText(Path.Combine(root, "Counter.razor"), """
            @namespace Starter
            @using Microsoft.AspNetCore.Components.Web
            <link rel="stylesheet" href="@Stylesheet" />
            <main>
              <h1>NetWiv Blazor</h1>
              <button @onclick="Increment">Count: @count</button>
            </main>
            @code {
                private static string Stylesheet => $"{typeof(Counter).Assembly.GetName().Name}.styles.css";
                private int count;
                private void Increment() => count++;
            }
            """ + "\n");
        File.WriteAllText(Path.Combine(root, "Counter.razor.css"), """
            main { max-width: 36rem; margin: 4rem auto; font-family: system-ui, sans-serif; }
            button { padding: .5rem 1rem; font: inherit; }
            """ + "\n");
        File.WriteAllText(Path.Combine(root, "wwwroot", "index.html"), """
            <!doctype html>
            <html lang="en"><head><meta charset="utf-8"><base href="/"><title>NetWiv Blazor</title>
            <script type="module" src="/_netwiv/blazor.js"></script></head>
            <body><div id="app">Starting NetWiv…</div></body></html>
            """ + "\n");
    }

    private const string ProgramHeader = """
        using NetWiv.Desktop;
        using NetWiv.Desktop.Assets;
        #if NETWIV_WINDOWS
        using NetWiv.Desktop.Windows;
        #elif NETWIV_LINUX
        using NetWiv.Desktop.Linux;
        #elif NETWIV_MACOS
        using NetWiv.Desktop.MacOS;
        #endif

        internal static class Program
        {
            [STAThread]
            private static void Main()
            {
                #if NETWIV_WINDOWS
                IDesktopBackend backend = new WindowsDesktopBackend();
                #elif NETWIV_LINUX
                IDesktopBackend backend = new LinuxDesktopBackend();
                #elif NETWIV_MACOS
                IDesktopBackend backend = new MacOSDesktopBackend();
                #else
                #error A supported desktop RuntimeIdentifier is required.
                #endif
                var builder = DesktopApplication.CreateBuilder(backend);
                var resourceDirectory = AppContext.BaseDirectory;
                #if NETWIV_MACOS
                var executableDirectory = new DirectoryInfo(AppContext.BaseDirectory);
                if (executableDirectory.Name == "MacOS" && executableDirectory.Parent?.Name == "Contents" &&
                    executableDirectory.Parent.Parent?.Extension == ".app" && File.Exists(Path.Combine(executableDirectory.Parent.FullName, "Info.plist")))
                    resourceDirectory = Path.Combine(executableDirectory.Parent.FullName, "Resources");
                #endif
        """ + "\n";

    private const string ProgramSource = ProgramHeader + """
                NetWiv.Desktop.Generated.DesktopEndpoints.Register(builder.Endpoints);
                builder.Permissions.AllowLocal(NetWiv.Desktop.Generated.DesktopEndpoints.Commands.greet);
                Uri? developmentSource = null;
                #if DEBUG
                var developmentUrl = Environment.GetEnvironmentVariable("NETWIV_DESKTOP_DEV_URL");
                if (developmentUrl is not null)
                {
                    if (!Uri.TryCreate(developmentUrl, UriKind.Absolute, out developmentSource) ||
                        !developmentSource.IsLoopback || developmentSource.Scheme is not ("http" or "https"))
                        throw new InvalidOperationException("The development server must use loopback HTTP(S).");
                    // Add exact origin grants here for endpoints the development page needs.
                }
                #endif
                var assets = developmentSource is null
                    ? AssetBundle.FromApplication(typeof(Program).Assembly, resourceDirectory)
                    : AssetBundle.FromFiles([]);
                var installedPlugins = NetWiv.Desktop.Generated.InstalledPlugins.Install(builder);
                try
                {
                    using var app = builder.Build();
                    app.Run(async session =>
                    {
                        await session.CreateWindowAsync(new WindowOptions { Title = "NetWiv" },
                            new WebViewOptions { Source = developmentSource, LocalPath = "index.html", ResourceHandler = assets.HandleAsync });
                    });
                }
                finally { installedPlugins?.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            }
        }

        internal static class AppCommands
        {
            [DesktopEndpoint("greet")]
            public static string Greet(string name) => "Hello " + name;
        }

        """;
}
