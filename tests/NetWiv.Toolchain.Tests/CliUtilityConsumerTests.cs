using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using NetWiv.Toolchain;

internal static class CliUtilityConsumerTests
{
    private sealed record Result(int ExitCode, byte[] Output, string Error)
    {
        public string Text => Encoding.UTF8.GetString(Output).Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    public static async Task<int> RunAsync(string root, string repository, bool aot, string? bash,
        string? zsh = null, string? fish = null, string? elvish = null, string? powershell = null)
    {
        var modes = new List<(string Name, string Executable, string[] Prefix)>
        {
            ("managed", "dotnet", [typeof(ToolchainCli).Assembly.Location])
        };
        if (aot)
        {
            var output = Path.Combine(root, "aot-cli");
            var publish = await Run("dotnet", ["publish", Path.Combine(repository, "src/NetWiv.Toolchain/NetWiv.Toolchain.csproj"),
                "--disable-build-servers", "-c", "Release", "-r", ToolchainCli.HostRid(), "--self-contained", "true",
                "-p:PublishAot=true", "-p:PackAsTool=false", "-p:UseSharedCompilation=false", "-p:Version=" + ToolchainCli.CurrentPackageVersion,
                "--artifacts-path", Path.Combine(root, "cli-build"), "-o", output, "-m:1"], TimeSpan.FromMinutes(8));
            Require(publish.ExitCode == 0, "CLI NativeAOT publish failed: " + publish.Error + publish.Text);
            modes.Add(("aot", Path.Combine(output, "NetWiv.Toolchain" + (OperatingSystem.IsWindows() ? ".exe" : "")), []));
        }
        var count = 0;
        foreach (var mode in modes)
        {
            var directory = Path.Combine(root, "utilities-" + mode.Name); Directory.CreateDirectory(directory);
            Task<Result> Cli(params string[] arguments) => Run(mode.Executable, [..mode.Prefix, ..arguments]);
            var help = await Cli("--help");
            Require(help.ExitCode == 0, "Actual CLI help failed.");
            var commands = help.Text.Split('\n').Where(line => line.StartsWith("netwiv ", StringComparison.Ordinal))
                .Select(line => line.Split(' ')[1]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            await Completions(directory, commands, Cli, bash ?? (OperatingSystem.IsWindows() ? null : Find("bash")),
                zsh ?? Find("zsh"), fish ?? Find("fish"), elvish ?? Find("elvish"), powershell ?? Find("pwsh")); count++;
            Console.WriteLine("PASS: " + mode.Name + " actual CLI completion consumers");
            if (Find("magick") is not null)
            {
                await Icons(directory, Cli); count++;
                Console.WriteLine("PASS: " + mode.Name + " actual CLI icon dimensions and pixels");
            }
            else Console.WriteLine("SKIP: actual CLI icon conversion/pixels (ImageMagick magick unavailable)");
            await Info(directory, Cli); count++;
            Console.WriteLine("PASS: " + mode.Name + " actual CLI info shape and errors");
        }
        return count;
    }

    private static async Task Completions(string root, string[] commands, Func<string[], Task<Result>> cli,
        string? bash, string? zsh, string? fish, string? elvish, string? powershell)
    {
        foreach (var shell in new[] { "bash", "powershell", "zsh", "fish", "elvish" })
        {
            var path = Path.Combine(root, shell + ".completion");
            var generated = await cli(["completions", "--shell", shell]);
            Require(generated.ExitCode == 0 && generated.Error.Length == 0 && generated.Output.Length != 0, "Completion generation failed.");
            Require((await cli(["completions", "--shell", shell, "--output", path])).ExitCode == 0, "Completion file creation failed.");
            Require(File.ReadAllBytes(path).SequenceEqual(generated.Output), "Completion stdout/file differ.");
            Require((await cli(["completions", "--shell", shell, "--output", path])).ExitCode == 1 && File.ReadAllBytes(path).SequenceEqual(generated.Output), "Completion overwrite changed the existing file.");
        }
        Require((await cli(["completions", "--shell", "unknown"])).ExitCode == 1, "Unknown shell was accepted.");
        if (bash is not null)
        {
            var path = Path.Combine(root, "bash.completion").Replace('\\', '/');
            Require((await Run(bash, ["--noprofile", "--norc", "-n", path])).ExitCode == 0, "Generated Bash completion does not parse.");
            var script = Path.Combine(root, "use-completion.sh");
            File.WriteAllText(script, "complete() { builtin complete \"$@\" || return; [[ $1 == -W && $3 == netwiv ]] || return 9; words=$2; }\nsource \"$1\" || exit\nunset -f complete\nbuiltin complete -p netwiv >/dev/null || exit\ncompgen -W \"$words\" -- \"$2\"\n");
            foreach (var prefix in new[] { "", "bu", "per" })
            {
                var result = await Run(bash, ["--noprofile", "--norc", script.Replace('\\', '/'), path, prefix]);
                Candidates(result, commands.Where(command => command.StartsWith(prefix, StringComparison.Ordinal)));
            }
        }
        else Console.WriteLine("SKIP: Bash completion parse/use (no explicit --bash executable)");
        if (powershell is not null)
        {
            var script = Path.Combine(root, "use-completion.ps1");
            File.WriteAllText(script, "param($completion,$prefix)\n$ErrorActionPreference='Stop'\n. $completion\n$line='netwiv '+$prefix\n(TabExpansion2 -inputScript $line -cursorColumn $line.Length).CompletionMatches | ForEach-Object CompletionText\n");
            // PowerShell only dot-sources scripts with a supported script extension.
            var completion = Path.Combine(root, "powershell.ps1"); File.Copy(Path.Combine(root, "powershell.completion"), completion);
            foreach (var prefix in new[] { "", "bu", "per" })
                Candidates(await Run(powershell, ["-NoLogo", "-NoProfile", "-NonInteractive", "-File", script, completion, prefix]),
                    commands.Where(command => command.StartsWith(prefix, StringComparison.Ordinal)));
        }
        else Console.WriteLine("SKIP: PowerShell completion parse/use (pwsh unavailable)");
        if (fish is not null)
        {
            var completion = Path.Combine(root, "fish.completion");
            Require((await Run(fish, ["--no-config", "--no-execute", completion])).ExitCode == 0, "Generated fish completion does not parse.");
            foreach (var prefix in new[] { "", "bu", "per" })
            {
                var result = await Run(fish, ["--private", "--no-config", "-c", "source $argv[1]; complete -C \"netwiv $argv[2]\"", completion, prefix]);
                var lines = result.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split('\t')[0]);
                Candidates(new(result.ExitCode, Encoding.UTF8.GetBytes(string.Join('\n', lines)), result.Error), commands.Where(command => command.StartsWith(prefix, StringComparison.Ordinal)));
            }
            Console.WriteLine("PASS: fish parses and completes actual command prefixes");
        }
        else Console.WriteLine("SKIP: fish completion parse/use (fish unavailable)");
        if (zsh is not null) await Zsh(root, commands, zsh);
        else Console.WriteLine("SKIP: zsh completion parse/use (zsh unavailable)");
        if (elvish is not null) await Elvish(root, commands, elvish);
        else Console.WriteLine("SKIP: Elvish completion parse/use (elvish unavailable)");
    }

