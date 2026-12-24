using System.Diagnostics;
using System.Text;
using Pscp.Transpiler;

// Deeply nested syntax must take time proportional to its size, and the runtime helpers cached between
// transpilations must not carry anything over from one program to the next.
internal static class NestingAndHelperCacheTests
{
    // Doubling the work per level makes these depths unreachable, so the limit does not depend on machine speed.
    private const int Depth = 60;
    private static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(20);

    private const string Prelude =
        """
        int f(int x) { x }
        int g(Func<int, int> h) { h(1) }
        int n = 1
        int[] a = [0]

        """;

    // Compiled and run by the test runner next to its own cases.
    public static IReadOnlyList<TestCase> RuntimeCases { get; } =
    [
        new(
            "NestedCallArgumentsEvaluateOnce",
            """
            mut int calls = 0
            int f(int x) {
                calls += 1
                x + 1
            }
            += f(f(f(f(f(f(f(f(f(f(f(f(0))))))))))))
            += calls
            += Math.Max(f(1), Math.Min(f(f(5)), f(f(f(9)))))
            += f(x: f(x: f(x: 0)))
            += calls
            """,
            "",
            "12\n12\n7\n3\n21\n"),
        new(
            "GeneratorsAsCallArguments",
            """
            int total(IEnumerable<int> xs) { xs.Sum() }
            int pick(int k, IEnumerable<int> xs) { xs.Skip(k).First() }
            int[] a = [3, 1, 2]
            int[] offsets = [10, 20]
            += total(a -> x do x * 2)
            += total(for x in a do x + 1)
            += total(0..<4 -> i do i)
            += total(a -> i, x do i * x)
            += total(a.map(x => x + 1) -> x do x)
            += total(a -> x do total(offsets -> y do x * y))
            += pick(1, a -> x do x * x)
            += pick(k: 2, xs: a -> x do x * 100)
            += total(a -> x {
                let y = x * 3
                y + 1
            })
            """,
            "",
            "12\n9\n6\n5\n9\n180\n1\n200\n21\n"),
        new(
            "NestedLambdasInCallArguments",
            """
            int apply(Func<int, int> h, int x) { h(x) }
            int[] a = [1, 2, 3]
            += apply(x => apply(y => apply(z => x + y + z, 3), 2), 1)
            += apply(x => {
                let k = apply(y => {
                    y * 10
                }, x)
                k + 1
            }, 4)
            += a.map(x => a.map(y => a.map(z => x * y * z).sum()).sum()).sum()
            += apply((int x) => (x > 2 ? f2(x) : f2(-x)), 3)
            int f2(int v) { v * v }
            """,
            "",
            "6\n41\n216\n9\n"),
        new(
            "ChainedAssignments",
            """
            mut int a = 1
            mut int b = 2
            mut int c = 3
            mut int calls = 0
            int next() {
                calls += 1
                calls * 5
            }
            a := b := c := next()
            += (a, b, c, calls)
            a += (b := (c += 1))
            += (a, b, c, calls)
            int[] xs = [0, 0, 0]
            xs[0] = xs[1] := xs[2] := next()
            += xs
            """,
            "",
            "5 5 5 1\n11 6 6 1\n10 10 10\n"),
        new(
            "CollectionAssignmentsEvaluateValueOnce",
            """
            mut int calls = 0
            int next() {
                calls += 1
                calls
            }
            HashSet<int> set = new()
            List<int> list = new()
            Queue<int> queue = new()
            Stack<int> stack = new()
            LinkedList<int> linked = new()
            SortedSet<int> sorted = new()
            Dictionary<int, int> map = new()
            PriorityQueue<int, int> heap = new()
            set += next()
            list += next()
            queue += next()
            stack += next()
            linked += next()
            sorted += next()
            map += (next(), next())
            heap += (next(), next())
            += calls
            set -= next() - 10
            sorted -= next() - 6
            map -= next() - 6
            += (set.Count, sorted.Count, map.Count, calls)
            += (list[0], queue.Peek(), stack.Peek(), linked.First.Value, heap.Peek())
            let added = set += next()
            += added
            """,
            "",
            "10\n0 0 0 13\n2 3 4 5 9\ntrue\n"),
    ];

    public static async Task VerifyAsync(string workspaceRoot, List<string> failures)
    {
        VerifyDeepNesting(failures);
        VerifyNestedArgumentDiagnostics(failures);
        VerifyArgumentSpans(failures);
        await VerifyHelperCacheAsync(workspaceRoot, failures);
    }

