using System.Diagnostics;
using System.Text;

// `pscp run` and `pscp test` call the C# compiler directly while only the program changes, and use MSBuild for
// everything else. With `MSBuildSDKsPath` pointing nowhere every MSBuild run fails, while the compiler is not
// affected, so a command that succeeds that way did not use MSBuild and one that fails tried to.
internal static class CliDirectBuildTests
{
    private const string One = "+= 1\n";

    private sealed record CliResult(int ExitCode, string StdOut, string StdErr)
    {
        public string Output => StdOut.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n');

        public override string ToString() => $"exit {ExitCode}\nSTDOUT:\n{StdOut}\nSTDERR:\n{StdErr}";
    }

    public static async Task VerifyAsync(string workspaceRoot, string generatedRoot, List<string> failures)
    {
        string cliDll = Path.Combine(workspaceRoot, "src", "Pscp.Cli", "bin", "Debug", "net10.0", "pscp.dll");
        string root = Path.Combine(generatedRoot, "CliDirectBuild");
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }

        (string Directory, Func<Project, Task> Verify)[] cases =
        [
            ("edits", VerifyEditsAsync),
            ("errors", VerifyErrorsAsync),
            ("configurations", VerifyConfigurationsAsync),
            // .NET on Windows separates its assembly list with `;` and cannot start any program below such a directory.
            ("a b 한글 (x)'s & #1 @k $z,v=1" + (OperatingSystem.IsWindows() ? string.Empty : ";w"), VerifyEditsAsync),
            ("inherited", VerifyInheritedFilesAsync),
            ("damaged", VerifyDamagedFilesAsync),
            ("moved", VerifyMovedDirectoryAsync),
            ("sources", VerifySourcesSharingADirectoryAsync),
            ("samples", VerifySamplesAsync),
        ];