    private static async Task Zsh(string root, string[] commands, string executable)
    {
        var completion = Path.Combine(root, "_netwiv"); File.Copy(Path.Combine(root, "zsh.completion"), completion);
        Require((await Run(executable, ["-f", "-n", completion])).ExitCode == 0, "Generated zsh completion does not parse.");
        foreach (var prefix in new[] { "", "bu", "per" })
        {
            var output = Path.Combine(root, "zsh-" + prefix + ".candidates");
            var driver = Path.Combine(root, "zsh-driver");
            File.WriteAllText(driver, $$"""
                fpath=({{Quote(root)}} $fpath)
                autoload -Uz compinit
                compinit -D -i
                [[ ${_comps[netwiv]} == _netwiv ]] || exit 21
                function _netwiv_capture {
                  compadd() {
                    local -a matches
                    builtin compadd -O matches "$@"
                    (( $#matches )) && print -rl -- "${matches[@]}" >> {{Quote(output)}}
                    builtin compadd "$@"
                  }
                  _main_complete
                  exit 0
                }
                zle -C netwiv-capture complete-word _netwiv_capture
                bindkey '^I' netwiv-capture
                print -r -- NETWIV_READY
                """ + "\n");
            var result = await Pty(root, executable, ["-f", "-i"], "netwiv " + prefix + "\t", "source " + Quote(driver) + "\n");
            Require(result.ExitCode == 0 && File.Exists(output), "Actual zsh completion widget failed: " + result.Text + result.Error);
            Candidates(new(0, File.ReadAllBytes(output), ""), commands.Where(command => command.StartsWith(prefix, StringComparison.Ordinal)));
        }
        Console.WriteLine("PASS: zsh compinit registration and real completion widget prefixes");
    }