    private static string Nest(Func<int, string> open, string middle, Func<int, string> close, int depth = Depth)
    {
        StringBuilder text = new();
        for (int i = 0; i < depth; i++)
        {
            text.Append(open(i));
        }

        text.Append(middle);
        for (int i = depth - 1; i >= 0; i--)
        {
            text.Append(close(i));
        }

        return text.ToString();
    }

    private static void VerifyDeepNesting(List<string> failures)
    {
        (string Name, string Code)[] valid =
        [
            ("call", "+= " + Nest(_ => "f(", "n", _ => ")")),
            ("call with an operator", "+= " + Nest(_ => "f(1 + ", "n", _ => ")")),
            ("first argument", "+= " + Nest(_ => "Math.Max(", "n", _ => ", 1)")),
            ("last argument", "+= " + Nest(_ => "Math.Max(1, ", "n", _ => ")")),
            ("named argument", "+= " + Nest(_ => "f(x: ", "n", _ => ")")),
            ("space call", "+= " + Nest(_ => "f (", "n", _ => ")")),
            ("call in an index", "+= " + Nest(_ => "a[f(", "0", _ => ")]")),
            ("cast", "+= " + Nest(_ => "(int)(", "n", _ => ")")),
            ("lambda", "+= " + Nest(i => $"g(x{i} => ", "1", _ => ")")),
            ("typed lambda", "+= " + Nest(i => $"g((int x{i}) => ", "1", _ => ")")),
            ("block lambda", "+= " + Nest(i => $"g(x{i} => {{\n", "1", _ => "\n})")),
            ("block lambda with a local", "+= " + Nest(i => $"g(x{i} => {{\nlet y{i} = ", "1", i => $"\ny{i}\n}})")),
            ("conditional argument", "+= " + Nest(_ => "f(if n == 1 then ", "1", _ => " else 2)")),
            ("one-line if", Nest(_ => "if n == 1 then f(", "1", _ => ") else f(2)")),
            ("interpolation", "+= " + Nest(_ => "$\"{f(", "1", _ => ")}\"", 20)),
            ("generator argument", "+= " + Nest(i => $"sum(0..<2 -> i{i} do ", "1", _ => ")", 30)),
            ("generator source", "+= " + Nest(_ => "sum(", "a", i => $" -> i{i} do 1)", 30)),
            ("for generator argument", "+= " + Nest(i => $"sum(for i{i} in 0..<2 do ", "1", _ => ")", 30)),
            ("assignment chain", "mut int p = 0\n" + string.Concat(Enumerable.Repeat("p := ", Depth)) + "1"),
            ("parenthesized compound chain", "mut int p = 0\n" + Nest(_ => "p += (", "1", _ => ")")),
            ("collection add chain", "HashSet<bool> seen = new()\n" + Nest(_ => "seen += (", "true", _ => ")")),
        ];
        (string Name, string Code)[] invalid =
        [
            ("unclosed calls", "+= " + Nest(_ => "f(", "", _ => "")),
            ("unclosed calls with an argument", "+= " + Nest(_ => "f(", "n", _ => "")),
            ("wrong closers", "+= " + Nest(_ => "f(", "n", _ => "]")),
            ("unclosed lambdas", "+= " + Nest(i => $"g(x{i} => ", "", _ => "")),
            ("unclosed block lambdas", "+= " + Nest(i => $"g(x{i} => {{\n", "", _ => "")),
            ("generators without a body", "+= " + Nest(i => $"sum(0..<2 -> i{i} ", "1", _ => ")")),
            ("dangling arrows", "+= " + Nest(_ => "f(n -> ", "n", _ => ")")),
        ];

        foreach ((string name, string code) in valid)
        {
            TranspilationResult? result = TranspileWithinLimit(name, code, failures);
            if (result is not null && (!result.Success || result.CSharpCode.Length == 0))
            {
                failures.Add($"DeepNesting: {name} has errors\n{string.Join("\n", result.Diagnostics.Take(5))}");
            }
        }

        foreach ((string name, string code) in invalid)
        {
            TranspilationResult? result = TranspileWithinLimit(name, code, failures);
            if (result is { Success: true })
            {
                failures.Add($"DeepNesting: {name} should be reported as an error");
            }
        }

        TranspilationResult? calls = TranspileWithinLimit("call count", valid[0].Code, failures);
        if (calls is not null && !calls.CSharpCode.Contains(string.Concat(Enumerable.Repeat("f(", Depth)) + "n" + new string(')', Depth), StringComparison.Ordinal))
        {
            failures.Add($"DeepNesting: expected {Depth} nested calls in the generated C#\n{calls.CSharpCode}");
        }
    }

