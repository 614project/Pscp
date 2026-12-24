using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Pscp.LanguageServer;
using Pscp.Transpiler;

// The language server on source that is broken because it is still being typed: it must answer, keep its
// diagnostics and keep analysing the rest of the file.
internal static partial class TestRunner
{
    private static readonly TimeSpan AnalysisLimit = TimeSpan.FromSeconds(20);

    private static async Task VerifyLanguageServerEditingAsync(string workspaceRoot, List<string> failures)
    {
        VerifyUnmatchedClosersDoNotStopTheAnalysis(failures);
        VerifySingleTokenEditsAnalyze(workspaceRoot, failures);
        VerifyReboundReferences(failures);
        VerifyDeprecationMarks(failures);
        VerifyLargeFileAnalysisBudget(failures);
        await VerifyWithSessionAsync("LanguageServerCompletionWhileTyping", "let a = 1\n", VerifyCompletionWhileTypingAsync, failures);
        await VerifyWithSessionAsync("LanguageServerRecoversFromUnmatchedBrace", "let a = 1\n}\n", VerifyRecoveryFromUnmatchedBraceAsync, failures);
    }

    // A loop that never ends cannot be cancelled, so it is left behind on a background thread and reported.
    // The large stack keeps recursion on hostile input from being what the test measures.
    private static bool TryRunWithin(TimeSpan limit, Action action, out Exception? error)
    {
        Exception? caught = null;
        Thread thread = new(() =>
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                caught = exception;
            }
        }, 64 * 1024 * 1024)
        {
            IsBackground = true,
        };
        thread.Start();
        bool finished = thread.Join(limit);
        error = caught;
        return finished;
    }

    private static async Task VerifyWithSessionAsync(
        string name,
        string source,
        Func<LspProbeSession, List<string>, Task> verify,
        List<string> failures)
    {
        LspProbeSession session = await LspProbeSession.StartAsync(FindWorkspaceRoot(), source);
        try
        {
            await verify(session, failures).WaitAsync(TimeSpan.FromSeconds(60));
        }
        catch (Exception exception) when (exception is TimeoutException or IOException)
        {
            session.Kill();
            failures.Add($"{name}: the server stopped answering ({exception.Message})");
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    private static void VerifyUnmatchedClosersDoNotStopTheAnalysis(List<string> failures)
    {
        // `after` is declared behind the damage: finding it shows the walk went on to the end of the file.
        (string Name, string Source)[] cases =
        [
            ("only a brace", "}"),
            ("brace first", "}\nlet after = 1"),
            ("brace on its own line", "let a = 1\n}\nlet after = 1"),
            ("brace after a statement", "let a = 1 }\nlet after = 1"),
            ("brace after a semicolon", "let a = 1; }\nlet after = 1"),
            ("run of braces", "}}}}\nlet after = 1"),
            ("braces between separators", "};};\n\n}\n;}\nlet after = 1"),
            ("CRLF", "let a = 1\r\n}\r\nlet after = 1\r\n"),
            ("extra brace after a function", "int f(int x) {\n    return x\n}\n}\nlet after = f(1)"),
            ("function without its opening brace", "int f(int x)\n    return x\n}\nlet after = 1"),
            ("extra brace after if", "if true {\n    += 1\n}}\nlet after = 1"),
            ("extra brace before else", "if true {\n    += 1\n}} else {\n    += 2\n}\nlet after = 1"),
            ("extra brace after a loop", "for i in 0..<3 {\n    += i\n}\n}\nlet after = 1"),
            ("extra brace after while", "while false {\n}\n}\nlet after = 1"),
            ("extra brace after a fast loop", "0..<3 -> i {\n    += i\n}}\nlet after = 1"),
            ("extra brace after a type", "record struct P(int X) {\n}\n}\nlet after = 1"),
            ("extra brace after a lambda", "let f = (x) => {\n    x\n}}\nlet after = 1"),
            ("extra brace after an aggregation", "let s = sum { for i in 0..<3 do i }}\nlet after = 1"),
            ("return before a brace", "return }\nlet after = 1"),
            ("output before a brace", "= }\n+= }\nlet after = 1"),
            ("keyword before a brace", "break }\ncontinue }\nif }\nwhile }\nfor }\nlet after = 1"),
            ("unmatched bracket", "let a = 1]\nlet after = 1"),
            ("bracket before a member", "let xs = [1]\n+= xs].Length\nlet after = 1"),
            ("only a bracket before a member", "].Length\nlet after = 1"),
            ("bracket before a method call", "let xs = [1]\n+= ].map(x => x)\nlet after = 1"),
            ("bracket before a qualified name", "using System].Linq\nlet after = 1"),
            ("unmatched parenthesis", "let a = 1)\nlet after = 1"),
            ("parenthesis before a member", "let a = ).Length\nlet after = 1"),
            ("every closer", "}])\n)]}\nlet after = 1"),
            ("crossed closers", "let a = ([1)]\nlet after = 1"),
        ];

        foreach ((string name, string source) in cases)
        {
            PscpAnalysisResult? analysis = null;
            if (!TryRunWithin(AnalysisLimit, () => analysis = AnalyzeRaw(source), out Exception? error))
            {
                failures.Add($"LanguageServerUnmatchedClosers: the analysis of `{name}` did not finish.");
                continue;
            }

            if (error is not null || analysis is null)
            {
                failures.Add($"LanguageServerUnmatchedClosers: the analysis of `{name}` failed: {error}");
                continue;
            }

            // The text of a `using` line is passed through to C#, so the front end does not judge its brackets.
            if (!source.StartsWith("using", StringComparison.Ordinal)
                && !analysis.Diagnostics.Any(diagnostic => diagnostic.Severity == ServerDiagnosticSeverity.Error))
            {
                failures.Add($"LanguageServerUnmatchedClosers: `{name}` reported no error.");
            }

            if (source.Contains("after", StringComparison.Ordinal)
                && !analysis.Symbols.Any(symbol => symbol is { Name: "after", IsIntrinsic: false }))
            {
                failures.Add($"LanguageServerUnmatchedClosers: the declaration behind `{name}` was not analysed.");
            }
        }

        string many = string.Concat(Enumerable.Repeat("}\n", 20_000));
        if (!TryRunWithin(AnalysisLimit, () => AnalyzeRaw(many), out Exception? manyError) || manyError is not null)
        {
            failures.Add($"LanguageServerUnmatchedClosers: 20,000 unmatched braces did not analyse. {manyError}");
        }
    }

    // Every file one token away from a working program: each token deleted, and each bracket or quote inserted
    // in front of each token. These are the states a file goes through while it is edited.
    private static void VerifySingleTokenEditsAnalyze(string workspaceRoot, List<string> failures)
    {
        string root = Path.Combine(workspaceRoot, "tests", "TestCodes");
        string[] files =
        [
            Path.Combine(root, "01_dijkstra_pq_paths.pscp"),
            Path.Combine(root, "03_hopcroft_karp_bipartite_matching.pscp"),
            Path.Combine(root, "24_order_stat_treap_multiset.pscp"),
            Path.Combine(root, "v0.7", "11_types_constants_ordering.pscp"),
            Path.Combine(root, "v0.7", "18_csharp_passthrough.pscp"),
        ];
        string[] insertions = ["{", "}", "(", ")", "[", "]", "\"", "$\"{"];

        List<(string Name, string Source)> edits = [];
        foreach (string file in files)
        {
            string source = File.ReadAllText(file, Encoding.UTF8);
            foreach (Token token in new Lexer(source).Lex())
            {
                int position = Math.Min(token.Position, source.Length);
                int length = Math.Min(token.Text.Length, source.Length - position);
                string at = $"{Path.GetFileName(file)}@{position}";
                if (length > 0)
                {
                    edits.Add(($"{at} without `{token.Text}`", source.Remove(position, length)));
                }

                foreach (string insertion in insertions)
                {
                    edits.Add(($"{at} with `{insertion}`", source.Insert(position, insertion)));
                }
            }
        }

        int next = -1;
        object gate = new();
        List<string> broken = [];
        string?[] current = new string?[Math.Clamp(Environment.ProcessorCount, 1, 4)];
        long[] startedAt = new long[current.Length];
        Thread[] workers = new Thread[current.Length];
        for (int i = 0; i < workers.Length; i++)
        {
            int worker = i;
            workers[i] = new Thread(() =>
            {
                while (true)
                {
                    int index = Interlocked.Increment(ref next);
                    if (index >= edits.Count)
                    {
                        break;
                    }

                    (string name, string source) = edits[index];
                    Volatile.Write(ref current[worker], name);
                    Volatile.Write(ref startedAt[worker], Stopwatch.GetTimestamp());
                    string? problem;
                    try
                    {
                        problem = DescribeInconsistency(AnalyzeRaw(source));
                    }
                    catch (Exception exception)
                    {
                        problem = exception.ToString();
                    }

                    if (problem is not null)
                    {
                        lock (gate)
                        {
                            broken.Add($"{name}: {problem}");
                        }
                    }
                }

                Volatile.Write(ref startedAt[worker], 0);
            }, 16 * 1024 * 1024)
            {
                IsBackground = true,
            };
            workers[i].Start();
        }

        for (int i = 0; i < workers.Length; i++)
        {
            while (!workers[i].Join(200))
            {
                long started = Volatile.Read(ref startedAt[i]);
                if (started != 0 && Stopwatch.GetElapsedTime(started) > AnalysisLimit)
                {
                    failures.Add($"LanguageServerSingleTokenEdits: the analysis did not finish for {Volatile.Read(ref current[i])}.");
                    Volatile.Write(ref next, edits.Count);
                    break;
                }
            }
        }

        lock (gate)
        {
            if (broken.Count > 0)
            {
                failures.Add($"LanguageServerSingleTokenEdits: {broken.Count} of {edits.Count} edits broke the analysis.\n{string.Join("\n", broken.Take(5))}");
            }
        }
    }

    // What every feature relies on, whatever state the source is in.
    private static string? DescribeInconsistency(PscpAnalysisResult analysis)
    {
        int length = analysis.Snapshot.Text.Length;
        HashSet<string> ids = analysis.Symbols.Select(symbol => symbol.Id).ToHashSet(StringComparer.Ordinal);
        if (ids.Count != analysis.Symbols.Count)
        {
            return "two symbols share an id";
        }

        int previous = 0;
        foreach (PscpServerReference reference in analysis.References)
        {
            if (!ids.Contains(reference.SymbolId))
            {
                return $"the reference at {reference.Span.Start} names no symbol";
            }

            if (reference.Span.Start < previous || reference.Span.End > length)
            {
                return $"the reference at {reference.Span.Start} is out of order or outside the text";
            }

            previous = reference.Span.Start;
        }

        foreach ((int tokenIndex, string id) in analysis.TokenToSymbolId)
        {
            if (!ids.Contains(id))
            {
                return $"token {tokenIndex} names no symbol";
            }

            // Rename edits the references, and starts from the token under the cursor: both must agree.
            TextSpan span = analysis.Tokens[tokenIndex].Span;
            if (!analysis.References.Any(reference => reference.Span == span && reference.SymbolId == id))
            {
                return $"token {tokenIndex} (`{analysis.Tokens[tokenIndex].Text}`) and the reference list disagree";
            }
        }

        return null;
    }

    // The front end moves references the token walk had bound elsewhere. Each keeps its write flag, and none is
    // lost or counted twice.
    private static void VerifyReboundReferences(List<string> failures)
    {
        PscpAnalysisResult shadowed = AnalyzeRaw("""
            mut int x = 1
            void f() {
                mut int x = 2
                x += 1
                if x > 2 {
                    mut int x = 3
                    x = 4
                    += x
                }
                += x
            }
            x += 5
            f()
            += x
            """);
        CheckReferences("shadowed", shadowed, "x", 0, expectedCount: 3, expectedWrites: 1);
        CheckReferences("shadowed", shadowed, "x", 1, expectedCount: 4, expectedWrites: 1);
        CheckReferences("shadowed", shadowed, "x", 4, expectedCount: 3, expectedWrites: 1);

        PscpAnalysisResult forward = AnalyzeRaw("""
            void bump() {
                count += 1
                count = count + helper(count)
            }
            mut int count = 0
            int helper(int v) {
                return v
            }
            bump()
            += count
            """);
        CheckReferences("forward", forward, "count", 0, expectedCount: 6);
        CheckReferences("forward", forward, "helper", 0, expectedCount: 2);

        void CheckReferences(string name, PscpAnalysisResult analysis, string identifier, int occurrence, int expectedCount, int? expectedWrites = null)
        {
            int[] tokens = Enumerable.Range(0, analysis.Tokens.Count)
                .Where(index => analysis.Tokens[index].Kind == TokenKind.Identifier && analysis.Tokens[index].Text == identifier)
                .ToArray();
            PscpServerReference[] references = analysis.TokenToSymbolId.TryGetValue(tokens[occurrence], out string? id)
                ? analysis.References.Where(reference => reference.SymbolId == id).ToArray()
                : [];
            int distinct = references.Select(reference => reference.Span.Start).Distinct().Count();
            int writes = references.Count(reference => reference is { IsWrite: true, IsDeclaration: false });
            if (references.Length != expectedCount || distinct != expectedCount || (expectedWrites is int expected && writes != expected))
            {
                failures.Add($"LanguageServerReboundReferences: `{identifier}` #{occurrence} in `{name}` has {references.Length} references at {distinct} places with {writes} writes, expected {expectedCount} and {expectedWrites?.ToString() ?? "any"}.");
            }

            if (DescribeInconsistency(analysis) is string problem)
            {
                failures.Add($"LanguageServerReboundReferences: `{name}`: {problem}");
            }
        }
    }

    // The mark is looked up by position: the first and the last token of a file, neighbours on one line, and a
    // name that only occurs in a comment or a string.
    private static void VerifyDeprecationMarks(List<string> failures)
    {
        (string Source, int Expected)[] cases =
        [
            ("chmin(ref a, 1)", 1),
            ("mut int a = 5\nchmin(ref a, 1); chmax(ref a, 2)\n", 2),
            ("mut int a = 5\n// chmin\nlet s = \"chmin\"\nchmin(ref a, 1)", 1),
            ("mut int a = 5\n// 한글 😀\nchmax(ref a, 1)", 1),
            ("mut int a = 5\na >=> 1\n", 0),
        ];
        foreach ((string source, int expected) in cases)
        {
            PscpAnalysisResult analysis = AnalyzeRaw(source);
            string[] marked = analysis.SemanticTokens
                .Where(token => token.Modifiers.Contains("deprecated"))
                .Select(token => source.Substring(token.Span.Start, token.Span.Length))
                .ToArray();
            if (marked.Length != expected || marked.Any(text => text is not "chmin" and not "chmax"))
            {
                failures.Add($"LanguageServerDeprecationMarks: expected {expected} marks, got [{string.Join(", ", marked)}] in\n{source}");
            }
        }
    }

    // Guide §5.6: 10,000 lines analyse within 2 s; CI fails only past three times the budget.
    private static void VerifyLargeFileAnalysisBudget(List<string> failures)
    {
        StringBuilder source = new();
        for (int i = 0; i < 1_250; i++)
        {
            source.Append($$"""
                int step{{i}}(int n, int seed) {
                    mut int total{{i}} = seed
                    for i in 0..<n {
                        total{{i}} += i * seed
                    }
                    return total{{i}}
                }
                += step{{i}}(3, {{i}})

                """);
        }

        string text = source.ToString();
        AnalyzeRaw("let warm = 1");
        Stopwatch watch = Stopwatch.StartNew();
        PscpAnalysisResult? analysis = null;
        if (!TryRunWithin(TimeSpan.FromSeconds(30), () => analysis = AnalyzeRaw(text), out Exception? error) || analysis is null)
        {
            failures.Add($"LanguageServerLargeFile: the analysis of 10,000 lines did not finish. {error}");
            return;
        }

        if (watch.Elapsed > TimeSpan.FromSeconds(6))
        {
            failures.Add($"LanguageServerLargeFile: 10,000 lines took {watch.ElapsedMilliseconds} ms, over three times the 2 s budget.");
        }

        if (analysis.Diagnostics.Any(diagnostic => diagnostic.Severity == ServerDiagnosticSeverity.Error))
        {
            failures.Add("LanguageServerLargeFile: the generated program reported errors.");
        }
    }

    // `|` is the cursor. Each case is sent as a change followed at once by the request, as an editor does.
    private static async Task VerifyCompletionWhileTypingAsync(LspProbeSession session, List<string> failures)
    {
        const string list = "List<int> xs = new()\n";
        (string Name, string Source, string? Present, string? Absent)[] cases =
        [
            ("end of file", list + "xs.|", "Add", "while"),
            ("before a line", list + "xs.|\nlet y = 1\n", "Add", "while"),
            ("before the same call", list + "xs.|\nxs.Add(1)\n", "Add", "while"),
            ("before a name", list + "xs.|Add(1)\n", "Add", "while"),
            ("started name", list + "xs.Ad|", "Add", "while"),
            ("inside a name", list + "xs.Ad|d(1)\n", "Add", "while"),
            ("null-conditional", list + "xs?.|\n", "Add", "while"),
            ("null-conditional, started name", list + "xs?.Ad|\n", "Add", "while"),
            ("unclosed block", list + "if true {\n    xs.|", "Add", "while"),
            ("unclosed call", list + "foo(xs.|\nlet z = 1\n", "Add", "while"),
            ("argument", list + "+= max(1, xs.|)\n", "Add", "while"),
            ("before a comment", list + "xs.| // note\n", "Add", "while"),
            ("after an unmatched brace", list + "}\nxs.|\n", "Add", "while"),
            ("before an unmatched brace", list + "xs.| }\n", "Add", "while"),
            ("CRLF", "List<int> xs = new()\r\nxs.|\r\nlet y = 1\r\n", "Add", "while"),
            ("after wide characters", "// 한글 😀\n" + list + "/* 😀 */ xs.|\n", "Add", "while"),
            ("parameter", "void g(List<int> ys) {\n    ys.|\n}\n", "Add", "while"),
            ("static type", "Math.|\n", "Sqrt", "while"),
            ("static type, started name", "Math.Sq|\n", "Sqrt", "while"),
            ("input", "stdin.re|\n", "readInt", "while"),
            ("statement start, started name", list + "whi|", "while", "Add"),
            ("type after new, started name", "let q = new Que|\n", "Queue", "while"),
            ("after a finished name", list + "let y = xs |\n", "xs", "Add"),
            ("unmatched bracket", list + "xs].|\n", null, "while"),
        ];

        _ = await session.ReadDiagnosticsAsync();
        int version = 1;
        foreach ((string name, string marked, string? present, string? absent) in cases)
        {
            int offset = marked.IndexOf('|');
            string before = marked[..offset];
            int line = before.Count(character => character == '\n');
            int character = offset - (before.LastIndexOf('\n') + 1);
            await session.SendDidChangeAsync(marked.Remove(offset, 1), ++version);
            IReadOnlyList<string> labels = await session.RequestCompletionLabelsAsync(line, character);
            if ((present is not null && !labels.Contains(present, StringComparer.Ordinal))
                || (absent is not null && labels.Contains(absent, StringComparer.Ordinal)))
            {
                failures.Add($"LanguageServerCompletionWhileTyping: `{name}` should offer `{present}` and not `{absent}`, got {labels.Count}: {string.Join(", ", labels.Take(12))}");
            }
        }
    }

    // The server opened with an unmatched brace, then the brace comes and goes as the user types.
    private static async Task VerifyRecoveryFromUnmatchedBraceAsync(LspProbeSession session, List<string> failures)
    {
        const string valid = "int f(int x) {\n    return x\n}\n+= f(1)\n";
        if ((await session.ReadDiagnosticsAsync()).Count == 0)
        {
            failures.Add("LanguageServerRecoversFromUnmatchedBrace: no diagnostic for the unmatched brace of the opened file.");
        }

        for (int version = 2; version < 12; version++)
        {
            bool broken = version % 2 == 1;
            await session.SendDidChangeAsync(broken ? valid + "}\n" : valid, version);
            int count = (await session.ReadDiagnosticsAsync()).Count;
            if (broken != count > 0)
            {
                failures.Add($"LanguageServerRecoversFromUnmatchedBrace: version {version} reported {count} diagnostics.");
            }
        }

        // A burst: the request behind it is answered from the last version.
        for (int version = 12; version < 60; version++)
        {
            await session.SendDidChangeAsync(valid + new string('}', version % 3), version);
        }

        await session.SendDidChangeAsync(valid, 60);
        int edits = await session.RequestRenameEditCountAsync(line: 3, character: 3, newName: "g");
        if (edits != 2)
        {
            failures.Add($"LanguageServerRecoversFromUnmatchedBrace: renaming `f` after a burst of edits changed {edits} places, expected 2.");
        }

        using JsonDocument symbols = await session.RequestAsync("textDocument/documentSymbol", string.Empty);
        if (symbols.RootElement.GetProperty("result").GetArrayLength() != 1)
        {
            failures.Add($"LanguageServerRecoversFromUnmatchedBrace: unexpected outline {symbols.RootElement.GetRawText()}");
        }
    }

    // Unlike `AnalyzeForEditor`, the text is analysed as it is: line endings and a missing last newline matter here.
    private static PscpAnalysisResult AnalyzeRaw(string text)
        => new PscpAnalyzer().Analyze(new DocumentSnapshot(new Uri("file:///editing.pscp"), 1, text, new LineIndex(text)));
}