    private static async Task Elvish(string root, string[] commands, string executable)
    {
        foreach (var prefix in new[] { "", "bu", "per" })
        {
            var output = Path.Combine(root, "elvish-" + prefix + ".candidates");
            var driver = Path.Combine(root, "elvish-rc");
            File.WriteAllText(driver, "set edit:prompt = { put 'netwiv-test> ' }; set edit:rprompt = { put }\n" +
                File.ReadAllText(Path.Combine(root, "elvish.completion")) + $$"""
                var candidates = [($edit:completion:arg-completer[netwiv] netwiv '{{prefix}}')]
                var matches = [(put $@candidates | edit:match-prefix '{{prefix}}')]
                var selected = []
                for index [(range (count $candidates))] {
                  if $matches[$index] { set selected = [$@selected $candidates[$index]] }
                }
                put $@selected | each {|candidate| echo $candidate } > '{{output.Replace("'", "''", StringComparison.Ordinal)}}'
                exit
                """ + "\n");
            var result = await Pty(root, executable, ["-rc", driver, "-db", Path.Combine(root, "elvish.db"), "-sock", Path.Combine(root, "elvish.sock")], null);
            Require(result.ExitCode == 0 && File.Exists(output), "Actual Elvish editor completer failed: " + result.Text + result.Error);
            Candidates(new(0, File.ReadAllBytes(output), ""), commands.Where(command => command.StartsWith(prefix, StringComparison.Ordinal)));
        }
        Console.WriteLine("PASS: Elvish registered editor completer and builtin prefix matcher");
    }

    private static async Task<Result> Pty(string root, string executable, string[] arguments, string? input, string? initial = null)
    {
        var python = Find("python3") ?? throw new NotSupportedException("The Unix completion editor fixture requires Python 3's standard-library pty module.");
        var driver = Path.Combine(root, "completion-pty.py");
        File.WriteAllText(driver, """
            import errno, os, pty, select, signal, sys, time
            pid, fd = pty.fork()
            if pid == 0:
                os.environ['TERM'] = 'xterm'
                os.environ['PS1'] = 'netwiv-test> '
                for name in ['XDG_RUNTIME_DIR', 'XDG_CONFIG_HOME', 'XDG_DATA_HOME', 'XDG_STATE_HOME']:
                    directory = os.path.join(os.path.dirname(__file__), name.lower())
                    os.makedirs(directory, mode=0o700, exist_ok=True)
                    os.environ[name] = directory
                os.execv(sys.argv[3], sys.argv[3:])
            captured = bytearray()
            sent = False
            reaped = False
            try:
                if sys.argv[2]: os.write(fd, sys.argv[2].encode())
                until = time.monotonic() + 20
                while True:
                    if time.monotonic() > until:
                        raise TimeoutError('owned completion shell timed out')
                    if select.select([fd], [], [], 0.1)[0]:
                        try: chunk = os.read(fd, 65536)
                        except OSError as error:
                            if error.errno == errno.EIO: break
                            raise
                        if not chunk: break
                        captured.extend(chunk)
                        if len(captured) > 1048576: raise RuntimeError('unexpected completion output size')
                        if not sent and b'NETWIV_READY' in captured:
                            os.write(fd, sys.argv[1].encode())
                            sent = True
                _, status = os.waitpid(pid, 0)
                reaped = True
                code = os.waitstatus_to_exitcode(status)
                if code: sys.stdout.buffer.write(captured)
                sys.exit(code)
            except Exception:
                sys.stdout.buffer.write(captured)
                raise
            finally:
                os.close(fd)
                if not reaped:
                    try: os.killpg(pid, signal.SIGKILL)
                    except ProcessLookupError: pass
                    os.waitpid(pid, 0)
            """ + "\n");
        return await Run(python, [driver, input ?? "", initial ?? "", executable, ..arguments]);
    }