    // Runs on a background thread so that a hang is reported instead of stopping the test run. Its stack is large
    // enough that the nesting itself cannot overflow it.
    private static TranspilationResult? TranspileWithinLimit(string name, string code, List<string> failures)
    {
        TranspilationResult? result = null;
        Exception? error = null;
        Thread thread = new(
            () =>
            {
                try
                {
                    result = PscpTranspiler.Transpile(Normalize(Prelude + code + "\n"));
                }
                catch (Exception ex)
                {
                    error = ex;
                }
            },
            64 * 1024 * 1024)
        {
            IsBackground = true,
        };
        Stopwatch watch = Stopwatch.StartNew();
        thread.Start();
        if (!thread.Join(TimeLimit))
        {
            failures.Add($"DeepNesting: {name} did not finish in {watch.Elapsed.TotalSeconds:0} s");
            return null;
        }

        if (error is not null)
        {
            failures.Add($"DeepNesting: {name} threw {error}");
            return null;
        }

        return result;
    }

    // An argument is parsed once, so an error inside it is reported once, where it is.
    private static void VerifyNestedArgumentDiagnostics(List<string> failures)
    {
        (string Marked, int Errors)[] cases =
        [
            ("+= f(f(f(1 + ^)))", 1),
            ("+= f(f(1 ^2))", 1),
            ("+= f(^if n == 1 then 2)", 1),
            ("+= sum(a -> x ^x)", 1),
            ("+= g(x => f(x +^ ))", 1),
        ];
        foreach ((string marked, int errors) in cases)
        {
            string source = Normalize(Prelude + marked + "\n");
            int expected = source.IndexOf('^');
            source = source.Remove(expected, 1);
            Diagnostic[] reported = PscpTranspiler.Check(source).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();
            int start = reported.Length == 0 ? -1 : reported[0].Span.Start;
            while (expected < source.Length && source[expected] == ' ')
            {
                expected++;
            }

            if (reported.Length != errors || start != expected)
            {
                failures.Add($"NestedArgumentDiagnostics: `{marked}` expected {errors} error(s) at {expected}\n{string.Join("\n", reported.Select(diagnostic => diagnostic.ToString()))}");
            }
        }
    }

    // The editor finds expressions by span: every argument keeps the span of its own source text.
    private static void VerifyArgumentSpans(List<string> failures)
    {
        const string code = "+= f(f(n + 1)) + sum(a -> x do x * 2) + sum(for y in a do y)";
        string source = Normalize(Prelude + code + "\n");
        PscpFrontEndResult frontEnd = PscpTranspiler.Analyze(source);
        foreach (string text in new[] { "f(f(n + 1))", "f(n + 1)", "n + 1", "x * 2" })
        {
            int start = source.LastIndexOf(text, StringComparison.Ordinal);
            string? type = frontEnd.GetExpressionTypeDisplay(new TextSpan(start, text.Length));
            if (type != "int")
            {
                failures.Add($"ArgumentSpans: `{text}` should have type int, got {type ?? "none"}");
            }
        }
    }

    private static async Task VerifyHelperCacheAsync(string workspaceRoot, List<string> failures)
    {
        string[] sources = Directory.GetFiles(Path.Combine(workspaceRoot, "tests", "TestCodes"), "*.pscp", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(path => Normalize(File.ReadAllText(path)))
            .Append(string.Empty)
            .Append("+= 1\n")
            .ToArray();
        TranspilationOptions[] options =
        [
            new(HelperEmission: HelperEmissionMode.Compact),
            new(HelperEmission: HelperEmissionMode.Verbose),
        ];
        (string Source, TranspilationOptions Options)[] jobs = sources.SelectMany(source => options.Select(option => (source, option))).ToArray();
        string[] forward = jobs.Select(job => PscpTranspiler.Transpile(job.Source, job.Options).CSharpCode).ToArray();

        // Another order and concurrent use give the same C#.
        for (int i = jobs.Length - 1; i >= 0; i--)
        {
            if (PscpTranspiler.Transpile(jobs[i].Source, jobs[i].Options).CSharpCode != forward[i])
            {
                failures.Add($"HelperCache: job {i} depends on the programs transpiled before it");
                return;
            }
        }

        string[][] concurrent = await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            string[] results = new string[jobs.Length];
            for (int i = 0; i < jobs.Length; i++)
            {
                int index = (i * 7 + worker * 13) % jobs.Length;
                results[index] = PscpTranspiler.Transpile(jobs[index].Source, jobs[index].Options).CSharpCode;
            }

            return results;
        })));
        if (concurrent.Any(results => !results.SequenceEqual(forward)))
        {
            failures.Add("HelperCache: concurrent transpilation changed the generated C#");
        }
    }

    private static string Normalize(string source) => source.Replace("\r\n", "\n", StringComparison.Ordinal);
}
