using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

// Compiling the generated Program.cs without MSBuild. `dotnet build` spends almost all of its time on restoring and
// evaluating a project that never changes, so a full build records the C# compiler command line it used and later
// builds pass it to the compiler server directly. Whenever the record may not describe what a full build would do,
// or the compiler reports anything but success, the caller runs the full build, which also reports the errors.
static partial class PscpCli
{
    // Written by the `PscpRecordCompile` target of the generated project, in `obj/<configuration>`.
    private const string CompileRecordFileName = "pscp.compile.txt";

    // Files besides the project itself that change what a full build does, looked up like MSBuild and the C# compiler do.
    private static readonly string[] InheritedBuildFiles =
    [
        "Directory.Build.props",
        "Directory.Build.targets",
        "Directory.Build.rsp",
        "Directory.Packages.props",
        "global.json",
        ".editorconfig",
        ".globalconfig",
    ];

    private sealed record DirectBuildPaths(string RecordPath, string ResponsePath, string StatePath);

    // `Key` identifies everything but Program.cs; `Program` and `Output` describe the assembly in `bin`, or are empty
    // when the last compilation did not finish.
    private sealed record DirectBuildState(
        string Key,
        string CompilerPath,
        string IntermediatePath,
        string OutputPath,
        string Program,
        string Output);

    private static DirectBuildPaths GetDirectBuildPaths(SdkLayout layout, string configuration)
    {
        string directory = Path.Combine(layout.SdkDirectory, "obj", configuration);
        return new DirectBuildPaths(
            Path.Combine(directory, CompileRecordFileName),
            Path.Combine(directory, "pscp.compile.rsp"),
            Path.Combine(directory, "pscp.compile.state"));
    }

    // Returns false when a full build is needed.
    private static async Task<bool> TryBuildDirectlyAsync(SdkLayout layout, string configuration)
    {
        DirectBuildPaths paths = GetDirectBuildPaths(layout, configuration);
        try
        {
            DirectBuildState? state = await ReadDirectBuildStateAsync(paths);
            if (state is null
                || !File.Exists(state.CompilerPath)
                || !File.Exists(state.OutputPath)
                || !File.Exists(Path.ChangeExtension(state.OutputPath, ".runtimeconfig.json"))
                || state.Key != await ComputeDirectBuildKeyAsync(layout, paths, state.CompilerPath))
            {
                return false;
            }

            string program = await HashFileAsync(layout.GeneratedProgramPath);
            if (state.Program == program && state.Output == DescribeOutput(state.OutputPath))
            {
                return true;
            }

            // Until the new assembly is in place, the state must not claim that `bin` matches a program.
            state = state with { Program = string.Empty, Output = string.Empty };
            await WriteDirectBuildStateAsync(paths, state);
            if (!await RunCompilerAsync(layout, paths, state))
            {
                return false;
            }

            ReplaceFile(Path.ChangeExtension(state.IntermediatePath, ".pdb"), Path.ChangeExtension(state.OutputPath, ".pdb"));
            ReplaceFile(state.IntermediatePath, state.OutputPath);
            await WriteDirectBuildStateAsync(paths, state with { Program = program, Output = DescribeOutput(state.OutputPath) });
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // For example the previous run is still using the assembly. The full build retries and reports it.
            return false;
        }
    }

    // Makes the next full build compile, so that it records its command line even when Program.cs did not change.
    private static async Task PrepareFullBuildAsync(SdkLayout layout, string configuration)
    {
        DirectBuildPaths paths = GetDirectBuildPaths(layout, configuration);
        try
        {
            if (await ReadDirectBuildStateAsync(paths) is DirectBuildState state)
            {
                File.Delete(state.IntermediatePath);
            }

            DeleteDirectBuildFiles(paths);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Without the files the next build is a full one again.
        }
    }