    private static string Quote(string value) => "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";

    private static void Candidates(Result result, IEnumerable<string> expected) => Require(result.ExitCode == 0 && result.Error.Length == 0 &&
        result.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal)), "Actual shell completion candidates differ from CLI help: " + result.Text + result.Error);

    private static async Task Icons(string root, Func<string[], Task<Result>> cli)
    {
        var source = Path.Combine(root, "source.png");
        File.WriteAllBytes(source, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAEAAAAAgCAYAAACinX6EAAAAXUlEQVRo3u3QQRHAIADAMEAKWhCH6yEjjzUKep373G/82NIBWgN0gNYAHaA1QAdoDdABWgN0gNYAHaA1QAdoDdABWgN0gNYAHaA1QAdoDdABWgN0gNYAHaA1QAdoD/9RAi3FVXbLAAAAAElFTkSuQmCC"));
        var output = Path.Combine(root, "icons");
        var created = await cli(["icon", source, "--output", output]);
        Require(created.ExitCode == 0, "Actual icon command failed: " + created.Error);
        var sizes = new[] { 16, 32, 48, 64, 128, 256, 512, 1024 };
        Require(Directory.GetFiles(output).Length == 10 && !Directory.GetDirectories(output).Any(), "Icon output contains missing or unexpected files.");
        var magick = Find("magick") ?? throw new InvalidOperationException("ImageMagick decoder is required for icon consumer assertions.");
        foreach (var size in sizes)
        {
            var path = Path.Combine(output, size + "x" + size + ".png");
            var png = File.ReadAllBytes(path);
            Require(BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)) == size && BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)) == size, "PNG dimensions differ.");
            await Pixels(magick, path, size);
        }
        var icoPath = Path.Combine(output, "application.ico"); var ico = File.ReadAllBytes(icoPath);
        Require(BinaryPrimitives.ReadUInt16LittleEndian(ico.AsSpan(2)) == 1 && BinaryPrimitives.ReadUInt16LittleEndian(ico.AsSpan(4)) == 6, "ICO frame count/type differs.");
        for (var index = 0; index < 6; index++)
        {
            var entry = ico[(6 + index * 16)..(22 + index * 16)];
            Require((entry[0] == 0 ? 256 : entry[0]) == sizes[index] && entry[0] == entry[1], "ICO dimensions differ.");
            var length = BinaryPrimitives.ReadUInt32LittleEndian(entry.AsSpan(8)); var offset = BinaryPrimitives.ReadUInt32LittleEndian(entry.AsSpan(12));
            Require(offset >= 102 && (ulong)offset + length <= (ulong)ico.Length, "ICO frame bounds differ.");
            await Pixels(magick, icoPath + "[" + index + "]", sizes[index]);
        }
        var icns = File.ReadAllBytes(Path.Combine(output, "application.icns"));
        Require(Encoding.ASCII.GetString(icns, 0, 4) == "icns" && BinaryPrimitives.ReadInt32BigEndian(icns.AsSpan(4)) == icns.Length, "ICNS container differs.");
        var position = 8; var types = new[] { "icp4", "icp5", "icp6", "ic07", "ic08", "ic09", "ic10" };
        var icnsSizes = new[] { 16, 32, 64, 128, 256, 512, 1024 };
        for (var index = 0; index < types.Length; index++)
        {
            Require(position + 8 <= icns.Length && Encoding.ASCII.GetString(icns, position, 4) == types[index], "ICNS image type differs.");
            var length = BinaryPrimitives.ReadInt32BigEndian(icns.AsSpan(position + 4));
            Require(length >= 8 && length <= icns.Length - position && icns.AsSpan(position + 8, length - 8).SequenceEqual(File.ReadAllBytes(Path.Combine(output, icnsSizes[index] + "x" + icnsSizes[index] + ".png"))), "ICNS embedded image differs.");
            position += length;
        }
        Require(position == icns.Length, "Unexpected ICNS chunks.");
        var before = Directory.GetFiles(output).ToDictionary(path => Path.GetFileName(path)!, File.ReadAllBytes);
        Require((await cli(["icon", source, "--output", output])).ExitCode == 1 && before.All(pair => File.ReadAllBytes(Path.Combine(output, pair.Key!)).SequenceEqual(pair.Value)), "Icon overwrite changed output.");
        var invalid = Path.Combine(root, "invalid.png"); File.WriteAllText(invalid, "synthetic invalid PNG");
        var invalidOutput = Path.Combine(root, "invalid-icons");
        Require((await cli(["icon", invalid, "--output", invalidOutput])).ExitCode == 1 && !Directory.Exists(invalidOutput), "Invalid source produced icons.");
    }

    private static async Task Pixels(string magick, string path, int size)
    {
        var result = await Run(magick, [path, "-alpha", "on", "-depth", "8", "rgba:-"]);
        Require(result.ExitCode == 0 && result.Output.Length == size * size * 4, "Icon decoder dimensions differ.");
        for (var y = 0; y < size; y++) for (var x = 0; x < size; x++)
        {
            var pixel = (y * size + x) * 4; var opaque = y >= size / 4 && y < size * 3 / 4;
            Require(result.Output[pixel + 3] == (opaque ? 255 : 0) && (!opaque || result.Output.AsSpan(pixel, 3).SequenceEqual(new byte[] { 34, 68, 136 })), "Icon pixels/aspect-preserving padding differ.");
        }
    }

    private static async Task Info(string root, Func<string[], Task<Result>> cli)
    {
        var app = Path.Combine(root, "info-app"); Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(app, "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>");
        File.WriteAllText(Path.Combine(app, "netwiv.conf.json"), "{\"schemaVersion\":1,\"application\":{\"identifier\":\"com.example.utilities\",\"version\":\"3.2.1\"},\"deployment\":{\"formats\":[\"deb\"]}}");
        var result = await cli(["info", "--directory", app]);
        Require(result.ExitCode == 0 && result.Error.Length == 0 && result.Text == "NetWiv desktop toolchain " + ToolchainCli.CurrentPackageVersion + "\nConfiguration: schema 1, valid application project\nApplication: com.example.utilities 3.2.1\nDeployment: deb\n", "Info output shape differs: " + result.Text + result.Error);
        foreach (var arguments in new[] { new[] { "info", "--directory", app, "--unknown" }, new[] { "info", "--directory", app, "--config", "missing.json" } })
        {
            result = await cli(arguments); Require(result.ExitCode == 1 && result.Output.Length == 0 && result.Error.StartsWith("NetWiv:", StringComparison.Ordinal), "Info error shape differs.");
        }
        File.WriteAllText(Path.Combine(app, "netwiv.conf.json"), "{\"schemaVersion\":999}");
        result = await cli(["info", "--directory", app]);
        Require(result.ExitCode == 1 && result.Output.Length == 0 && result.Error.StartsWith("NetWiv:", StringComparison.Ordinal), "Invalid info configuration was accepted.");
    }

    private static string? Find(string name) => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
        .Select(directory => Path.Combine(directory, name + (OperatingSystem.IsWindows() ? ".exe" : ""))).FirstOrDefault(File.Exists);

    private static async Task<Result> Run(string executable, string[] arguments, TimeSpan? timeout = null)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["DOTNET_PROCESSOR_COUNT"] = "2"; start.Environment["MAGICK_THREAD_LIMIT"] = "2";
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start CLI consumer.");
        using var output = new MemoryStream();
        var stdout = process.StandardOutput.BaseStream.CopyToAsync(output); var stderr = process.StandardError.ReadToEndAsync();
        using var cancellation = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(45));
        try { await process.WaitForExitAsync(cancellation.Token); }
        catch (OperationCanceledException) { if (!process.HasExited) process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); throw; }
        await stdout; return new(process.ExitCode, output.ToArray(), await stderr);
    }

    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