        using SemaphoreSlim gate = new(Math.Clamp(Environment.ProcessorCount / 2, 1, 4));
        string?[] outcomes = await Task.WhenAll(cases.Select(async test =>
        {
            await gate.WaitAsync();
            Project project = new(cliDll, Path.Combine(root, test.Directory));
            try
            {
                await test.Verify(project);
                return null;
            }
            catch (Exception ex)
            {
                return $"CliDirectBuild/{test.Directory}: {ex.Message}";
            }
            finally
            {
                gate.Release();
            }
        }));
        failures.AddRange(outcomes.OfType<string>());
    }

    private static async Task VerifyEditsAsync(Project project)
    {
        project.Write(One);
        await project.ExpectAsync("1", "first run");
        await project.ExpectDirectAsync("1", "unchanged program");

        DateTime built = File.GetLastWriteTimeUtc(project.Assembly("Debug"));
        await project.ExpectDirectAsync("1", "unchanged program again");
        Check(File.GetLastWriteTimeUtc(project.Assembly("Debug")) == built, "an unchanged program was compiled again");

        for (int i = 2; i < 5; i++)
        {
            project.Write($"+= {i}\n");
            await project.ExpectDirectAsync($"{i}", $"edit {i}");
        }

        // The same length and going back to an earlier program are changes too.
        project.Write(One);
        await project.ExpectDirectAsync("1", "back to the first program");

        project.Write("int n =\n+= n * 2\n");
        await project.ExpectDirectAsync("42", "program that reads input", input: "21\n");

        // A comment leaves the generated C# as it is; another class name does not.
        built = File.GetLastWriteTimeUtc(project.Assembly("Debug"));
        project.Write("// comment\nint n =\n+= n * 2\n");
        await project.ExpectDirectAsync("42", "added comment", input: "21\n");
        Check(File.GetLastWriteTimeUtc(project.Assembly("Debug")) == built, "a comment caused a compilation");
        await project.ExpectDirectAsync("42", "options", input: "21\n", arguments: "--class-name Other --namespace Some.Name --large-stack");

        // The exit code and standard error of the program come through.
        project.Write("Console.Error.WriteLine(\"oops\")\nEnvironment.Exit(7)\n");
        CliResult exit = await project.RunAsync(direct: true);
        Check(exit.ExitCode == 7 && exit.StdErr.Contains("oops", StringComparison.Ordinal), $"expected exit code 7\n{exit}");

        // `init --force` starts over.
        CliResult init = await project.CliAsync("init --force", direct: false);
        Check(init.ExitCode == 0, $"init --force failed\n{init}");
        project.Write(One);
        await project.ExpectFullBuildAsync("after init --force");
        await project.ExpectAsync("1", "full build after init --force");
        await project.ExpectDirectAsync("1", "direct build after init --force");
    }

    private static async Task VerifyErrorsAsync(Project project)
    {
        project.Write(One);
        await project.ExpectAsync("1", "first run");

        // PSCP leaves unknown members of .NET types to the C# compiler.
        const string broken = "+= Math.Nope(1)\n";
        project.Write(broken);
        for (int i = 0; i < 2; i++)
        {
            CliResult failed = await project.RunAsync(direct: false);
            Check(failed.ExitCode != 0 && failed.StdOut.Length == 0 && failed.StdErr.Contains("CS0117", StringComparison.Ordinal), $"attempt {i}: expected the C# error on standard error\n{failed}");
        }

        // The assembly of the program before the error must not be taken for the current one.
        project.Write(One);
        await project.ExpectAsync("1", "error removed");
        project.Write("+= 2\n");
        await project.ExpectDirectAsync("2", "edit after an error");

        project.Write("let x = \n+= y z )\n");
        CliResult syntax = await project.RunAsync(direct: false);
        Check(syntax.ExitCode == 1 && syntax.StdOut.Length == 0, $"expected a PSCP error\n{syntax}");
        project.Write("+= 3\n");
        await project.ExpectDirectAsync("3", "edit after a PSCP error");
    }

    private static async Task VerifyConfigurationsAsync(Project project)
    {
        project.Write("+= 1\n");
        await project.ExpectAsync("1", "Debug");
        await project.ExpectFullBuildAsync("first Release build", "--release");
        await project.ExpectAsync("1", "Release", "--release");

        project.Write("+= 2\n");
        await project.ExpectDirectAsync("2", "Debug edit");
        await project.ExpectDirectAsync("2", "Release edit", arguments: "-c Release");
        project.Write("+= 3\n");
        await project.ExpectDirectAsync("3", "Release first", arguments: "--release");
        await project.ExpectDirectAsync("3", "Debug second");

        // Each configuration keeps its own compiler options: overflow of an input value is only checked in Debug.
        project.Write("int n =\n+= n\n");
        CliResult debug = await project.RunAsync(direct: true, input: "3000000000\n");
        Check(debug.ExitCode != 0, $"expected the Debug input check\n{debug}");
        await project.ExpectDirectAsync("-1294967296", "Release has no input check", input: "3000000000\n", arguments: "--release");

        // `pscp build` replaces the assembly behind the back of `pscp run`.
        CliResult build = await project.CliAsync($"build \"{project.SourcePath}\"", direct: false);
        Check(build.ExitCode == 0, $"pscp build failed\n{build}");
        project.Write("+= 4\n");
        build = await project.CliAsync($"build \"{project.SourcePath}\"", direct: false);
        Check(build.ExitCode == 0, $"second pscp build failed\n{build}");
        await project.ExpectDirectAsync("4", "run after pscp build");
        project.Write("+= 5\n");
        await project.ExpectDirectAsync("5", "edit after pscp build");
    }

    // Files that change what MSBuild does send the build back to it, once.
    private static async Task VerifyInheritedFilesAsync(Project project)
    {
        project.Write(One);
        await project.ExpectAsync("1", "first run");

        string props = Path.Combine(project.Directory, "Directory.Build.props");
        foreach (string constant in new[] { "ONE", "TWO" })
        {
            File.WriteAllText(props, $"<Project><PropertyGroup><DefineConstants>$(DefineConstants);{constant}</DefineConstants></PropertyGroup></Project>");
            await project.ExpectFullBuildAsync($"Directory.Build.props with {constant}");
            await project.ExpectAsync("1", $"full build with {constant}");
            await project.ExpectDirectAsync("1", $"direct build with {constant}");
        }

        File.Delete(props);
        await project.ExpectFullBuildAsync("Directory.Build.props removed");
        await project.ExpectAsync("1", "full build without Directory.Build.props");

        // A source file next to Program.cs belongs to the project, and its later edits do too.
        string extra = Path.Combine(project.SdkDirectory, "Extra.cs");
        File.WriteAllText(extra, "internal static class Extra { }");
        await project.ExpectFullBuildAsync("extra source file");
        await project.ExpectAsync("1", "full build with an extra source file");
        File.WriteAllText(extra, "internal static class Extra { broken }");
        CliResult broken = await project.RunAsync(direct: false);
        Check(broken.ExitCode != 0 && broken.StdErr.Contains("Extra.cs", StringComparison.Ordinal), $"expected the error of Extra.cs\n{broken}");
        File.Delete(extra);
        await project.ExpectAsync("1", "extra source file removed");
        await project.ExpectDirectAsync("1", "direct build after removing it");
    }

    private static async Task VerifyDamagedFilesAsync(Project project)
    {
        project.Write(One);
        await project.ExpectAsync("1", "first run");
        string assembly = project.Assembly("Debug");
        string objects = Path.Combine(project.SdkDirectory, "obj", "Debug");
        string state = Path.Combine(objects, "pscp.compile.state");
        string response = Path.Combine(objects, "pscp.compile.rsp");

        File.WriteAllText(assembly, "not an assembly");
        await project.ExpectDirectAsync("1", "damaged assembly is compiled again");

        (string Name, Action Damage)[] damages =
        [
            ("missing assembly", () => File.Delete(assembly)),
            ("missing runtimeconfig", () => File.Delete(Path.ChangeExtension(assembly, ".runtimeconfig.json"))),
            ("empty state", () => File.WriteAllText(state, string.Empty)),
            ("garbage state", () => File.WriteAllText(state, "a\nb\nc\nd\ne\nf\n")),
            ("cut off state", () => File.WriteAllLines(state, File.ReadAllLines(state).Take(3))),
            ("missing compiler", () => File.WriteAllLines(state, File.ReadAllLines(state).Select((line, i) => i == 1 ? line + ".gone" : line))),
            ("changed response file", () => File.AppendAllText(response, "/define:OTHER\n")),
            ("missing response file", () => File.Delete(response)),
            ("missing bin", () => Directory.Delete(Path.Combine(project.SdkDirectory, "bin"), recursive: true)),
            ("missing obj", () => Directory.Delete(Path.Combine(project.SdkDirectory, "obj"), recursive: true)),
        ];
        foreach ((string name, Action damage) in damages)
        {
            damage();
            await project.ExpectFullBuildAsync(name);
            await project.ExpectAsync("1", $"{name}: full build");
            await project.ExpectDirectAsync("1", $"{name}: direct build");
        }

        // Generated sources missing from obj: the compiler fails and MSBuild makes them again.
        foreach (string file in Directory.GetFiles(objects, "*.GlobalUsings.g.cs", SearchOption.AllDirectories))
        {
            File.Delete(file);
        }

        project.Write("+= 2\n");
        await project.ExpectAsync("2", "missing global usings");
        project.Write("+= 3\n");
        await project.ExpectDirectAsync("3", "edit after missing global usings");
    }

    private static async Task VerifyMovedDirectoryAsync(Project project)
    {
        project.Write(One);
        await project.ExpectAsync("1", "first run");

        // A copy must build itself, not the original.
        Project copy = new(project.CliDll, project.Directory + "-copy");
        CopyDirectory(project.Directory, copy.Directory);
        DateTime original = File.GetLastWriteTimeUtc(project.Assembly("Debug"));
        copy.Write("+= 2\n");
        await copy.ExpectFullBuildAsync("copied directory");
        await copy.ExpectAsync("2", "copied directory");
        copy.Write("+= 3\n");
        await copy.ExpectDirectAsync("3", "edit of the copy");
        Check(File.GetLastWriteTimeUtc(project.Assembly("Debug")) == original, "building the copy changed the original");
        await project.ExpectDirectAsync("1", "original after building the copy");
    }

    private static async Task VerifySourcesSharingADirectoryAsync(Project project)
    {
        project.Write("+= \"a\"\n", "a.pscp");
        project.Write("+= \"b\"\n", "b.pscp");
        await project.ExpectAsync("a", "a.pscp", source: "a.pscp");
        for (int i = 0; i < 2; i++)
        {
            await project.ExpectDirectAsync("b", $"b.pscp, round {i}", source: "b.pscp");
            await project.ExpectDirectAsync("a", $"a.pscp, round {i}", source: "a.pscp");
        }
    }

    private static async Task VerifySamplesAsync(Project project)
    {
        project.Write("int n =\n+= n + 1\n");
        File.WriteAllText(Path.Combine(project.Directory, "main.1.in"), "1\n");
        File.WriteAllText(Path.Combine(project.Directory, "main.1.out"), "2\n");
        File.WriteAllText(Path.Combine(project.Directory, "main.2.in"), "5\n");
        File.WriteAllText(Path.Combine(project.Directory, "main.2.out"), "6\n");
        string test = $"test \"{project.SourcePath}\"";
        CliResult first = await project.CliAsync(test, direct: false);
        Check(first.ExitCode == 0 && first.StdOut.Contains("2 passed, 0 failed", StringComparison.Ordinal), $"first pscp test\n{first}");

        project.Write("int n =\n+= n * 2\n");
        CliResult wrong = await project.CliAsync(test, direct: true);
        Check(wrong.ExitCode == 1 && wrong.StdOut.Contains("1 passed, 1 failed", StringComparison.Ordinal), $"pscp test must run the edited program\n{wrong}");
        await project.ExpectDirectAsync("8", "pscp run shares the build", input: "4\n");

        project.Write("int n =\n+= Math.Nope(n)\n");
        CliResult broken = await project.CliAsync(test, direct: false);
        Check(broken.ExitCode == 2 && broken.StdOut.Contains("CS0117", StringComparison.Ordinal), $"expected a failed build\n{broken}");
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string file in Directory.GetFiles(from))
        {
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        }

        foreach (string directory in Directory.GetDirectories(from))
        {
            CopyDirectory(directory, Path.Combine(to, Path.GetFileName(directory)));
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed class Project
    {
        public Project(string cliDll, string directory)
        {
            CliDll = cliDll;
            Directory = directory;
            System.IO.Directory.CreateDirectory(directory);
        }

        public string CliDll { get; }

        public string Directory { get; }

        public string SdkDirectory => Path.Combine(Directory, ".pscp");

        public string SourcePath => Path.Combine(Directory, "main.pscp");

        public string Assembly(string configuration)
            => System.IO.Directory.GetFiles(Path.Combine(SdkDirectory, "bin", configuration), "*.dll", SearchOption.AllDirectories).Single();

        public void Write(string source, string name = "main.pscp")
            => File.WriteAllText(Path.Combine(Directory, name), source.Replace("\r\n", "\n", StringComparison.Ordinal));

        public Task ExpectAsync(string expected, string step, string arguments = "", string source = "main.pscp")
            => ExpectOutputAsync(expected, step, direct: false, string.Empty, arguments, source);

        public Task ExpectDirectAsync(string expected, string step, string input = "", string arguments = "", string source = "main.pscp")
            => ExpectOutputAsync(expected, step, direct: true, input, arguments, source);

        public async Task ExpectFullBuildAsync(string step, string arguments = "")
        {
            CliResult result = await RunAsync(direct: true, arguments: arguments);
            Check(result.ExitCode != 0 && result.StdErr.Contains("Microsoft.NET.Sdk", StringComparison.Ordinal), $"{step}: expected a full build\n{result}");
        }

        private async Task ExpectOutputAsync(string expected, string step, bool direct, string input, string arguments, string source)
        {
            CliResult result = await RunAsync(direct, input, arguments, source);
            Check(result.ExitCode == 0 && result.Output == expected, $"{step}: expected `{expected}`{(direct ? " without MSBuild" : string.Empty)}\n{result}");
        }

        public Task<CliResult> RunAsync(bool direct, string input = "", string arguments = "", string source = "main.pscp")
            => CliAsync($"run \"{Path.Combine(Directory, source)}\" {arguments}", direct, input);

        public async Task<CliResult> CliAsync(string arguments, bool direct, string input = "")
        {
            ProcessStartInfo startInfo = new("dotnet", $"\"{CliDll}\" {arguments}")
            {
                WorkingDirectory = Directory,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            if (direct)
            {
                startInfo.Environment["MSBuildSDKsPath"] = Path.Combine(Directory, "no-such-sdk");
            }

            using Process process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start pscp.");
            Task<string> output = process.StandardOutput.ReadToEndAsync();
            Task<string> error = process.StandardError.ReadToEndAsync();
            try
            {
                await process.StandardInput.WriteAsync(input);
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // The program exited without reading its input.
            }

            using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(3));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                throw new InvalidOperationException($"`pscp {arguments}` timed out");
            }

            return new CliResult(process.ExitCode, await output, await error);
        }
    }
}