    private static async Task RecordFullBuildAsync(SdkLayout layout, string configuration)
    {
        DirectBuildPaths paths = GetDirectBuildPaths(layout, configuration);
        try
        {
            // The compiler, the intermediate assembly and the assembly in `bin`, then one compiler argument per line.
            string[] record = File.Exists(paths.RecordPath) ? await File.ReadAllLinesAsync(paths.RecordPath, Encoding.UTF8) : [];
            if (record.Length < 4)
            {
                return;
            }

            string compilerPath = Path.GetFullPath(record[0]);
            string intermediatePath = Path.GetFullPath(record[1]);
            string outputPath = Path.GetFullPath(record[2]);
            IEnumerable<string> arguments = record.Skip(3).Where(argument => argument != "/noconfig");

            // Loading the analyzers takes about half of a cold compilation, and their warnings are not shown. The source
            // generators among them need attributes on declarations, which PSCP does not have.
            if (!record.Any(argument => argument is "/warnaserror" or "/warnaserror+"))
            {
                arguments = arguments.Where(argument => !argument.StartsWith("/analyzer:", StringComparison.Ordinal));
            }

            await File.WriteAllLinesAsync(paths.ResponsePath, arguments, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            await WriteDirectBuildStateAsync(paths, new DirectBuildState(
                await ComputeDirectBuildKeyAsync(layout, paths, compilerPath),
                compilerPath,
                intermediatePath,
                outputPath,
                await HashFileAsync(layout.GeneratedProgramPath),
                DescribeOutput(outputPath)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // The program is built; only the next build cannot use the shortcut.
        }
    }

    private static void ForgetDirectBuilds(SdkLayout layout)
    {
        foreach (string configuration in new[] { "Debug", "Release" })
        {
            DeleteDirectBuildFiles(GetDirectBuildPaths(layout, configuration));
        }
    }

    private static void DeleteDirectBuildFiles(DirectBuildPaths paths)
    {
        foreach (string path in new[] { paths.StatePath, paths.ResponsePath, paths.RecordPath })
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    private static async Task<bool> RunCompilerAsync(SdkLayout layout, DirectBuildPaths paths, DirectBuildState state)
    {
        // `/noconfig` is ignored inside a response file. The recorded paths are relative to the project directory.
        ProcessStartInfo startInfo = CreateDotnetStartInfo(string.Empty, layout.SdkDirectory);
        startInfo.ArgumentList.Add(state.CompilerPath);
        startInfo.ArgumentList.Add("/shared");
        startInfo.ArgumentList.Add("/noconfig");
        startInfo.ArgumentList.Add("@" + paths.ResponsePath);
        startInfo.RedirectStandardInput = true;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;

        using Process process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start dotnet.");
        process.StandardInput.Close();
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        await Task.WhenAll(output, error);
        return process.ExitCode == 0;
    }

    private static async Task<string> ComputeDirectBuildKeyAsync(SdkLayout layout, DirectBuildPaths paths, string compilerPath)
    {
        StringBuilder key = new();
        key.AppendLine(layout.SdkDirectory);
        key.AppendLine(await HashFileAsync(layout.ProjectPath));
        key.AppendLine(await HashFileAsync(paths.ResponsePath));

        // The project includes every source file below its directory, so anything unexpected there is left to MSBuild.
        string[] expected = [".gitignore", "bin", "obj", Path.GetFileName(layout.ProjectPath), Path.GetFileName(layout.GeneratedProgramPath)];
        foreach (string entry in Directory.EnumerateFileSystemEntries(layout.SdkDirectory).Select(path => Path.GetFileName(path)).Except(expected).Order(StringComparer.Ordinal))
        {
            key.Append("extra ").AppendLine(entry).AppendLine(Guid.NewGuid().ToString());
        }

        for (DirectoryInfo? directory = new(layout.SdkDirectory); directory is not null; directory = directory.Parent)
        {
            foreach (string name in InheritedBuildFiles)
            {
                FileInfo file = new(Path.Combine(directory.FullName, name));
                if (file.Exists)
                {
                    key.Append(file.FullName).Append(' ').AppendLine(await HashFileAsync(file.FullName));
                }
            }
        }

        // `<sdks>/<version>/Roslyn/bincore/csc.dll`: a full build picks the SDK again when one is added or removed.
        DirectoryInfo? sdks = new FileInfo(compilerPath).Directory?.Parent?.Parent?.Parent;
        if (sdks is { Exists: true })
        {
            key.AppendJoin(' ', sdks.EnumerateDirectories().Select(directory => directory.Name).Order(StringComparer.Ordinal));
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.ToString())));
    }

    private static async Task<DirectBuildState?> ReadDirectBuildStateAsync(DirectBuildPaths paths)
    {
        if (!File.Exists(paths.StatePath) || !File.Exists(paths.ResponsePath))
        {
            return null;
        }

        string[] lines = await File.ReadAllLinesAsync(paths.StatePath, Encoding.UTF8);
        return lines.Length == 6 && lines.Take(4).All(line => line.Length > 0)
            ? new DirectBuildState(lines[0], lines[1], lines[2], lines[3], lines[4], lines[5])
            : null;
    }

    private static Task WriteDirectBuildStateAsync(DirectBuildPaths paths, DirectBuildState state)
        => File.WriteAllLinesAsync(
            paths.StatePath,
            [state.Key, state.CompilerPath, state.IntermediatePath, state.OutputPath, state.Program, state.Output],
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

    private static async Task<string> HashFileAsync(string path)
        => Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path)));

    // Another tool that writes the assembly (`pscp build`, an IDE) changes this.
    private static string DescribeOutput(string path)
    {
        FileInfo file = new(path);
        return $"{file.Length} {file.LastWriteTimeUtc.Ticks}";
    }

    // Moves a copy into place, so an interrupted build never leaves half an assembly.
    private static void ReplaceFile(string source, string destination)
    {
        if (!File.Exists(source))
        {
            return;
        }

        string temporary = destination + ".new";
        File.Copy(source, temporary, overwrite: true);
        File.Move(temporary, destination, overwrite: true);
    }
}
