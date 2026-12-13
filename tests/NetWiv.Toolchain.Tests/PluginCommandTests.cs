using System.Security;
using System.Text.Json;
using System.Xml.Linq;
using NetWiv.Toolchain;

internal static class PluginCommandTests
{
    internal static int Run(string testRoot)
    {
        var tests = new (string Name, Action Run)[]
        {
            ("plugin install/remove owns one reference group and preserves unrelated project content", Ownership),
            ("plugin editing rejects conflicting references and modified ownership without writes", Conflicts),
            ("plugin project references escape literal paths and reject duplicate/self references", ProjectReferences),
            ("plugin editing rejects malformed XML declarations and read-only projects", InvalidProjects),
            ("central plugin versions preserve shared conditions and remove only local additions", CentralVersions),
            ("UTF-16 projects and project-relative MSBuild paths retain their meaning", ProjectFormat),
            ("concurrent plugin edits serialize without losing either owned registration", ConcurrentEdits)
        };
        foreach (var test in tests) { test.Run(); Console.WriteLine("PASS " + test.Name); }
        return tests.Length;

        void Ownership()
        {
            var app = App("plugin-ownership");
            PluginCommands.Install(app, "example", "ApplicationPlugins.ExampleRegistration", "Example.Plugin", "1.2.3", null);
            var document = XDocument.Load(Path.Combine(app, "App.csproj"));
            var group = document.Root!.Elements("ItemGroup").Single(item => (string?)item.Attribute("Label") == "NetWivPlugins");
            var reference = group.Element("PackageReference")!;
            Check((string?)reference.Attribute("Include") == "Example.Plugin" && (string?)reference.Attribute("Version") == "1.2.3"
                && reference.Element("NetWivPluginName")!.Value == "example" && reference.Element("NetWivPluginEntry")!.Value == "ApplicationPlugins.ExampleRegistration");
            Check(document.Descendants("PackageReference").Any(item => (string?)item.Attribute("Include") == "Unrelated.Package")
                && document.DescendantNodes().OfType<XComment>().Any(comment => comment.Value.Contains("preserve", StringComparison.Ordinal))
                && File.ReadAllText(Path.Combine(app, "Program.cs")) == "// existing application source\n"
                && File.ReadAllText(Path.Combine(app, "netwiv.conf.json")) == "{\"schemaVersion\":1}");
            PluginCommands.Remove(app, "example");
            document = XDocument.Load(Path.Combine(app, "App.csproj"));
            Check(!document.Descendants("NetWivPluginName").Any() && document.Descendants("PackageReference").Count() == 2);
            RejectUnchanged(app, () => PluginCommands.Remove(app, "example"));
        }
        void Conflicts()
        {
            var app = App("plugin-conflicts");
            RejectUnchanged(app, () => PluginCommands.Install(app, "existing", "Example.Entry", "Unrelated.Package", "1.2.3", null));
            PluginCommands.Install(app, "example", "Example.Entry", "Example.Plugin", "1.2.3", null);
            RejectUnchanged(app, () => PluginCommands.Install(app, "example", "Other.Entry", "Other.Plugin", "1.2.3", null));
            RejectUnchanged(app, () => PluginCommands.Install(app, "other", "Example.Entry", "Other.Plugin", "1.2.3", null));
            var path = Path.Combine(app, "App.csproj");
            var document = XDocument.Load(path);
            document.Descendants("NetWivPluginEntry").Single().SetAttributeValue("Condition", "false"); document.Save(path);
            RejectUnchanged(app, () => PluginCommands.Remove(app, "example"));
            foreach (var entry in new[] { "", "Bad;Statement", "Type<Generic>", "A..B", "A.B()" })
                RejectUnchanged(app, () => PluginCommands.Install(app, "bad", entry, "Bad.Plugin", "1.2.3", null));
            RejectUnchanged(app, () => PluginCommands.Install(app, "bad", "Bad.Entry", "Bad.Plugin", "*", null));
            RejectUnchanged(app, () => PluginCommands.Install(app, "bad", "Bad.Entry", "Bad.Plugin", null, null));
        }
        void ProjectReferences()
        {
            var app = App("plugin-projects");
            var plugin = Path.Combine(testRoot, "literal plugin $&; space"); Directory.CreateDirectory(plugin);
            var project = Path.Combine(plugin, "Plugin.csproj"); File.WriteAllText(project, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            PluginCommands.Install(app, "source", "Example.Entry", null, null, project);
            var include = XDocument.Load(Path.Combine(app, "App.csproj")).Descendants("ProjectReference").Single().Attribute("Include")!.Value;
            Check(include.Contains("%24", StringComparison.Ordinal) && include.Contains("%3B", StringComparison.Ordinal)
                && Path.GetFullPath(Path.Combine(app, Uri.UnescapeDataString(include))) == project);
            RejectUnchanged(app, () => PluginCommands.Install(app, "source2", "Other.Entry", null, null, project));
            RejectUnchanged(app, () => PluginCommands.Install(app, "self", "Self.Entry", null, null, Path.Combine(app, "App.csproj")));
            PluginCommands.Remove(app, "source");
            Check(!XDocument.Load(Path.Combine(app, "App.csproj")).Descendants("ProjectReference").Any());
        }
        void CentralVersions()
        {
            var app = App("plugin-central");
            var path = Path.Combine(app, "App.csproj");
            var props = Path.Combine(app, "Directory.Packages.props");
            File.WriteAllText(props, """
                <Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>
                <ItemGroup>
                  <PackageVersion Include="One.Plugin" Version="1.2.3" Condition="'$(TargetFramework)'=='net8.0'" />
                  <PackageVersion Include="One.Plugin" Version="2.0.0" Condition="'$(TargetFramework)'!='net8.0'" />
                </ItemGroup></Project>
                """);
            var before = File.ReadAllBytes(props);
            RejectUnchanged(app, () => PluginCommands.Install(app, "one", "One.Entry", "One.Plugin", "2.0.0", null));
            PluginCommands.Install(app, "one", "One.Entry", "One.Plugin", null, null);
            PluginCommands.Install(app, "two", "Two.Entry", "Two.Plugin", "3.0.0", null);
            RejectUnchanged(app, () => PluginCommands.Install(app, "three", "Three.Entry", "TWO.PLUGIN", "3.0.0", null));
            var group = XDocument.Load(path).Descendants("ItemGroup").Single(item => item.Attribute("Label") is not null);
            Check(group.Elements("PackageReference").Count() == 2 && group.Elements("PackageReference").All(item => item.Attribute("Version") is null));
            Check(group.Elements("PackageVersion").Single().Attribute("Version")!.Value == "3.0.0");
            PluginCommands.Remove(app, "two");
            Check(!XDocument.Load(path).Descendants("PackageVersion").Any());
            PluginCommands.Remove(app, "one");
            Check(File.ReadAllBytes(props).AsSpan().SequenceEqual(before));
            Check(!XDocument.Load(path).Descendants("NetWivPluginName").Any());
        }
        void ProjectFormat()
        {
            var app = App("plugin-encoding");
            var path = Path.Combine(app, "App.csproj");
            File.WriteAllText(path, File.ReadAllText(path).Replace("</ItemGroup>", "<ProjectReference Include=\"$(MSBuildThisFileDirectory)Other.csproj\"/></ItemGroup>"), System.Text.Encoding.Unicode);
            var plugin = Path.Combine(app, "Other.csproj");
            File.WriteAllText(plugin, "<Project/>");
            RejectUnchanged(app, () => PluginCommands.Install(app, "other", "Other.Entry", null, null, plugin));
            PluginCommands.Install(app, "example", "Example.Entry", "Example.Plugin", "1.2.3", null);
            PluginCommands.Remove(app, "example");
            Check(File.ReadAllBytes(path).AsSpan().StartsWith(System.Text.Encoding.Unicode.Preamble));
        }
        void InvalidProjects()
        {
            foreach (var text in new[] { "<Project", "<!DOCTYPE Project [<!ENTITY x 'value'>]><Project Sdk=\"Microsoft.NET.Sdk\">&x;</Project>", "<Project/>" })
            {
                var app = App("plugin-invalid-" + Guid.NewGuid().ToString("N")); File.WriteAllText(Path.Combine(app, "App.csproj"), text);
                RejectUnchanged(app, () => PluginCommands.Install(app, "bad", "Bad.Entry", "Bad.Plugin", "1.2.3", null));
            }
            var readOnly = App("plugin-readonly"); var path = Path.Combine(readOnly, "App.csproj");
            var attributes = File.GetAttributes(path);
            try { File.SetAttributes(path, attributes | FileAttributes.ReadOnly); RejectUnchanged(readOnly, () => PluginCommands.Install(readOnly, "bad", "Bad.Entry", "Bad.Plugin", "1.2.3", null)); }
            finally { File.SetAttributes(path, attributes); }
        }
        void ConcurrentEdits()
        {
            var app = App("plugin-concurrent");
            Parallel.Invoke(
                () => PluginCommands.Install(app, "one", "One.Entry", "One.Plugin", "1.2.3", null),
                () => PluginCommands.Install(app, "two", "Two.Entry", "Two.Plugin", "1.2.3", null));
            Check(XDocument.Load(Path.Combine(app, "App.csproj")).Descendants("NetWivPluginName").Select(item => item.Value).Order().SequenceEqual(["one", "two"]));
            PluginCommands.Remove(app, "one");
            Check(XDocument.Load(Path.Combine(app, "App.csproj")).Descendants("NetWivPluginName").Single().Value == "two");
        }
        string App(string name)
        {
            var root = Path.Combine(testRoot, name); Directory.CreateDirectory(root); Directory.CreateDirectory(Path.Combine(root, "wwwroot"));
            File.WriteAllText(Path.Combine(root, "netwiv.conf.json"), "{\"schemaVersion\":1}");
            File.WriteAllText(Path.Combine(root, "Program.cs"), "// existing application source\n");
            File.WriteAllText(Path.Combine(root, "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <!-- preserve unrelated settings -->\n  <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>\n  <ItemGroup><PackageReference Include=\"NetWiv.Desktop.Sdk\" Version=\"1.0.0\"/><PackageReference Include=\"Unrelated.Package\" Version=\"1.0.0\"/></ItemGroup>\n</Project>\n");
            return root;
        }
    }

    internal static async Task RunConsumerAsync(string testRoot, string repository, string? packageFeed, string version, bool aot)
    {
        const string pluginId = "com.example.installed-plugin";
        var mode = packageFeed is null ? "source" : "package";
        var root = Path.Combine(testRoot, "installed plugin " + mode); Directory.CreateDirectory(root);
        var plugin = Path.Combine(root, "plugin");
        var arguments = new List<string> { "plugin", "init", plugin, "--name", "Installed", "--id", pluginId, "--version", version };
        if (packageFeed is null) arguments.AddRange(["--framework-source", repository]);
        Check(await ToolchainCli.RunAsync(arguments.ToArray()) == 0);
        var pluginSource = Path.Combine(plugin, "InstalledPlugin.cs");
        var code = File.ReadAllText(pluginSource);
        code = code.Replace("public ValueTask StartAsync(DesktopPluginContext context, CancellationToken cancellation) => ValueTask.CompletedTask;",
            "public ValueTask StartAsync(DesktopPluginContext context, CancellationToken cancellation) { PluginTrace.Events.Add(\"start\"); return ValueTask.CompletedTask; }", StringComparison.Ordinal)
            .Replace("public ValueTask StopAsync(CancellationToken cancellation) => ValueTask.CompletedTask;",
                "public ValueTask StopAsync(CancellationToken cancellation) { PluginTrace.Events.Add(\"stop\"); return ValueTask.CompletedTask; }", StringComparison.Ordinal)
            .Replace("public static string Echo(string value) => value;",
                "public static string Echo(string value) { PluginTrace.Events.Add(\"echo\"); return value; }", StringComparison.Ordinal);
        Check(code.Contains("PluginTrace.Events.Add(\"echo\")", StringComparison.Ordinal));
        File.WriteAllText(pluginSource, code + "\npublic static class PluginTrace { public static System.Collections.Generic.List<string> Events { get; } = new(); }\n");
        var localFeed = Path.Combine(root, "feed"); Directory.CreateDirectory(localFeed);
        WriteSources(plugin);
        if (packageFeed is not null)
            await ConsumerProcess.RunAsync(new() { FileName = "dotnet", Arguments = ["pack", "InstalledPlugin.csproj", "--disable-build-servers", "-c", "Release", "-p:PackageVersion=" + version, "-o", localFeed] }, plugin, default);

        var app = Path.Combine(root, "app"); Directory.CreateDirectory(app); Directory.CreateDirectory(Path.Combine(app, "wwwroot"));
        File.WriteAllText(Path.Combine(app, "wwwroot", "index.html"), "<!doctype html><title>Synthetic plugin consumer</title>");
        File.WriteAllText(Path.Combine(app, "netwiv.conf.json"), "{\"schemaVersion\":1}");
        using (var input = typeof(PluginCommandTests).Assembly.GetManifestResourceStream("PluginInstallConsumer.cs")!)
        using (var reader = new StreamReader(input)) File.WriteAllText(Path.Combine(app, "Program.cs"), reader.ReadToEnd());
        var reference = packageFeed is null
            ? "<ProjectReference Include=\"" + Escape(Path.Combine(repository, "src", "NetWiv.Desktop", "NetWiv.Desktop.csproj")) + "\"/><ProjectReference Include=\"" + Escape(Path.Combine(repository, "src", "NetWiv.Desktop.Sdk", "NetWiv.Desktop.Sdk.csproj")) + "\" ReferenceOutputAssembly=\"false\" GlobalPropertiesToRemove=\"RuntimeIdentifier;SelfContained;PublishAot\"/>"
            : "<PackageReference Include=\"NetWiv.Desktop\" Version=\"" + version + "\"/><PackageReference Include=\"NetWiv.Desktop.Sdk\" Version=\"" + version + "\" PrivateAssets=\"all\"/>";
        var import = packageFeed is null ? "<Import Project=\"" + Escape(Path.Combine(repository, "src", "NetWiv.Desktop.Sdk", "buildTransitive", "NetWiv.Desktop.Sdk.targets")) + "\"/>" : "";
        File.WriteAllText(Path.Combine(app, "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework><OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><IsAotCompatible>true</IsAotCompatible><JsonSerializerIsReflectionEnabledByDefault>false</JsonSerializerIsReflectionEnabledByDefault><DefineConstants Condition=\"'$(NetWivPluginConsumerExpected)' == 'true'\">$(DefineConstants);EXPECT_PLUGIN</DefineConstants></PropertyGroup><ItemGroup>" + reference + "</ItemGroup>" + import + "</Project>");
        WriteSources(app);
        await Run(false, false);
        PluginCommands.Install(app, "installed", "ApplicationPlugins.InstalledRegistration", packageFeed is null ? null : pluginId,
            packageFeed is null ? null : version, packageFeed is null ? Path.Combine(plugin, "InstalledPlugin.csproj") : null);
        await Run(true, aot);
        PluginCommands.Remove(app, "installed");
        await Run(false, aot);
        Check(!XDocument.Load(Path.Combine(app, "App.csproj")).Descendants("NetWivPluginEntry").Any());

        async Task Run(bool expected, bool native)
        {
            var expectedFlag = "-p:NetWivPluginConsumerExpected=" + expected.ToString().ToLowerInvariant();
            await ConsumerProcess.RunAsync(new() { FileName = "dotnet", Arguments = ["run", "--project", "App.csproj", "--disable-build-servers", "-c", "Release", expectedFlag] }, app, default);
            if (native)
            {
                var publish = Path.Combine(app, "native");
                await ConsumerProcess.RunAsync(new() { FileName = "dotnet", Arguments = ["publish", "App.csproj", "--disable-build-servers", "-c", "Release", "-r", ToolchainCli.HostRid(), "--self-contained", "true", "-p:PublishAot=true", expectedFlag, "-o", publish] }, app, default);
                await ConsumerProcess.RunAsync(new() { FileName = Path.Combine(publish, OperatingSystem.IsWindows() ? "App.exe" : "App") }, app, default);
            }
            if (packageFeed is not null)
            {
                using var assets = JsonDocument.Parse(File.ReadAllText(Path.Combine(app, "obj", "project.assets.json")));
                Check(!assets.RootElement.GetProperty("libraries").EnumerateObject().Any(item => item.Value.GetProperty("type").GetString() == "project"));
                var netwiv = assets.RootElement.GetProperty("libraries").EnumerateObject().Where(item => item.Name.StartsWith("NetWiv.", StringComparison.Ordinal)).ToArray();
                Check(netwiv.Length != 0 && netwiv.All(item => item.Name.EndsWith("/" + version, StringComparison.Ordinal)));
                Check(assets.RootElement.GetProperty("libraries").TryGetProperty(pluginId + "/" + version, out _) == expected);
            }
        }
        void WriteSources(string directory)
        {
            var sources = "<add key=\"nuget\" value=\"https://api.nuget.org/v3/index.json\"/>";
            var mapping = "";
            if (packageFeed is not null)
            {
                sources = "<add key=\"framework\" value=\"" + Escape(packageFeed) + "\"/><add key=\"plugins\" value=\"" + Escape(localFeed) + "\"/>" + sources;
                mapping = "<packageSourceMapping><clear/><packageSource key=\"framework\"><package pattern=\"NetWiv.*\"/></packageSource><packageSource key=\"plugins\"><package pattern=\"" + pluginId + "\"/></packageSource><packageSource key=\"nuget\"><package pattern=\"*\"/></packageSource></packageSourceMapping>";
            }
            File.WriteAllText(Path.Combine(directory, "NuGet.Config"), "<configuration><config><add key=\"globalPackagesFolder\" value=\".packages\"/></config><fallbackPackageFolders><clear/></fallbackPackageFolders><packageSources><clear/>" + sources + "</packageSources>" + mapping + "</configuration>");
        }
    }

    private static string Escape(string value) => SecurityElement.Escape(value.Replace("%", "%25", StringComparison.Ordinal)
        .Replace("$", "%24", StringComparison.Ordinal).Replace("@", "%40", StringComparison.Ordinal).Replace(";", "%3B", StringComparison.Ordinal))!;
    private static void RejectUnchanged(string directory, Action action)
    {
        var path = Path.Combine(directory, "App.csproj"); var before = File.ReadAllBytes(path);
        try { action(); }
        catch (Exception error) when (error is ArgumentException or IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException)
        { Check(before.AsSpan().SequenceEqual(File.ReadAllBytes(path))); return; }
        throw new InvalidOperationException("An invalid plugin edit was accepted.");
    }
    private static void Check(bool condition) { if (!condition) throw new InvalidOperationException("Plugin command assertion failed."); }
}
