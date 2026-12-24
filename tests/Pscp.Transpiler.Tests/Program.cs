using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Pscp.Transpiler;

internal sealed record TestCase(string Name, string Source, string Input, string ExpectedOutput)
{
    public IReadOnlyList<string> ExpectedWarnings { get; init; } = Array.Empty<string>();

    public bool LargeStack { get; init; }

    // Compare like `pscp test` (guide §14.5): trailing spaces of a line and trailing blank lines are ignored.
    public bool CompareAsSample { get; init; }

    // The program tests a check that only Debug builds make (spec §29.2).
    public bool DebugOnly { get; init; }
}

internal static class Program
{
    // `cli` runs only the tests of `pscp run` / `pscp test` builds, which also run on Windows in CI.
    public static Task<int> Main(string[] args)
        => args is ["cli"] ? TestRunner.RunCliAsync() : TestRunner.RunAsync();
}

internal static partial class TestRunner
{
    public static async Task<int> RunCliAsync()
    {
        string workspaceRoot = FindWorkspaceRoot();
        List<string> failures = [];
        await CliDirectBuildTests.VerifyAsync(workspaceRoot, Path.Combine(workspaceRoot, ".generated-tests"), failures);
        foreach (string failure in failures)
        {
            Console.Error.WriteLine(new string('-', 80));
            Console.Error.WriteLine(failure);
        }

        Console.WriteLine(failures.Count == 0 ? "All CLI build tests passed." : $"{failures.Count} CLI build tests failed.");
        return failures.Count == 0 ? 0 : 1;
    }

    public static async Task<int> RunAsync()
    {
        string workspaceRoot = FindWorkspaceRoot();
        string generatedRoot = Path.Combine(workspaceRoot, ".generated-tests");
        Directory.CreateDirectory(generatedRoot);

        List<TestCase> testCases =
        [
            new(
                "BasicInputOutput",
                """
                int n =
                int m =
                += n + m
                """,
                "2 3",
                "5\n"),
            new(
                "ReadIntCornerCases",
                """
                int a =
                int b =
                += a
                += b
                """,
                "+7 -2147483648",
                "7\n-2147483648\n"),
            new(
                "ConstLetLoweringRuntime",
                """
                let mod = 16769023
                let nl = '\n'
                let msg = "ok"
                += mod % 10
                += msg
                += int nl
                """,
                "",
                "3\nok\n10\n"),
            new(
                "LambdaBlockInputShorthand",
                """
                int n =
                let papers = (0..<n -> _ {
                    int w, h =
                    (min w h, max w h)
                }).sort()
                += papers[0].1
                += papers[^1].2
                """,
                "3\n3 2\n5 7\n4 1\n",
                "1\n7\n"),
            new(
                "LineReaderAfterTokenInput",
                """
                int n =
                string text = stdin.line()
                += n
                += text
                """,
                "3\nabc\n",
                "3\nabc\n")
            {
                ExpectedWarnings = ["deprecated"],
            },
            new(
                "CharGridAfterTokenInput",
                """
                int n =
                char[][] grid = stdin.charGrid(n)
                += grid[0]
                += grid[1]
                """,
                "2\nab\ncd\n",
                "ab\ncd\n")
            {
                ExpectedWarnings = ["deprecated"],
            },
            new(
                "RecursionAndSpaceCall",
                """
                rec int fact(int n) {
                    if n <= 1 then 1 else n * fact(n - 1)
                }

                int n =
                += fact n
                """,
                "5",
                "120\n"),
            new(
                "RangeSpreadAndCollection",
                """
                int n =
                int[] parent = [0..<n]
                let extra = [100, ..parent, 200]
                += extra
                """,
                "4",
                "100 0 1 2 3 200\n"),
            new(
                "TupleAndSwap",
                """
                (int, int, int) p = (6, 1, 4)
                mut int a = 1
                mut int b = 2
                (a, b) = (b, a)
                += p.2
                += (a, b)
                """,
                "",
                "1\n2 1\n"),
            new(
                "ImplicitReturnConstructorAndSortWith",
                """
                record struct Edge(int U, int V, long W, int Id)

                int[] parent = [0..1]
                int[] size = [1, 2]

                rec int find(int x) {
                    if x == parent[x] then x
                    else parent[x] := find(parent[x])
                }

                bool unite(int x, int y) {
                    var a = find(x)
                    var b = find(y)
                    if a == b then return false

                    if size[a] < size[b] {
                        (a, b) = (b, a)
                    }

                    parent[b] = a
                    size[a] += size[b]
                    return true
                }

                Edge[] edges = [Edge(1, 2, 7L, 1), Edge(1, 2, 3L, 2)]
                let sorted = edges.sortWith((a, b) => a.W <=> b.W)

                += sorted[0].Id
                += unite(0, 1)
                += find(0)
                """,
                "",
                "2\ntrue\n1\n"),
            new(
                "BuilderAggregationAndFastFor",
                """
                int n =
                let squares = [0..<n -> i do i * i]
                let total = sum { for x in squares do x }
                += total
                """,
                "4",
                "14\n"),
            new(
                "DefaultRangeStepSemantics",
                """
                let forward = [1..3]
                let descendingStepped = [3..-1..1]
                += forward
                += descendingStepped
                """,
                "",
                "1 2 3\n3 2 1\n"),
            new(
                "HelpersAndDirectApi",
                """
                int n =
                let arr = stdin.array<int>(n)
                let doubled = arr.map(x => x * 2).filter(x => x > 2)
                += doubled.sum()
                """,
                "4 1 2 3 4",
                "18\n")
            {
                ExpectedWarnings = ["deprecated"],
            },
            new(
                "BinaryMinMaxIntrinsic",
                """
                int a = 7
                int b = 3
                += min a b
                += max a b
                """,
                "",
                "3\n7\n"),
            new(
                "BitwiseOperators",
                """
                int a = 6
                long b = 3L
                bool p = true
                bool q = false
                let andValue = a & int b
                let orValue = a |
                    int b
                let xorValue = a ^ int b
                let xorKeyword = p xor q
                += andValue
                += orValue
                += xorValue
                += p & q
                += p | q
                += xorKeyword
                """,
                "",
                "2\n7\n5\nfalse\ntrue\ntrue\n"),
            new(
                "ComparatorAndOutVarDecl",
                """
                int n =
                PriorityQueue<int, int> pq = new(int.desc)

                for i in 0..<n {
                    int x =
                    pq.Enqueue(x, x)
                }

                while pq.Count > 0 {
                    pq.TryDequeue(out int x, out _)
                    += x
                }
                """,
                "4 2 5 1 3",
                "5\n3\n2\n1\n"),
            new(
                "RefOutInAndChMinMax",
                """
                bool update(ref int x, out int y, in int z) {
                    x += z
                    y = x
                    true
                }

                mut int x = 5
                mut int y;

                _ = update(ref x, out y, in x)
                _ = chmin(ref x, 3)
                _ = chmax(ref y, 20)
                += (x, y)
                """,
                "",
                "3 20\n")
            {
                ExpectedWarnings = ["deprecated"],
            },
            new(
                "RecordStructWithInterface",
                """
                record struct Job(int Id, int Arrival, long Time) : IComparable<Job> {
                    public readonly int CompareTo(Job other) {
                        if Arrival == other.Arrival {
                            return Time <=> other.Time
                        }
                        Arrival <=> other.Arrival
                    }
                }

                Job a = new(0, 1, 5L)
                Job b = new(1, 1, 2L)
                += a.CompareTo(b)
                """,
                "",
                "1\n"),
            new(
                "RecordPrimaryConstructorGeneratorMax",
                """
                record struct Dish(long T, long A, long B) {
                    operator<=>(other) => T <=> other.T
                }

                int n =
                let dishes = [0..<n -> _ {
                    long t, a, b =
                    new Dish(t, a, b)
                }]

                var result = max (dishes -> x do x.A + x.B)
                += result
                """,
                "2\n1 2 3\n2 10 20\n",
                "30\n"),
            new(
                "ClassMembersNamedArgsAndCStyleFor",
                """
                class Counter {
                    List<int> values;

                    Counter(int capacity) {
                        values = new(capacity: capacity)
                    }

                    void add(int x) => values.Add(x)

                    int sum() {
                        var total = 0
                        for (int i = 0; i < values.Count; i++) {
                            total += values[i]
                        }
                        total
                    }
                }

                Counter c = new(4)
                c.add(1)
                c.add(2)
                c.add(3)
                += c.sum()
                """,
                "",
                "6\n"),
            new(
                "LocalFunctionAndBuilderBlock",
                """
                int solve(int n) {
                    int twice(int x) {
                        x * 2
                    }

                    let total = sum [0..<n -> i {
                        let t = twice(i)
                        t + 1
                    }]
                    total
                }

                int n =
                += solve(n)
                """,
                "4",
                "16\n"),
            new(
                "TopLevelFunctionCaptureAndValueAwareBlocks",
                """
                var bug = 0

                int solve() {
                    if bug == 0 {
                        bug++
                        return bug
                    }

                    0..<1 -> _ {
                        bug--
                    }
                    bug
                }

                void touch() {
                    bug <=< 2
                }

                += solve()
                touch()
                += solve()
                += bug
                """,
                "",
                "1\n1\n1\n"),
            new(
                "TupleBindingPostfixAndIs",
                """
                (int, int, int) item = (1, 2, 3)
                let (a, _, c) = item
                mut int i = 0
                int[] arr = [10, 20, 30]
                let first = arr[i++]
                if first is 10 {
                    += (a, c, i)
                }
                """,
                "",
                "1 3 1\n"),
            new(
                "ConversionKeywords",
                """
                let a = int "123"
                let b = int true
                let c = bool "TRUE"
                let d = bool 0
                let e = string 123
                += a + b
                += c
                += d
                += e
                """,
                "",
                "124\ntrue\nfalse\n123\n"),
            new(
                "PipeConversionAndShadowedAggregationBindings",
                """
                int n =
                int[n][n] a =
                int[n][n] b =

                = sum (0..<n -> i do
                    sum (0..<n -> j do
                        (0..<n).Any(c => a[i][c] is 1 && b[c][j] is 1) |> int
                    )
                )
                """,
                "2\n1 0\n0 1\n1 0\n0 1\n",
                "2"),
            new(
                "StatementLoopShadowedBinding",
                """
                int n = 3
                int[] a = [10, 20, 30]
                mut int total = 0
                for a in 0..<n do total += a
                += total
                """,
                "",
                "3\n"),
            new(
                "GeneratorAndValueAssignment",
                """
                int[] parent = [0, 1, 2, 3]
                let assigned = parent[1] := 7
                parent[3] = assigned
                let total = sum (0..<4 -> i do parent[i])
                += assigned
                += total
                """,
                "",
                "7\n16\n"),
            new(
                "GeneratorBlockReturnSumInference",
                """
                int n, k =
                int[n] h =

                var low = 0
                var high = 1000000000
                var result = 0

                while low <= high {
                    let mid = low + (high - low) / 2

                    let cnt = sum (0..<n -> a {
                        let l = a > 0 and abs(h[a] - h[a - 1]) > mid
                        let r = a < n - 1 and abs(h[a] - h[a + 1]) > mid
                        return int(l or r)
                    })

                    if cnt <= k {
                        result = mid
                        high = mid - 1
                    } else {
                        low = mid + 1
                    }
                }

                += result
                """,
                "3 1 1 2 3",
                "1\n"),
            new(
                "ForGeneratorAndSlice",
                """
                string text = "abcdef"
                int[] arr = [10, 20, 30, 40, 50]
                let total = sum (for i in 0..<arr.Length do arr[i])
                += total
                += text[1..<^1]
                += text[^1]
                += arr[..<^2]
                """,
                "",
                "150\nbcde\nf\n10 20 30\n"),
            new(
                "TargetTypedNewBangAndListAddAssign",
                """
                int n = 4
                List<int>[] graph = new![n]
                graph[0] += 1
                graph[0] += 2
                graph[2] += 3
                += graph[0]
                += graph[1].Count
                += graph[2]
                """,
                "",
                "1 2\n0\n3\n"),
            new(
                "KnownDataStructureOperators",
                """
                HashSet<int> seen = new()
                Queue<int> q = new()
                Stack<int> s = new()
                PriorityQueue<int, int> pq = new(int.desc)

                let firstSeen = seen += 3
                let secondSeen = seen += 3

                q += 10
                q += 20
                s += 7
                s += 8
                pq += (5, 5)
                pq += (1, 1)

                += (firstSeen, secondSeen)
                += (~q, --q, ~s, --s)
                += (~pq, --pq)
                """,
                "",
                "true false\n10 10 8 8\n5 5\n"),
            new(
                "OrderingShorthandAndSectionLabels",
                """
                record struct Job(int Id, int Arrival, long Time) {
                    operator<=>(other) =>
                        if Arrival == other.Arrival then Time <=> other.Time
                        else Arrival <=> other.Arrival
                }

                class Runner {
                    private int secret() => 5

                    int solve() => secret()
                }

                Job[] jobs = [new(0, 1, 5L), new(1, 0, 3L), new(2, 1, 2L)]
                let ordered = jobs.sortWith(Job.asc)
                Runner runner = new()
                += ordered[0].Id
                += ordered[1].Id
                += runner.solve()
                """,
                "",
                "1\n2\n5\n"),
            new(
                "InterpolatedStringAndArrayZero",
                """
                int n = 4
                int[] values = Array.zero(n)
                for i in 0..<n do values[i] = i + 1
                let msg = $"sum = {sum values}"
                += msg
                """,
                "",
                "sum = 10\n")
            {
                ExpectedWarnings = ["deprecated"],
            },
            new(
                "CoordinateCompressionHelpers",
                """
                int n =
                int[n] xs =

                let sorted = xs.sort().distinct()
                let index = sorted.index()
                let compressed = [xs -> x do index[x]]

                += compressed
                """,
                "6 50 10 50 20 10 30",
                "3 0 3 1 0 2\n"),
            new(
                "ThenStatementFormsAndMathPassThrough",
                """
                bool positive(int x) {
                    if x > 0 then return true
                    false
                }

                int x = 9
                mut int y = 0
                if positive(x) then
                    y = int Math.Sqrt(x)
                += y
                """,
                "",
                "3\n"),
            new(
                "MultilineBinaryOperators",
                """
                bool a = true
                bool b = true
                int x = 3
                int y = 3

                if a and
                   b then
                    += 1

                if x ==
                   y then
                    += 2
                """,
                "",
                "1\n2\n"),
            new(
                "MultilineCollectionLiteral",
                """
                let l = [
                1,
                2,
                3
                ]
                += l
                """,
                "",
                "1 2 3\n"),
            new(
                "ArraySortPassThrough",
                """
                int[] values = [3, 1, 2]
                Array.Sort(values)
                += values
                """,
                "",
                "1 2 3\n"),
            new(
                "AggregateHelperFamily",
                """
                int[] arr = [1, 2, 3, 4, 2]
                += count(arr, x => x % 2 == 0)
                += any(arr, x => x > 3)
                += all(arr, x => x > 0)
                += find(arr, x => x > 3)
                += findIndex(arr, x => x == 3)
                += findLastIndex(arr, x => x == 2)
                """,
                "",
                "3\ntrue\ntrue\n4\n2\n4\n"),
            new(
                "V06IntrinsicShadowing",
                """
                rec int gcd(int a, int b) {
                    if b == 0 then a
                    else gcd(b, a % b) + 0
                }

                int x = 6
                += gcd(10, x)
                """,
                "",
                "2\n"),
            new(
                "V06CanonicalStdinApi",
                """
                int n = stdin.readInt()
                int[] values = stdin.readArray<int>(n)
                string line = stdin.readLine()
                += values.sum()
                += line
                """,
                "3 1 2 3\nhello\n",
                "6\nhello\n"),
            new(
                "V06KnownDataStructureRewrites",
                """
                Dictionary<int, int> dict;
                SortedSet<int> sorted;
                HashSet<int> seen;

                += dict += (1, 10)
                += dict += (1, 20)
                += dict[1]
                += sorted += 5
                += sorted -= 5
                += seen += 7
                += seen += 7
                """,
                "",
                "true\nfalse\n10\ntrue\ntrue\ntrue\nfalse\n"),
            new(
                "V06CollectionDictionaryHelpers",
                """
                int[] arr = [3, 1, 3, 2]
                let counts = arr.groupCount()
                let aliases = arr.freq()
                let positions = arr.sort().distinct().index()
                += counts[3]
                += aliases[1]
                += positions[2]
                """,
                "",
                "2\n1\n1\n")
            {
                ExpectedWarnings = ["deprecated"],
            },
            new(
                "ThisMemberAndTypedInput",
                """
                class Counter {
                    mut int value;

                    void add(int delta) {
                        this.value += delta
                    }

                    int total() => this.value
                }

                Counter c = new()
                int extra = stdin.readInt()
                c.add(extra)
                c.add(2)
                += c.total()
                """,
                "5",
                "7\n"),
            new(
                "TupleSortByInference",
                """
                int n = 3
                (int, int)[n] arr =
                let sorted = arr.sortBy(x => x.1)
                += sorted[0]
                += sorted[1]
                += sorted[2]
                """,
                "2 1 1 5 2 3",
                "1 5\n2 1\n2 3\n"),
            new(
                "SumByMinByMaxByHelpers",
                """
                record struct Point(int X, int Y)

                Point[] points = [new(1, 10), new(2, 3), new(3, 7)]
                += sumBy(points, p => p.Y)
                += minBy(points, p => p.Y).X
                += maxBy(points, p => p.Y).X
                """,
                "",
                "20\n2\n1\n"),
            new(
                "NestedArrayReaderAndInterpolation",
                """
                int n =
                int m =
                int[][] grid = stdin.nestedArray<int>(n, m)
                += $"first={grid[0][0]}, last={grid[^1][^1]}"
                """,
                "2 3 1 2 3 4 5 6",
                "first=1, last=6\n")
            {
                ExpectedWarnings = ["deprecated"],
            },
            new(
                "MatchWhenAsIdentifiers",
                """
                int match = 1
                int when = 2
                += match + when
                """,
                "",
                "3\n"),
            new(
                "MathIntrinsicFamilyV06",
                """
                += clamp(10, 0, 7)
                += gcd(12, 18)
                += lcm(12, 18)
                double x = 3.5
                += floor(x)
                += ceil(x)
                += round(x)
                += pow(2, 10)
                += popcount(13)
                += bitLength(16)
                """,
                "",
                "7\n6\n36\n3\n4\n4\n1024\n3\n5\n"),
            new(
                "SwitchExpressionPassThrough",
                """
                int x = 2
                let y = x switch { 1 => 10, 2 => 20, _ => 0 }
                += y
                """,
                "",
                "20\n"),
            new(
                "TupleAndGenericReturnTypes",
                """
                (int, int) pair(int a) {
                    return (a, a + 1)
                }

                List<int> wrap(int a) {
                    List<int> result
                    result += a
                    return result
                }

                let p = pair(3)
                += p.2
                += wrap(7).Count
                """,
                "",
                "4\n1\n"),
            new(
                "SideEffectingPriorityQueueAndDictionaryAdd",
                """
                PriorityQueue<int, int> pq
                pq += stdin.tuple2<int, int>()
                Dictionary<int, int> d
                d += stdin.tuple2<int, int>()
                let rest = stdin.int()
                += pq.Count
                += d[30]
                += rest
                """,
                "10 20 30 40 50",
                "1\n40\n50\n")
            {
                ExpectedWarnings = ["deprecated"],
            },
            new(
                "ChminEvaluatesTargetOnce",
                """
                mut int calls = 0
                int idx() {
                    calls += 1
                    return 1
                }

                int[] d = [10, 20]
                chmin(ref d[idx()], 5)
                += calls
                += d[1]
                """,
                "",
                "1\n5\n")
            {
                ExpectedWarnings = ["deprecated"],
            },
            new(
                "ConditionalAssignmentStatements",
                """
                // `a >=> b` is `a = min a b`, `a <=< b` is `a = max a b` (spec §12.7).
                mut int low = 100
                mut int high = -5
                low >=> 10
                high <=< 20
                low >=> 50
                high <=< 3
                += (low, high)

                // The target is evaluated once, before the value; an indexer target goes through temporaries.
                mut int calls = 0
                int idx() {
                    calls += 1
                    1
                }
                int[] d = [10, 20, 30]
                List<long> xs = [5L, 6L]
                Dictionary<string, int> best = new()
                best["a"] = 7
                d[idx()] >=> 5
                xs[idx()] >=> 1L
                best["a"] <=< 9
                d[0] <=< d[2] + 1
                += d
                += xs
                += (best["a"], calls)

                // Default order: NaN is the smallest value, strings compare ordinally, tuples element-wise.
                mut double r = 1.0
                r >=> 0.25 + 0.5
                += r
                r >=> double.NaN
                += r
                mut string s = "b"
                s >=> "B"
                += s
                mut (int, int) p = (5, 0)
                p >=> (3, 4)
                p >=> (3, 9)
                += p

                // A place, a member, a one-line if branch, a loop body and a ref parameter.
                record struct Box(int v)
                Box[] boxes = [Box(1)]
                boxes[0].v <=< 4
                += boxes[0].v
                mut int m = 7
                if m > 5 then m >=> 1 else m <=< 100
                += m
                mut int top = 0
                [3, 9, 4] -> v { top <=< v }
                for i in 0..<3 {
                    if i % 2 == 0 then top <=< 10 * i
                }
                += top
                void relax(ref int t, int v) {
                    t >=> v
                }
                relax(ref top, 2)
                += top
                void lower(int v) => top >=> v
                lower(1)
                += top

                // `>=` and `<=` stay comparisons, also as a tail value.
                bool ge(int a, int b) => a >= b
                bool le(int a, int b) {
                    a <= b
                }

                += (ge(3, 2), le(3, 2), if low >= 10 then "yes" else "no")
                """,
                "",
                "10 20\n31 5 30\n5 1\n9 2\n0.75\nNaN\nB\n3 4\n4\n1\n20\n2\n1\ntrue false yes\n"),


            new(
                "HoistedAggregatesInRefAndStructContexts",
                """
                record struct Bag(int[] Items) {
                    public int Total() => sum (0..<Items.Length -> i do Items[i])
                }

                void relax(ref int best, int[] values) {
                    best >=> min values
                }


                mut int best = 100
                relax(ref best, [7, 3, 9])
                += Bag([1, 2, 3]).Total()
                += best
                """,
                "",
                "6\n3\n"),
            new(
                "OneLineIfWithVoidAndOutputBranches",
                """
                mut int c = 0
                void inc() {
                    c += 1
                }

                void paint(int v) {
                    += v * 10
                }

                0..<3 -> i {
                    if i % 2 == 0 then inc() else paint(i)
                    if i == 2 then paint(i) else += i
                }
                += c
                """,
                "",
                "0\n10\n1\n20\n2\n"),
            new(
                "ReassignedImmutableBindingIsNotConst",
                """
                bool ok = true
                int n =
                if n > 1 {
                    ok = false
                }
                += ok
                """,
                "5",
                "false\n")
            {
                ExpectedWarnings = ["is immutable but is modified"],
            },
            new(
                "CompoundBitwiseAssignmentsAndCharJoin",
                """
                mut int x = 1
                x |= 4
                x ^= 1
                x <<= 3
                mut long y = 256
                y >>= 2
                y &= 12L
                += x
                += y
                let a = [3, 1]
                stdout.join(',', a)
                += ""
                """,
                "",
                "32\n0\n3,1\n"),
            new(
                "RangeBoundEvaluatedOnceInLevelOrderBfs",
                """
                Queue<int> q
                q += 0
                while q.Count > 0 {
                    mut int width = 0
                    0..<q.Count -> _ {
                        let x = --q
                        width += 1
                        if 2 * x + 2 < 7 {
                            q += 2 * x + 1
                            q += 2 * x + 2
                        }
                    }
                    += width
                }
                List<int> v = [1, 2]
                for i in 0..<v.Count do v += i
                += v.Count
                """,
                "",
                "1\n2\n4\n4\n"),
            new(
                "LongRangeBoundsUseLongCounters",
                """
                long hi =
                mut long c = 0
                for i in 2147483646..hi {
                    c += 1
                    if c > 5 then break
                }
                += c
                long big = 3000000000
                += [big..big + 2]
                long n = 3
                += sum (0..<n -> i do i * 1000000000)
                """,
                "2147483648",
                "3\n3000000000 3000000001 3000000002\n3000000000\n"),
            new(
                "RangesWithStartAfterEndAreEmpty",
                """
                int a =
                int b =
                int[] xs = [a..b]
                += xs.Length
                let ys = [a..<b -> i do i * 2]
                += ys.Length
                += [5..1].Length
                """,
                "5 1",
                "0\n0\n0\n"),
            new(
                "SwitchArmsAndWithValuesArePscpExpressions",
                """
                record P(int A, int B)
                let t = (5, 6)
                let v = 3
                let s = v switch {
                    1 => 0
                    3 when t.2 > 1 => t.1 + min v 10,
                    int k when k > 100 => k,
                    _ => -1
                }
                += s
                let p = P(1, 2)
                let q = p with { A = t.1 + 1 }
                += q.A
                """,
                "",
                "8\n6\n"),
            new(
                "PassThroughKeepsTokenSeparation",
                """
                int n = 5
                mut int c = 0
                for (int i = 0; i < n - -1; i++) { c += 1 }
                += c
                """,
                "",
                "6\n"),
            new(
                "NestedTupleProjectionAndNumericLiterals",
                """
                let p = ((1, 2), 3)
                += p.1.2
                += 0xFF + 0b101 + 1_000
                += 3_000_000_000L
                += 1.5f
                += 2m
                """,
                "",
                "2\n1260\n3000000000\n1.5\n2\n"),
            new(
                "PipeIntoIntrinsicsAndFunctions",
                """
                int[] arr = [3, 1, 2]
                += arr |> sum
                += arr |> max
                int twice(int v) { v * 2 }
                += 5 |> twice
                += max 1 <| 9
                """,
                "",
                "6\n3\n10\n9\n"),
            new(
                "ConsoleOutputStaysInOrderWithStdout",
                """
                Console.WriteLine("first")
                += "second"
                Console.Write("third")
                Console.WriteLine()
                += "fourth"
                """,
                "",
                "first\nsecond\nthird\nfourth\n"),
            new(
                "GeneratedNamesAvoidUserDeclarations",
                """
                void Run() {
                    += "user run"
                }
                int GeneratedNamesAvoidUserDeclarationsProgram(int x) { x + 1 }
                Run()
                += GeneratedNamesAvoidUserDeclarationsProgram(1)
                """,
                "",
                "user run\n2\n"),
            new(
                "DeepRecursionRunsOnLargeStack",
                """
                int n =
                List<int>[] g = new![n]
                1..<n -> i { g[i - 1] += i }
                rec int depth(int u) {
                    mut int best = 0
                    g[u] -> w { best = max(best, depth(w)) }
                    best + 1
                }
                += depth(0)
                """,
                "200000",
                "200000\n")
            {
                LargeStack = true,
            },
            new(
                "TupleInterpolationWithoutStdoutKeepsSystemIoUsing",
                """
                let pair = (10, 20)
                let text = $"pair={pair}"
                Console.WriteLine(text)
                """,
                "",
                "pair=10 20\n"),
            new(
                "ExplicitLinqUsingAndMethodsCompileWithoutImplicitUsings",
                """
                using System.Linq

                int[] xs = [1, 2, 3, 4]
                let evens = xs.Where(x => x % 2 == 0).ToArray()
                += evens
                """,
                "",
                "2 4\n"),
            new(
                "RecursionInsideLambdaMapAndFilter",
                """
                List<int>[] g = [[1, 2], [3], [], []]
                rec int subtreeSize(int u) {
                    1 + g[u].map(v => subtreeSize(v)).sum()
                }
                += subtreeSize(0)
                """,
                "",
                "4\n"),
            new(
                "PowIntWithLongExponentReturnsLong",
                """
                long compute(long e) {
                    pow(2, e)
                }
                let p = pow(2, 10L)
                += compute(12L)
                += p
                """,
                "",
                "4096\n1024\n"),
            new(
                "HoistedValueBlockWithReturnStringLiteralInStruct",
                """
                record struct WordBag(string[] Words) {
                    public int CountReturnKeyword() => count(Words, w => w == "return")
                }

                WordBag bag = new(["go", "return", "stop", "return"])
                += bag.CountReturnKeyword()
                """,
                "",
                "2\n"),
            new(
                "IndexedLoopContinueKeepsIndex",
                """
                int[] xs = [10, 20, 30]
                xs -> i, x {
                    if x == 10 then continue
                    += (i, x)
                }
                for i, x in xs {
                    if x == 20 then continue
                    += (i, x)
                }
                """,
                "",
                "1 20\n2 30\n0 10\n2 30\n"),
            new(
                "ShadowedConstArithmeticIsUnchecked",
                """
                let x = 10
                if true {
                    let x = 100000
                    += x * x
                }
                += x * x
                """,
                "",
                "1410065408\n100\n"),
            new(
                "SortIntoNonArrayDeclaration",
                """
                int[] xs = [3, 1, 2]
                IEnumerable<int> s = xs.sort()
                += s.count()
                IReadOnlyList<int> r = xs.sort()
                += r[0]
                int[] a = xs.sort()
                += a
                += xs
                """,
                "",
                "3\n1\n1 2 3\n3 1 2\n"),
            new(
                "TypedTupleDeconstructionKeepsTypes",
                """
                mut (long x, string? s) = (1, null)
                x = 10000000000L
                += (x, s ?? "none")
                (int p, int _) = (7, 8)
                += p
                void f() {
                    (long q, int w) = (3, 4)
                    += q * 1000000000000L + w
                }
                f()
                """,
                "",
                "10000000000 none\n7\n3000000000004\n"),
            new(
                "SumBlockAliasesAndWidening",
                """
                int[] xs = [2000000000, 2000000000]
                long s1 = sum { for x in xs do x }
                let x = (sum { for x in xs do (long x) })
                += s1
                += x
                += sum { for i, x in xs do i }
                """,
                "",
                "4000000000\n4000000000\n1\n"),
            new(
                "ConditionalAssignmentToComputedReceiverMember",
                """
                public class Box {
                    public mut int _v = 10
                    public int Val { get => _v; set => _v = value }
                    public mut int F = 10
                }
                Box b = new Box()
                Box getBox() => b
                getBox().Val <=< 5
                += b.Val
                getBox().Val >=> 7
                += b.Val
                getBox().F >=> 30
                += b.F
                getBox().F <=< 30
                += b.F
                """,
                "",
                "10\n7\n10\n30\n"),
            new(
                "ShadowedReassignedBindingKeepsOuterConst",
                """
                let x = 10
                if true {
                    let x = 1
                    x = 2
                    += x
                }
                += x * 3
                """,
                "",
                "2\n30\n")
            {
                ExpectedWarnings = ["immutable"],
            },
        ];

        List<string> failures = [];
        List<Func<Task<string?>>> runs = [];
        testCases.AddRange(LoadConformanceCases(workspaceRoot));
        testCases.AddRange(NestingAndHelperCacheTests.RuntimeCases);
        testCases.AddRange(GeneratedCodeTests.Cases);

        string allCasesDirectory = Path.Combine(generatedRoot, "AllTestCases");
        if (Directory.Exists(allCasesDirectory))
        {
            Directory.Delete(allCasesDirectory, recursive: true);
        }

        Directory.CreateDirectory(allCasesDirectory);
        List<(TestCase Case, string SafeName, string CSharpCode)> compiledCases = [];

        foreach (TestCase testCase in testCases)
        {
            string safeName = "C_" + string.Concat(testCase.Name.Where(char.IsLetterOrDigit));
            TranspilationResult result = PscpTranspiler.Transpile(
                NormalizeSource(testCase.Source),
                new TranspilationOptions("Pscp.Generated." + safeName, safeName + "Program", LargeStack: testCase.LargeStack));

            IReadOnlyList<Diagnostic> errors = result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();
            IReadOnlyList<Diagnostic> warnings = result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Warning).ToArray();

            if (errors.Count > 0)
            {
                failures.Add($"{testCase.Name}: transpiler diagnostics\n{FormatDiagnostics(result.Diagnostics)}\nGenerated:\n{result.CSharpCode}");
                continue;
            }

            if (testCase.ExpectedWarnings.Count == 0)
            {
                if (warnings.Count > 0)
                {
                    failures.Add($"{testCase.Name}: unexpected warnings\n{FormatDiagnostics(result.Diagnostics)}\nGenerated:\n{result.CSharpCode}");
                    continue;
                }
            }
            else if (testCase.ExpectedWarnings.Any(expected => warnings.All(diagnostic => !diagnostic.Message.Contains(expected, StringComparison.OrdinalIgnoreCase))))
            {
                failures.Add($"{testCase.Name}: missing expected warnings\nExpected: {string.Join(", ", testCase.ExpectedWarnings)}\nActual:\n{FormatDiagnostics(result.Diagnostics)}\nGenerated:\n{result.CSharpCode}");
                continue;
            }

            await File.WriteAllTextAsync(Path.Combine(allCasesDirectory, $"{safeName}.cs"), result.CSharpCode, Encoding.UTF8);
            compiledCases.Add((testCase, safeName, result.CSharpCode));
        }

        if (compiledCases.Count > 0)
        {
            StringBuilder dispatcher = new();
            dispatcher.AppendLine("using System;");
            dispatcher.AppendLine("namespace Pscp.Generated;");
            dispatcher.AppendLine("internal static class TestCasesRunner");
            dispatcher.AppendLine("{");
            dispatcher.AppendLine("    public static int Main(string[] args)");
            dispatcher.AppendLine("    {");
            dispatcher.AppendLine("        if (args.Length == 0) return 2;");
            dispatcher.AppendLine("        switch (args[0])");
            dispatcher.AppendLine("        {");
            foreach ((_, string safeName, _) in compiledCases)
            {
                dispatcher.AppendLine($"            case \"{safeName}\": Pscp.Generated.{safeName}.{safeName}Program.Main(); return 0;");
            }

            dispatcher.AppendLine("            default: return 3;");
            dispatcher.AppendLine("        }");
            dispatcher.AppendLine("    }");
            dispatcher.AppendLine("}");

            await File.WriteAllTextAsync(Path.Combine(allCasesDirectory, "TestCasesRunner.cs"), dispatcher.ToString(), Encoding.UTF8);
            string projectFile = CreateProjectFile()
                .Replace("<Nullable>enable</Nullable>", "<Nullable>enable</Nullable>\n    <StartupObject>Pscp.Generated.TestCasesRunner</StartupObject>", StringComparison.Ordinal);
            string projectPath = Path.Combine(allCasesDirectory, "AllTestCases.csproj");
            await File.WriteAllTextAsync(projectPath, projectFile, Encoding.UTF8);

            // Release builds take fast paths that Debug builds replace with checks, so every case runs in both.
            foreach (string configuration in new[] { "Debug", "Release" })
            {
                ProcessResult buildResult = await RunDotnetAsync(
                    $"build \"{projectPath}\" -c {configuration} -nologo -v q -clp:NoSummary",
                    allCasesDirectory,
                    string.Empty);

                if (buildResult.ExitCode != 0)
                {
                    failures.Add($"AllTestCases ({configuration}): generated C# failed to compile\n{buildResult.StdOut}\n{buildResult.StdErr}");
                }
                else
                {
                    string assemblyPath = Path.Combine(allCasesDirectory, "bin", configuration, "net10.0", "AllTestCases.dll");
                    foreach ((TestCase testCase, string safeName, string csharpCode) in compiledCases)
                    {
                        if (testCase.DebugOnly && configuration != "Debug") continue;
                        runs.Add(async () =>
                        {
                            ProcessResult runResult = await RunDotnetAsync(
                                $"\"{assemblyPath}\" \"{safeName}\"",
                                allCasesDirectory,
                                testCase.Input);

                            if (runResult.ExitCode != 0)
                            {
                                return $"{testCase.Name} ({configuration}): generated program failed\nSTDOUT:\n{runResult.StdOut}\nSTDERR:\n{runResult.StdErr}\nGenerated:\n{csharpCode}";
                            }

                            string actual = testCase.CompareAsSample ? NormalizeSampleOutput(runResult.StdOut) : NormalizeOutput(runResult.StdOut);
                            string expected = testCase.CompareAsSample ? NormalizeSampleOutput(testCase.ExpectedOutput) : NormalizeOutput(testCase.ExpectedOutput);
                            return string.Equals(actual, expected, StringComparison.Ordinal)
                                ? null
                                : $"{testCase.Name} ({configuration}): output mismatch\nExpected: {Escape(expected)}\nActual:   {Escape(actual)}\nGenerated:\n{csharpCode}";
                        });
                    }
                }
            }
        }

        // Each case runs in its own isolated child process against the prebuilt test assembly.
        using (SemaphoreSlim gate = new(Math.Clamp(Environment.ProcessorCount, 2, 8)))
        {
            string?[] outcomes = await Task.WhenAll(runs.Select(async run =>
            {
                await gate.WaitAsync();
                try
                {
                    return await run();
                }
                finally
                {
                    gate.Release();
                }
            }));
            failures.AddRange(outcomes.OfType<string>());
        }

        await VerifySampleProgramsBuildAsync(workspaceRoot, generatedRoot, failures);
        VerifyBinaryMinMaxLowering(failures);
        VerifyConstLetLowering(failures);
        VerifyPipeConversionAndShadowedBindingLowering(failures);
        VerifyDirectRangeBuilderLowering(failures);
        VerifyDirectGeneratorAggregateLowering(failures);
        VerifyDirectRangeCollectionLowering(failures);
        VerifyDirectFastForLowering(failures);
        VerifyRecordPrimaryConstructorMaxAndRangeLowering(failures);
        VerifyImplicitReturnConstructorSortAndHoistedRangeLowering(failures);
        VerifyInterpolatedStringLowering(failures);
        VerifyDotNetPassThroughLowering(failures);
        VerifyStructObjectInitializerLowering(failures);
        VerifyImplicitFieldAccessibilityLowering(failures);
        VerifyAutoConstructArrayDeclarationLowering(failures);
        VerifyReverseCompareToLowering(failures);
        VerifyPostfixStatementLowering(failures);
        VerifyRuntimeAvoidsDynamicHelpers(failures);
        VerifySemanticDiagnostics(failures);
        VerifyExplicitStdinArraySpecialization(failures);
        VerifyCompactAndVerboseHelperEmission(failures);
        VerifyCompactSequenceMemberPruning(failures);
        VerifyRangeLoopLoweringSemantics(failures);
        VerifyLineReaderAlignment(failures);
        VerifyCollectionSeparatorTolerance(failures);
        VerifyDiscardLoopLowering(failures);
        VerifyShorthandInputAvoidsGenericHelpers(failures);
        VerifyLambdaInputShorthandLowering(failures);
        VerifySortByLowering(failures);
        VerifyCompactPrunesStdoutRender(failures);
        VerifyStringSplitCopyOutputStaysCompact(failures);
        VerifyDictionaryIndexTypeAvoidsStdoutFallback(failures);
        VerifyRuntimeHelperFormatting(failures);
        VerifyEmptyMinMaxPolicy(failures);
        VerifyMathIntrinsicLowering(failures);
        VerifyV06MathLowering(failures);
        VerifySwitchExpressionLowering(failures);
        VerifyRunAndFlushShape(failures);
        VerifyExplainHeaderEmission(failures);
        VerifyWarningDiagnostics(failures);
        VerifyRemovedGenericReadSurface(failures);
        VerifyHoistedValueBlocksAvoidThunks(failures);
        GeneratedCodeTests.VerifyShapes(failures);
        VerifyCodeReviewRegressionShapes(failures);
        VerifyBugReviewRegressions(failures);
        VerifyCodeReviewDiagnostics(failures);
        VerifyIntrinsicCatalogsAgree(failures);
        VerifyConditionalAssignment(failures);
        VerifyIssueRegressionShapes(failures);
        VerifyAnalyzerFrontEndBindings(failures);
        await NestingAndHelperCacheTests.VerifyAsync(workspaceRoot, failures);
        await VerifyLanguageServerCStyleForAndPatternVariableRenameAsync(failures);
        await VerifyLanguageServerDiagnosticsAndIntrinsicCompletionAsync(failures);
        await VerifyLanguageServerDotNetCompletionAsync(failures);
        await VerifyLanguageServerCollectionCompletionRenameAndFreshDiagnosticsAsync(failures);
        await VerifyLanguageServerLoopBlockAndIndexerDiagnosticsAsync(failures);
        await VerifyLanguageServerCollectionMutationAndNullableLoopAsync(failures);
        await VerifyLanguageServerRecordCollectionInferenceAndRenameAsync(failures);
        await VerifyLanguageServerOutlineAndNavigationAsync(failures);
        await VerifyLanguageServerSpaceCallSignatureHelpAsync(failures);
        await VerifyLanguageServerRenameRefusalsAsync(failures);
        await VerifyLanguageServerMalformedMessagesAsync(failures);
        await VerifyLanguageServerLocalHidesDotNetTypeAsync(failures);
        await VerifyLanguageServerDestructuringAndV07InferenceAsync(failures);
        await VerifyLanguageServerEditingAsync(workspaceRoot, failures);
        await VerifyCliLargeStdinEarlyExitAsync(workspaceRoot, generatedRoot, failures);
        await VerifyCliTranspilePrintKeepsStdoutCleanAsync(workspaceRoot, generatedRoot, failures);
        await CliDirectBuildTests.VerifyAsync(workspaceRoot, generatedRoot, failures);

        if (failures.Count > 0)
        {
            Console.Error.WriteLine("Smoke tests failed.");
            foreach (string failure in failures)
            {
                Console.Error.WriteLine(new string('-', 80));
                Console.Error.WriteLine(failure);
            }

            return 1;
        }

        Console.WriteLine($"All {testCases.Count} transpiler smoke tests passed.");
        return 0;
    }


    // Generated-code shapes for fixes to reported issues whose behavior a run in the test harness cannot show.
    private static void VerifyIssueRegressionShapes(List<string> failures)
    {
        // #12: `sum { for ... }` accumulates through the Debug-checked `__PscpSeq.add`, in both the declaration
        // and the expression lowering.
        TranspilationResult sumBlock = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                int[] xs = [2000000000, 2000000000]
                int total = sum { for x in xs do x }
                += total
                += 1 + sum { for x in xs do x }
                """),
            new TranspilationOptions("Pscp.Generated", "SumBlockCheckedProgram"));
        string sumBlockCode = GetUserCodePortion(sumBlock.CSharpCode);
        if (Reported(sumBlock.Diagnostics).Count > 0
            || sumBlockCode.Contains("+= ", StringComparison.Ordinal)
            || Regex.Matches(sumBlockCode, @"__PscpSeq\.add\(").Count < 2)
        {
            failures.Add($"IssueRegression #12: expected checked accumulation in sum blocks\n{FormatDiagnostics(sumBlock.Diagnostics)}\nGenerated:\n{sumBlock.CSharpCode}");
        }

        // #18: PSCP2108 is reported once per binding, not once per name.
        IReadOnlyList<Diagnostic> shadowed = PscpTranspiler.Check(NormalizeSource(
            """
            void f() {
                let x = 1
                x = 2
            }
            let x = 10
            x = 20
            += x
            """));
        if (shadowed.Count(diagnostic => diagnostic.EffectiveCode == "PSCP2108") != 2)
        {
            failures.Add($"IssueRegression #18: expected PSCP2108 for both bindings named `x`\n{FormatDiagnostics(shadowed)}");
        }

        // #18: conditional assignment needs a default order (spec §25.1) through tuples and for collections.
        IReadOnlyList<Diagnostic> ordering = PscpTranspiler.Check(NormalizeSource(
            """
            mut List<int> a = []
            a >=> [1]
            mut (int, List<int>) t = (1, [])
            t <=< (2, [])
            mut (int, string) ok = (1, "a")
            ok >=> (0, "b")
            += ok
            """));
        if (ordering.Count(diagnostic => diagnostic.EffectiveCode == "PSCP2502") != 2)
        {
            failures.Add($"IssueRegression #18: expected PSCP2502 for the list and the tuple holding a list only\n{FormatDiagnostics(ordering)}");
        }

        string constLowering = GetUserCodePortion(PscpTranspiler.Transpile(
            NormalizeSource(
                """
                let x = 10
                if true {
                    let x = 1
                    x = 2
                    += x
                }
                += x * 3
                """),
            new TranspilationOptions("Pscp.Generated", "ConstPerDeclarationProgram")).CSharpCode);
        if (!constLowering.Contains("const int x = 10;", StringComparison.Ordinal))
        {
            failures.Add($"IssueRegression #18: a reassigned inner `x` kept the outer `x` from becoming const\nGenerated:\n{constLowering}");
        }

        // #18: a nested collection type is recognized when fully qualified, and `+=` of a queue into a list of
        // queues adds one element.
        IReadOnlyList<Diagnostic> nested = PscpTranspiler.Check(NormalizeSource(
            """
            List<Queue<int>> qs = []
            Queue<int> q = []
            qs += q
            += qs.Count
            """));
        if (nested.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
        {
            failures.Add($"IssueRegression #18: `List<Queue<int>> += Queue<int>` was rejected\n{FormatDiagnostics(nested)}");
        }
    }

    private static void VerifyBinaryMinMaxLowering(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                int a = 7
                int b = 3
                let lo = min a b
                let hi = max a b
                += (lo, hi)
                """),
            new TranspilationOptions("Pscp.Generated", "BinaryMinMaxLoweringProgram"));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"BinaryMinMaxLowering: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        if (!result.CSharpCode.Contains("System.Math.Min(a, b)", StringComparison.Ordinal)
            || !result.CSharpCode.Contains("System.Math.Max(a, b)", StringComparison.Ordinal))
        {
            failures.Add($"BinaryMinMaxLowering: expected System.Math lowering not found\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifyConstLetLowering(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                let mod = 16769023
                let big = 16769023L
                let pi = 3.5
                let ok = true
                let nl = '\n'
                let msg = "hello"
                var mutable = 1
                let runtime = mod + mutable
                += runtime
                """),
            new TranspilationOptions("Pscp.Generated", "ConstLetLoweringProgram"));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"ConstLetLowering: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        string userCode = GetUserCodePortion(result.CSharpCode);
        if (!userCode.Contains("const int mod = 16769023;", StringComparison.Ordinal)
            || !userCode.Contains("const long big = 16769023L;", StringComparison.Ordinal)
            || !userCode.Contains("const double pi = 3.5;", StringComparison.Ordinal)
            || !userCode.Contains("const bool ok = true;", StringComparison.Ordinal)
            || !userCode.Contains("const char nl = '\\n';", StringComparison.Ordinal)
            || !userCode.Contains("const string msg = \"hello\";", StringComparison.Ordinal)
            || !userCode.Contains("var mutable = 1;", StringComparison.Ordinal)
            || userCode.Contains("const int runtime", StringComparison.Ordinal)
            || userCode.Contains("var mod = 16769023;", StringComparison.Ordinal))
        {
            failures.Add($"ConstLetLowering: expected immutable literal let bindings to lower to C# const only when safe\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifyPipeConversionAndShadowedBindingLowering(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                int n =
                int[n][n] a =
                int[n][n] b =

                = sum (0..<n -> i do
                    sum (0..<n -> j do
                        (0..<n).Any(c => a[i][c] is 1 && b[c][j] is 1) |> int
                    )
                )
                """),
            new TranspilationOptions("Pscp.Generated", "PipeConversionAndShadowedBindingLoweringProgram"));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"PipeConversionAndShadowedBindingLowering: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        string userCode = GetUserCodePortion(result.CSharpCode);
        if (!userCode.Contains("? 1 : 0", StringComparison.Ordinal)
            || userCode.Contains("Convert.ToInt32", StringComparison.Ordinal)
            || !userCode.Contains("for (int i = 0; i < n; i++)", StringComparison.Ordinal)
            || !userCode.Contains("a[i][c] is 1", StringComparison.Ordinal)
            || !userCode.Contains("b[c][j] is 1", StringComparison.Ordinal))
        {
            failures.Add($"PipeConversionAndShadowedBindingLowering: expected direct bool-to-int pipe and generated binding aliases\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifyRuntimeAvoidsDynamicHelpers(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                int[] values = [1, 2, 3]
                += sum values
                += sumBy(values, x => x * x)
                """),
            new TranspilationOptions("Pscp.Generated", "RuntimeAvoidsDynamicHelpersProgram"));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"RuntimeAvoidsDynamicHelpers: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        if (result.CSharpCode.Contains("dynamic", StringComparison.Ordinal))
        {
            failures.Add($"RuntimeAvoidsDynamicHelpers: generated runtime still contains dynamic\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifyDirectRangeBuilderLowering(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                int n = 4
                int[] squares = [0..<n -> i do i * i]
                += squares
                """),
            new TranspilationOptions("Pscp.Generated", "DirectRangeBuilderLoweringProgram"));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"DirectRangeBuilderLowering: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        string userCode = GetUserCodePortion(result.CSharpCode);
        if (!userCode.Contains("new int[", StringComparison.Ordinal)
            || !userCode.Contains("for (int", StringComparison.Ordinal)
            || userCode.Contains("__start", StringComparison.Ordinal)
            || userCode.Contains("__end", StringComparison.Ordinal)
            || userCode.Contains("__PscpSeq.rangeInt", StringComparison.Ordinal)
            || userCode.Contains("Enumerable.Select", StringComparison.Ordinal)
            || userCode.Contains("__PscpSeq.expr", StringComparison.Ordinal))
        {
            failures.Add($"DirectRangeBuilderLowering: expected direct array-fill lowering not found\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifyDirectGeneratorAggregateLowering(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                int n = 5
                let total = sum (0..<n -> i {
                    let value = i * i
                    return value
                })
                += total
                """),
            new TranspilationOptions("Pscp.Generated", "DirectGeneratorAggregateLoweringProgram"));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"DirectGeneratorAggregateLowering: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        string userCode = GetUserCodePortion(result.CSharpCode);
        if (!userCode.Contains("for (int", StringComparison.Ordinal)
            || userCode.Contains("__PscpSeq.rangeInt", StringComparison.Ordinal)
            || userCode.Contains("Enumerable.Select", StringComparison.Ordinal)
            || userCode.Contains("Enumerable.Sum", StringComparison.Ordinal)
            || userCode.Contains("__PscpThunk.run", StringComparison.Ordinal)
            || userCode.Contains("object total = default", StringComparison.Ordinal))
        {
            failures.Add($"DirectGeneratorAggregateLowering: expected fused loop lowering not found\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifyDirectRangeCollectionLowering(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                int n = 4
                int[] values = [0..<n]
                += values
                """),
            new TranspilationOptions("Pscp.Generated", "DirectRangeCollectionLoweringProgram"));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"DirectRangeCollectionLowering: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        string userCode = GetUserCodePortion(result.CSharpCode);
        if (!userCode.Contains("new int[", StringComparison.Ordinal)
            || !userCode.Contains("for (int", StringComparison.Ordinal)
            || userCode.Contains("__start", StringComparison.Ordinal)
            || userCode.Contains("__end", StringComparison.Ordinal)
            || userCode.Contains("__PscpSeq.rangeInt", StringComparison.Ordinal)
            || userCode.Contains("__PscpSeq.toArray", StringComparison.Ordinal))
        {
            failures.Add($"DirectRangeCollectionLowering: expected direct range materialization not found\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifyDirectFastForLowering(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                int n = 4
                0..<n -> i {
                    += i
                }
                """),
            new TranspilationOptions("Pscp.Generated", "DirectFastForLoweringProgram"));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"DirectFastForLowering: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        string userCode = GetUserCodePortion(result.CSharpCode);
        if (!userCode.Contains("for (int", StringComparison.Ordinal)
            || userCode.Contains("foreach (var i in", StringComparison.Ordinal)
            || userCode.Contains("__PscpSeq.rangeInt", StringComparison.Ordinal))
        {
            failures.Add($"DirectFastForLowering: expected direct range loop not found\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifyRecordPrimaryConstructorMaxAndRangeLowering(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                record struct Dish(long T, long A, long B) {
                    operator<=>(other) => T <=> other.T
                }

                int n =
                let dishes = [0..<n -> _ {
                    long t, a, b =
                    new Dish(t, a, b)
                }]

                var result = max (dishes -> x do x.A + x.B)
                += result
                """),
            new TranspilationOptions("Pscp.Generated", "RecordPrimaryConstructorMaxAndRangeProgram"));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"RecordPrimaryConstructorMaxAndRangeLowering: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        string userCode = GetUserCodePortion(result.CSharpCode);
        if (!userCode.Contains("= System.Math.Max(0, n);", StringComparison.Ordinal)
            || !userCode.Contains("Dish[] dishes = new Dish[__pscp_count", StringComparison.Ordinal)
            || !userCode.Contains("long result = default!;", StringComparison.Ordinal)
            || !userCode.Contains("foreach (var x in dishes)", StringComparison.Ordinal)
            || userCode.Contains("object result", StringComparison.Ordinal)
            || userCode.Contains("Comparer<object>", StringComparison.Ordinal)
            || userCode.Contains("Enumerable.Select", StringComparison.Ordinal)
            || userCode.Contains("0 < n ?", StringComparison.Ordinal)
            || userCode.Contains(": 0", StringComparison.Ordinal))
        {
            failures.Add($"RecordPrimaryConstructorMaxAndRangeLowering: expected typed direct max/range lowering not found\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifyImplicitReturnConstructorSortAndHoistedRangeLowering(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                record struct Edge(int U, int V, long W, int Id)

                int[] parent = [0..1]
                int[] size = [1, 2]

                rec int find(int x) {
                    if x == parent[x] then x
                    else parent[x] := find(parent[x])
                }

                bool unite(int x, int y) {
                    var a = find(x)
                    var b = find(y)
                    if a == b then return false

                    if size[a] < size[b] {
                        (a, b) = (b, a)
                    }

                    parent[b] = a
                    size[a] += size[b]
                    return true
                }

                Edge[] edges = [Edge(1, 2, 7L, 1), Edge(1, 2, 3L, 2)]
                let sorted = edges.sortWith((a, b) => a.W <=> b.W)
                += sorted[0].Id
                """),
            new TranspilationOptions("Pscp.Generated", "ImplicitReturnConstructorSortAndHoistedRangeProgram"));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"ImplicitReturnConstructorSortAndHoistedRangeLowering: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        string userCode = GetUserCodePortion(result.CSharpCode);
        if (userCode.Contains("return ((a, b) = (b, a));", StringComparison.Ordinal)
            || !userCode.Contains("(a, b) = (b, a);", StringComparison.Ordinal)
            || !userCode.Contains("return (parent[x] = find(parent[x]));", StringComparison.Ordinal)
            || !userCode.Contains("new Edge(1, 2, 7L, 1)", StringComparison.Ordinal)
            || userCode.Contains("Edge(1, 2, 7L, 1)", StringComparison.Ordinal) && !userCode.Contains("new Edge(1, 2, 7L, 1)", StringComparison.Ordinal)
            || !userCode.Contains("parent = new int[2];", StringComparison.Ordinal)
            || userCode.Contains("__PscpThunk.run", StringComparison.Ordinal))
        {
            failures.Add($"ImplicitReturnConstructorSortAndHoistedRangeLowering: expected statement/value lowering shape not found\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifyInterpolatedStringLowering(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                int x = 3
                += $"value={x}"
                """),
            new TranspilationOptions("Pscp.Generated", "InterpolatedStringLoweringProgram"));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"InterpolatedStringLowering: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        string userCode = GetUserCodePortion(result.CSharpCode);
        if (!userCode.Contains("$\"value={x}\"", StringComparison.Ordinal)
            || userCode.Contains("__PscpRender.format", StringComparison.Ordinal))
        {
            failures.Add($"InterpolatedStringLowering: expected direct C# interpolation not found\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifyDotNetPassThroughLowering(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                int[] values = [9, 4, 16]
                Array.Sort(values)
                += Math.Sqrt(values[0])
                """),
            new TranspilationOptions("Pscp.Generated", "DotNetPassThroughLoweringProgram"));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"DotNetPassThroughLowering: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        string userCode = GetUserCodePortion(result.CSharpCode);
        if (!userCode.Contains("Array.Sort(values);", StringComparison.Ordinal)
            || !userCode.Contains("Math.Sqrt(values[0])", StringComparison.Ordinal)
            || userCode.Contains("__PscpSeq", StringComparison.Ordinal))
        {
            failures.Add($"DotNetPassThroughLowering: expected direct .NET API lowering not found\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifyStructObjectInitializerLowering(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                struct PointData {
                    mut int X, Y
                }

                PointData point = new(1, 2)
                += point.X + point.Y
                """),
            new TranspilationOptions("Pscp.Generated", "StructObjectInitializerLoweringProgram"));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"StructObjectInitializerLowering: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        string userCode = GetUserCodePortion(result.CSharpCode);
        if (!userCode.Contains("new PointData { X = 1, Y = 2 }", StringComparison.Ordinal))
        {
            failures.Add($"StructObjectInitializerLowering: expected object-initializer lowering not found\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifyImplicitFieldAccessibilityLowering(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                class Worker {
                    record struct Job(int Id)
                    List<Job> jobs
                }

                struct PointData {
                    mut int X, Y
                }
                """),
            new TranspilationOptions("Pscp.Generated", "ImplicitFieldAccessibilityLoweringProgram"));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"ImplicitFieldAccessibilityLowering: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        string userCode = GetUserCodePortion(result.CSharpCode);
        if (!userCode.Contains("public readonly List<Job> jobs = new();", StringComparison.Ordinal)
            || !userCode.Contains("public record struct Job(int Id)", StringComparison.Ordinal)
            || !userCode.Contains("public int X;", StringComparison.Ordinal)
            || !userCode.Contains("public int Y;", StringComparison.Ordinal))
        {
            failures.Add($"ImplicitFieldAccessibilityLowering: expected public members, a readonly auto-constructed field and mutable struct fields\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifyAutoConstructArrayDeclarationLowering(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                int n = 4
                List<int>[] graph = new![n]
                
                int solve() {
                    graph.Length
                }
                += solve()
                """),
            new TranspilationOptions("Pscp.Generated", "AutoConstructArrayDeclarationLoweringProgram"));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"AutoConstructArrayDeclarationLowering: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        string userCode = GetUserCodePortion(result.CSharpCode);
        if (!(userCode.Contains("List<int>[] graph = new List<int>[", StringComparison.Ordinal)
                || userCode.Contains("graph = new List<int>[", StringComparison.Ordinal))
            || !userCode.Contains("graph[", StringComparison.Ordinal)
            || !userCode.Contains("= new List<int>();", StringComparison.Ordinal)
            || userCode.Contains("__PscpSeq.expr", StringComparison.Ordinal))
        {
            failures.Add($"AutoConstructArrayDeclarationLowering: expected direct array auto-construction lowering\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifyReverseCompareToLowering(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                record struct Item(int Value) {
                    operator<=>(left, right) => left.Value <=> right.Value
                }

                PriorityQueue<Item, Item> pq = new(-Item.CompareTo)
                pq += (new(1), new(1))
                pq += (new(3), new(3))
                += (--pq).Value
                """),
            new TranspilationOptions("Pscp.Generated", "ReverseCompareToLoweringProgram"));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"ReverseCompareToLowering: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        string userCode = GetUserCodePortion(result.CSharpCode);
        if (!userCode.Contains("Comparer<Item>.Create((__pscp_l, __pscp_r) => Item.CompareTo(__pscp_r, __pscp_l))", StringComparison.Ordinal))
        {
            failures.Add($"ReverseCompareToLowering: expected reversed comparer lowering not found\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifyPostfixStatementLowering(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                mut int x = 3
                x--
                x++
                += x
                """),
            new TranspilationOptions("Pscp.Generated", "PostfixStatementLoweringProgram"));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"PostfixStatementLowering: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        string userCode = GetUserCodePortion(result.CSharpCode);
        if (!userCode.Contains("x--;", StringComparison.Ordinal)
            || !userCode.Contains("x++;", StringComparison.Ordinal)
            || userCode.Contains("(x--);", StringComparison.Ordinal)
            || userCode.Contains("(x++);", StringComparison.Ordinal))
        {
            failures.Add($"PostfixStatementLowering: expected direct statement lowering not found\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifySemanticDiagnostics(List<string> failures)
    {
        ExpectDiagnostic(
            failures,
            "UndefinedName",
            """
            int x = missing + 1
            += x
            """,
            "Undefined name `missing`.");

        ExpectDiagnostic(
            failures,
            "UnknownIntrinsicMember",
            """
            += stdin.nope()
            """,
            "`stdin` has no member `nope`.");

        ExpectDiagnostic(
            failures,
            "UnknownUserMember",
            """
            class Box {
                mut int value;
            }

            Box box = new()
            += box.nope()
            """,
            "Type `Box` does not contain a member named `nope`.");

        ExpectDiagnostic(
            failures,
            "InvalidNewBang",
            """
            int[][] arr = new![3]
            += arr.Length
            """,
            "`new![n]` fills each element with `new()`, which an array element cannot use.");

        ExpectDiagnostic(
            failures,
            "RecursiveWithoutRec",
            """
            int fact(int n) {
                if n <= 1 then 1 else n * fact(n - 1)
            }
            += fact(5)
            """,
            "`fact` calls itself, so it must be declared `rec`");

        ExpectDiagnostic(
            failures,
            "InvalidComparatorSugar",
            """
            int x = 1
            let bad = x.asc
            += bad
            """,
            "comparator sugar requires a type receiver");

        ExpectDiagnostic(
            failures,
            "InvalidTupleProjection",
            """
            let pair = (1, 2)
            += pair.3
            """,
            "`.3` is out of range: the tuple has 2 elements.");

        ExpectDiagnostic(
            failures,
            "InvalidSliceTarget",
            """
            int x = 1
            += x[..]
            """,
            "A `int` cannot be sliced.");

        ExpectDiagnostic(
            failures,
            "InvalidImplicitReturn",
            """
            int bad() {
                stdout.write(1)
            }
            += bad()
            """,
            "The last expression of `bad` produces no value, but `int` is required.");

        ExpectDiagnostic(
            failures,
            "ArrayAddCall",
            """
            int[] values = [1, 2, 3]
            values.Add(4)
            """,
            "Arrays do not have an `Add` method.");

        ExpectDiagnostic(
            failures,
            "PriorityQueueTryDequeueShape",
            """
            PriorityQueue<int, int> pq = new()
            pq.TryDequeue(out int x)
            += x
            """,
            "requires two `out` arguments");
    }

    private static void VerifyExplicitStdinArraySpecialization(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                int n = 3
                let xs = stdin.readArray<int>(n)
                += xs
                """),
            new TranspilationOptions("Pscp.Generated", "ExplicitStdinArraySpecializationProgram"));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"ExplicitStdinArraySpecialization: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        string userCode = GetUserCodePortion(result.CSharpCode);
        if (!userCode.Contains("__pscp_stdin.readArrayInt(n)", StringComparison.Ordinal)
            || userCode.Contains("readArray<int>(n)", StringComparison.Ordinal))
        {
            failures.Add($"ExplicitStdinArraySpecialization: expected direct stdin.readArrayInt lowering\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifyCompactAndVerboseHelperEmission(List<string> failures)
    {
        const string source = """
            int x = 3
            += x
            """;

        TranspilationResult compact = PscpTranspiler.Transpile(
            NormalizeSource(source),
            new TranspilationOptions("Pscp.Generated", "CompactHelpersProgram", HelperEmissionMode.Compact));
        TranspilationResult verbose = PscpTranspiler.Transpile(
            NormalizeSource(source),
            new TranspilationOptions("Pscp.Generated", "VerboseHelpersProgram", HelperEmissionMode.Verbose));

        if (compact.Diagnostics.Count > 0 || verbose.Diagnostics.Count > 0)
        {
            failures.Add($"CompactAndVerboseHelperEmission: unexpected diagnostics\nCompact:\n{FormatDiagnostics(compact.Diagnostics)}\nVerbose:\n{FormatDiagnostics(verbose.Diagnostics)}");
            return;
        }

        if (compact.CSharpCode.Contains("public static class __PscpSeq", StringComparison.Ordinal)
            || !verbose.CSharpCode.Contains("public static class __PscpSeq", StringComparison.Ordinal))
        {
            failures.Add($"CompactAndVerboseHelperEmission: expected helper pruning difference\nCompact:\n{compact.CSharpCode}\nVerbose:\n{verbose.CSharpCode}");
        }
    }

    private static void VerifyCompactSequenceMemberPruning(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                int[] values = [1, 2, 3]
                let mapped = values.map(x => x + 1)
                += mapped
                """),
            new TranspilationOptions("Pscp.Generated", "CompactSequenceMemberPruningProgram", HelperEmissionMode.Compact));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"CompactSequenceMemberPruning: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        if (!result.CSharpCode.Contains("public static class __PscpSeq", StringComparison.Ordinal)
            || !result.CSharpCode.Contains("public static TResult[] map", StringComparison.Ordinal)
            || result.CSharpCode.Contains("public static T[] filter", StringComparison.Ordinal)
            || result.CSharpCode.Contains("public static int sum(", StringComparison.Ordinal)
            || result.CSharpCode.Contains("public static T[] sort", StringComparison.Ordinal))
        {
            failures.Add($"CompactSequenceMemberPruning: expected only referenced sequence members to be emitted\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifyRangeLoopLoweringSemantics(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                int n = 3
                mut int total = 0
                for i in 3..1 {
                    total += i
                }
                for j in 1..n {
                    total += j
                }
                += total
                """),
            new TranspilationOptions("Pscp.Generated", "RangeLoopLoweringSemanticsProgram"));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"RangeLoopLoweringSemantics: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        string userCode = GetUserCodePortion(result.CSharpCode);
        if (userCode.Contains("__step", StringComparison.Ordinal)
            || userCode.Contains("Range step cannot be zero.", StringComparison.Ordinal)
            || userCode.Contains("? i <=", StringComparison.Ordinal)
            || userCode.Contains("? j <=", StringComparison.Ordinal)
            || userCode.Contains("__start", StringComparison.Ordinal)
            || userCode.Contains("__end", StringComparison.Ordinal))
        {
            failures.Add($"RangeLoopLoweringSemantics: expected direct default-step for-loops without step guards\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifyLineReaderAlignment(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                int n =
                string text = stdin.readLine()
                char[][] grid = stdin.readCharGrid(2)
                += text
                += grid[0]
                """),
            new TranspilationOptions("Pscp.Generated", "LineReaderAlignmentProgram"));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"LineReaderAlignment: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        // Spec §17.4: line readers follow the cursor left by token readers.
        if (!result.CSharpCode.Contains("__pscp_stdin.readLine()", StringComparison.Ordinal)
            || !result.CSharpCode.Contains("__pscp_stdin.readCharGrid(2)", StringComparison.Ordinal)
            || !result.CSharpCode.Contains("_lineStart", StringComparison.Ordinal))
        {
            failures.Add($"LineReaderAlignment: expected the line cursor in the stdin runtime\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifyCollectionSeparatorTolerance(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                let l = [
                1,
                2,
                3
                ]
                += l
                """),
            new TranspilationOptions("Pscp.Generated", "CollectionSeparatorToleranceProgram"));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"CollectionSeparatorTolerance: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifyDiscardLoopLowering(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                let values = [0..<4 -> _ do 1]
                += values
                """),
            new TranspilationOptions("Pscp.Generated", "DiscardLoopLoweringProgram"));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"DiscardLoopLowering: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        string userCode = GetUserCodePortion(result.CSharpCode);
        if (userCode.Contains("_ =", StringComparison.Ordinal))
        {
            failures.Add($"DiscardLoopLowering: expected synthetic loop names instead of per-iteration discard assignments\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifyShorthandInputAvoidsGenericHelpers(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                int n =
                long[n] a =
                += a
                """),
            new TranspilationOptions("Pscp.Generated", "ShorthandInputAvoidsGenericHelpersProgram"));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"ShorthandInputAvoidsGenericHelpers: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        if (result.CSharpCode.Contains("stdin.read<", StringComparison.Ordinal)
            || result.CSharpCode.Contains("stdin.array<", StringComparison.Ordinal))
        {
            failures.Add($"ShorthandInputAvoidsGenericHelpers: expected direct typed scanner lowering only\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifyLambdaInputShorthandLowering(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                int n =
                let papers = (0..<n -> _ {
                    int w, h =
                    (min w h, max w h)
                }).sort()
                += papers[0].1
                """),
            new TranspilationOptions("Pscp.Generated", "LambdaInputShorthandLoweringProgram"));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"LambdaInputShorthandLowering: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        if (result.CSharpCode.Contains("Input shorthand is not supported", StringComparison.Ordinal)
            || !result.CSharpCode.Contains("int w = __pscp_stdin.readInt();", StringComparison.Ordinal)
            || !result.CSharpCode.Contains("int h = __pscp_stdin.readInt();", StringComparison.Ordinal))
        {
            failures.Add($"LambdaInputShorthandLowering: expected lambda block input shorthand to lower to direct typed reads\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifyCompactPrunesStdoutRender(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                int x = 3
                += x
                """),
            new TranspilationOptions("Pscp.Generated", "CompactPrunesStdoutRenderProgram", HelperEmissionMode.Compact));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"CompactPrunesStdoutRender: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        if (result.CSharpCode.Contains("WriteObject", StringComparison.Ordinal)
            || result.CSharpCode.Contains("writeValue", StringComparison.Ordinal)
            || result.CSharpCode.Contains("writelnValue", StringComparison.Ordinal)
            || result.CSharpCode.Contains("public void writeln(long value)", StringComparison.Ordinal)
            || !result.CSharpCode.Contains("public void writeln(int value)", StringComparison.Ordinal))
        {
            failures.Add($"CompactPrunesStdoutRender: expected scalar-only output to avoid generic render helpers\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifyStringSplitCopyOutputStaysCompact(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                mut string? line;
                while (line := Console.ReadLine()) != null {
                    let steps = line.Split(' ')
                    let result = steps.copy()
                    += result
                }
                """),
            new TranspilationOptions("Pscp.Generated", "StringSplitCopyOutputStaysCompactProgram", HelperEmissionMode.Compact));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"StringSplitCopyOutputStaysCompact: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}\nGenerated:\n{result.CSharpCode}");
            return;
        }

        if (result.CSharpCode.Contains("WriteObject", StringComparison.Ordinal)
            || result.CSharpCode.Contains("__PscpRender", StringComparison.Ordinal)
            || result.CSharpCode.Contains("writeValue", StringComparison.Ordinal)
            || result.CSharpCode.Contains("writelnValue", StringComparison.Ordinal)
            || result.CSharpCode.Contains("public void writeln(string? value)", StringComparison.Ordinal)
            || !result.CSharpCode.Contains("public void writeln(string[] values)", StringComparison.Ordinal))
        {
            failures.Add($"StringSplitCopyOutputStaysCompact: expected string-array output to stay on direct stdout helpers only\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifyDictionaryIndexTypeAvoidsStdoutFallback(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                int[] xs = [1, 2, 2]
                let counts = xs.freq()
                += counts[2]
                """),
            new TranspilationOptions("Pscp.Generated", "DictionaryIndexTypeAvoidsStdoutFallbackProgram", HelperEmissionMode.Compact));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"DictionaryIndexTypeAvoidsStdoutFallback: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        if (result.CSharpCode.Contains("writeValue", StringComparison.Ordinal)
            || result.CSharpCode.Contains("writelnValue", StringComparison.Ordinal)
            || result.CSharpCode.Contains("WriteObject", StringComparison.Ordinal))
        {
            failures.Add($"DictionaryIndexTypeAvoidsStdoutFallback: expected dictionary indexer output to stay on direct scalar stdout path\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifySortByLowering(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                (int, int)[] arr = [(2, 1), (1, 5), (2, 3)]
                let sorted = arr.sortBy(x => x.1)
                += sorted[0]
                """),
            new TranspilationOptions("Pscp.Generated", "SortByLoweringProgram"));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"SortByLowering: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        string userCode = GetUserCodePortion(result.CSharpCode);
        if (!userCode.Contains("arr.sortBy(", StringComparison.Ordinal)
            || userCode.Contains("Array.Sort(", StringComparison.Ordinal)
            || userCode.Contains("__PscpThunk.run", StringComparison.Ordinal))
        {
            failures.Add($"SortByLowering: expected the stable sortBy helper\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifyEmptyMinMaxPolicy(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                int[] values = []
                let answer = min(values)
                += answer
                """),
            new TranspilationOptions("Pscp.Generated", "EmptyMinMaxPolicyProgram"));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"EmptyMinMaxPolicy: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        if (!result.CSharpCode.Contains("throw new InvalidOperationException(\"Sequence contains no elements.\")", StringComparison.Ordinal)
            || HasUnguardedSequenceEmptyThrow(result.CSharpCode)
            || result.CSharpCode.Contains("return default!", StringComparison.Ordinal))
        {
            failures.Add($"EmptyMinMaxPolicy: expected empty-sequence checks to be DEBUG-only without default! fallback\nGenerated:\n{result.CSharpCode}");
        }

        TranspilationResult verboseResult = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                += 1
                """),
            new TranspilationOptions("Pscp.Generated", "VerboseEmptyMinMaxPolicyProgram", HelperEmissionMode.Verbose));

        if (verboseResult.Diagnostics.Count > 0)
        {
            failures.Add($"EmptyMinMaxPolicyVerbose: unexpected diagnostics\n{FormatDiagnostics(verboseResult.Diagnostics)}");
            return;
        }

        if (HasUnguardedSequenceEmptyThrow(verboseResult.CSharpCode))
        {
            failures.Add($"EmptyMinMaxPolicyVerbose: expected fallback sequence helpers to keep empty-sequence throws behind DEBUG\nGenerated:\n{verboseResult.CSharpCode}");
        }
    }

    private static void VerifyRuntimeHelperFormatting(List<string> failures)
    {
        string source = NormalizeSource(
            """
            += 1
            """);

        TranspilationResult compactResult = PscpTranspiler.Transpile(
            source,
            new TranspilationOptions("Pscp.Generated", "CompactRuntimeFormattingProgram", HelperEmissionMode.Verbose));

        if (compactResult.Diagnostics.Count > 0)
        {
            failures.Add($"RuntimeHelperFormattingCompact: unexpected diagnostics\n{FormatDiagnostics(compactResult.Diagnostics)}");
            return;
        }

        string compactRuntime = GetRuntimeCodePortion(compactResult.CSharpCode);
        if (!compactRuntime.Contains("public static class __PscpArray{", StringComparison.Ordinal)
            || compactRuntime.Contains("public static class __PscpArray\n{", StringComparison.Ordinal)
            || compactRuntime.Contains("\n    public static T[] zero", StringComparison.Ordinal)
            || !compactRuntime.Contains("#if DEBUG\n", StringComparison.Ordinal)
            || !compactRuntime.Contains("\n#endif\n", StringComparison.Ordinal))
        {
            failures.Add($"RuntimeHelperFormattingCompact: expected compact one-line helper output with line-safe preprocessor directives\nGenerated:\n{compactResult.CSharpCode}");
        }

        TranspilationResult prettyResult = PscpTranspiler.Transpile(
            source,
            new TranspilationOptions("Pscp.Generated", "PrettyRuntimeFormattingProgram", HelperEmissionMode.Verbose, Pretty: true));

        if (prettyResult.Diagnostics.Count > 0)
        {
            failures.Add($"RuntimeHelperFormattingPretty: unexpected diagnostics\n{FormatDiagnostics(prettyResult.Diagnostics)}");
            return;
        }

        string prettyRuntime = GetRuntimeCodePortion(prettyResult.CSharpCode);
        if (!prettyRuntime.Contains("public static class __PscpArray {", StringComparison.Ordinal)
            || prettyRuntime.Contains("public static class __PscpArray\n{", StringComparison.Ordinal)
            || !prettyRuntime.Contains("public static T[] fillNew<T>(int n) where T : new() {", StringComparison.Ordinal))
        {
            failures.Add($"RuntimeHelperFormattingPretty: expected K&R helper style when Pretty is enabled\nGenerated:\n{prettyResult.CSharpCode}");
        }
    }

    private static bool HasUnguardedSequenceEmptyThrow(string csharpCode)
    {
        const string marker = "throw new InvalidOperationException(\"Sequence contains no elements.\")";
        int searchStart = 0;
        while (true)
        {
            int throwIndex = csharpCode.IndexOf(marker, searchStart, StringComparison.Ordinal);
            if (throwIndex < 0)
            {
                return false;
            }

            int debugStart = csharpCode.LastIndexOf("#if DEBUG", throwIndex, StringComparison.Ordinal);
            int previousDebugEnd = csharpCode.LastIndexOf("#endif", throwIndex, StringComparison.Ordinal);
            int nextDebugEnd = csharpCode.IndexOf("#endif", throwIndex, StringComparison.Ordinal);
            if (debugStart < 0 || previousDebugEnd > debugStart || nextDebugEnd < 0)
            {
                return true;
            }

            searchStart = throwIndex + marker.Length;
        }
    }

    private static void VerifyMathIntrinsicLowering(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                double x = 9
                += sqrt(x)
                += abs(-3)
                """),
            new TranspilationOptions("Pscp.Generated", "MathIntrinsicLoweringProgram"));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"MathIntrinsicLowering: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        string userCode = GetUserCodePortion(result.CSharpCode);
        if (!userCode.Contains("System.Math.Sqrt(x)", StringComparison.Ordinal)
            || !userCode.Contains("System.Math.Abs((-3))", StringComparison.Ordinal))
        {
            failures.Add($"MathIntrinsicLowering: expected direct System.Math intrinsic lowering\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifyV06MathLowering(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                int a = clamp(10, 0, 7)
                int g = gcd(12, 18)
                int l = lcm(12, 18)
                let bits = popcount(13)
                let len = bitLength(16)
                += (a, g, l, bits, len)
                """),
            new TranspilationOptions("Pscp.Generated", "V06MathLoweringProgram"));

        if (result.Diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
        {
            failures.Add($"V06MathLowering: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        string userCode = GetUserCodePortion(result.CSharpCode);
        if (!userCode.Contains("System.Math.Clamp", StringComparison.Ordinal)
            || !userCode.Contains("__PscpSeq.gcd", StringComparison.Ordinal)
            || !userCode.Contains("__PscpSeq.lcm", StringComparison.Ordinal)
            || !userCode.Contains("__PscpSeq.popcount", StringComparison.Ordinal)
            || !userCode.Contains("__PscpSeq.bitLength", StringComparison.Ordinal))
        {
            failures.Add($"V06MathLowering: expected v0.6 math lowering not found\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifySwitchExpressionLowering(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                int x = 2
                let p = (5, 6)
                let y = x switch { 1 => 10, 2 when p.2 > 0 => p.1 + min x 3, _ => 0 }
                += y
                """),
            new TranspilationOptions("Pscp.Generated", "SwitchExpressionLoweringProgram"));

        if (result.Diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
        {
            failures.Add($"SwitchExpressionLowering: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        string userCode = GetUserCodePortion(result.CSharpCode);
        if (!userCode.Contains("x switch", StringComparison.Ordinal)
            || !userCode.Contains("1 => 10", StringComparison.Ordinal)
            || !userCode.Contains("2 when (p.Item2 > 0) => (p.Item1 + System.Math.Min(x, 3))", StringComparison.Ordinal)
            || !userCode.Contains("_ => 0", StringComparison.Ordinal))
        {
            failures.Add($"SwitchExpressionLowering: expected lowered switch expression arms not found\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifyRunAndFlushShape(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                += 1
                """),
            new TranspilationOptions("Pscp.Generated", "RunAndFlushShapeProgram"));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"RunAndFlushShape: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        string userCode = GetUserCodePortion(result.CSharpCode);
        if (!userCode.Contains("public static void Main()", StringComparison.Ordinal)
            || !userCode.Contains("Run();", StringComparison.Ordinal)
            || userCode.Contains("System.Threading.Thread", StringComparison.Ordinal)
            || !userCode.Contains("stdout.flush();", StringComparison.Ordinal)
            || !userCode.Contains("private static void Run()", StringComparison.Ordinal)
            || userCode.Contains("finally", StringComparison.Ordinal))
        {
            failures.Add($"RunAndFlushShape: expected Run()+trailing flush shape\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifyExplainHeaderEmission(List<string> failures)
    {
        const string source = """
            // ignored
            int x = 3
            += x
            """;

        string normalized = NormalizeSource(source);
        TranspilationResult result = PscpTranspiler.Transpile(
            normalized,
            new TranspilationOptions("Pscp.Generated", "ExplainHeaderProgram", HelperEmissionMode.Compact, Explain: true, ExplainSource: normalized));

        if (Reported(result.Diagnostics).Count > 0)
        {
            failures.Add($"ExplainHeaderEmission: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            return;
        }

        if (!result.CSharpCode.Contains("PSCP source:", StringComparison.Ordinal)
            || !result.CSharpCode.Contains("int x = 3", StringComparison.Ordinal)
            || result.CSharpCode.Contains("// ignored", StringComparison.Ordinal))
        {
            failures.Add($"ExplainHeaderEmission: expected stripped PSCP comment header\nGenerated:\n{result.CSharpCode}");
        }
    }

    private static void VerifyWarningDiagnostics(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                string? maybe = null
                string text = maybe
                += text
                """),
            new TranspilationOptions("Pscp.Generated", "WarningDiagnosticsProgram"));

        if (result.Diagnostics.All(diagnostic => diagnostic.Severity != DiagnosticSeverity.Warning))
        {
            failures.Add("WarningDiagnostics: expected warning diagnostics.");
            return;
        }

        if (!result.Diagnostics.Any(diagnostic => diagnostic.Message.Contains("nullable", StringComparison.OrdinalIgnoreCase)))
        {
            failures.Add($"WarningDiagnostics: expected a nullable warning\n{FormatDiagnostics(result.Diagnostics)}");
        }
    }

    private static void VerifyHoistedValueBlocksAvoidThunks(List<string> failures)
    {
        TranspilationResult result = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                record struct Bag(int[] Items) {
                    public int Total() => sum (0..<Items.Length -> i do Items[i])
                }

                int n =
                int[n] a =
                let avg = sum(a) / n + count(a, x => x % 2 == 0)
                if any(a, x => x == 2) and n > 0 {
                    += "has2"
                }
                += avg
                += n > 100 ? sum(a) : 0
                """),
            new TranspilationOptions("Pscp.Generated", "HoistProgram"));

        string userCode = GetUserCodePortion(result.CSharpCode);
        int thunkCount = userCode.Split("__PscpThunk.run(").Length - 1;
        if (!result.Success || thunkCount != 1)
        {
            // Only the value inside the conditional branch must stay lazy; everything else is hoisted.
            failures.Add($"HoistedValueBlocksAvoidThunks: expected exactly one thunk, found {thunkCount}\n{FormatDiagnostics(result.Diagnostics)}\n{userCode}");
        }
    }

    private static void VerifyRemovedGenericReadSurface(List<string> failures)
    {
        ExpectDiagnostic(
            failures,
            "RemovedGenericReadSurface",
            """
            int x = stdin.read<int>()
            += x
            """,
            "`stdin` has no member `read`.");
    }

    // Guide §10.1 and §10.4: the outline nests and carries the right kinds, and a name used before its
    // declaration still resolves.
    private static async Task VerifyLanguageServerOutlineAndNavigationAsync(List<string> failures)
    {
        const string source = """
            let MOD = 1000000007

            record struct Point(int x, int y)

            int n =

            rec int find(int v) {
                if v == 0 then v
                else parent[v]
            }

            int[] parent = [0..<n]

            int solve(int v) {
                int inner(int w) { w * 2 }
                inner(v)
            }

            += find n + solve n + MOD + parent[0]
            """;

        await using LspProbeSession session = await LspProbeSession.StartAsync(FindWorkspaceRoot(), NormalizeSource(source));
        _ = await session.ReadDiagnosticsAsync();

        using JsonDocument outline = await session.RequestAsync("textDocument/documentSymbol", string.Empty);
        Dictionary<string, (int Kind, string[] Children)> symbols = new(StringComparer.Ordinal);
        foreach (JsonElement symbol in outline.RootElement.GetProperty("result").EnumerateArray())
        {
            symbols[symbol.GetProperty("name").GetString()!] = (
                symbol.GetProperty("kind").GetInt32(),
                symbol.GetProperty("children").EnumerateArray().Select(child => child.GetProperty("name").GetString()!).ToArray());
        }

        // Constant (14), Struct (23), Variable (13), Function (12).
        foreach ((string name, int kind) in new[] { ("MOD", 14), ("Point", 23), ("n", 13), ("find", 12), ("solve", 12) })
        {
            if (!symbols.TryGetValue(name, out (int Kind, string[] Children) entry))
            {
                failures.Add($"LanguageServerOutline: `{name}` missing from the outline (found {string.Join(", ", symbols.Keys)}).");
            }
            else if (entry.Kind != kind)
            {
                failures.Add($"LanguageServerOutline: `{name}` has kind {entry.Kind}, expected {kind}.");
            }
        }

        if (symbols.TryGetValue("Point", out (int Kind, string[] Children) point)
            && !(point.Children.Contains("x") && point.Children.Contains("y")))
        {
            failures.Add($"LanguageServerOutline: `Point` children are [{string.Join(", ", point.Children)}], expected x and y.");
        }

        if (symbols.TryGetValue("solve", out (int Kind, string[] Children) solve) && !solve.Children.Contains("inner"))
        {
            failures.Add($"LanguageServerOutline: local function `inner` is not a child of `solve` (children: {string.Join(", ", solve.Children)}).");
        }

        // `parent` is declared below `find`, and the spec makes it visible inside it (§7.3).
        using JsonDocument definition = await session.RequestAsync(
            "textDocument/definition",
            ",\"position\":{\"line\":8,\"character\":9}");
        if (!definition.RootElement.TryGetProperty("result", out JsonElement target) || target.ValueKind == JsonValueKind.Null)
        {
            failures.Add("LanguageServerOutline: a forward reference to the top-level `parent` did not resolve.");
        }
    }

    // Guide §9: space-call signature help, with the overload and the active parameter the spec's argument
    // grouping implies.
    private static async Task VerifyLanguageServerSpaceCallSignatureHelpAsync(List<string> failures)
    {
        const string source = """
            int a, b, lo, hi =
            let c = clamp a lo hi
            let d = max (a, b) lo
            += c + d
            """;

        await using LspProbeSession session = await LspProbeSession.StartAsync(FindWorkspaceRoot(), NormalizeSource(source));
        _ = await session.ReadDiagnosticsAsync();

        async Task<(string Label, int Active)> HelpAsync(int line, int character)
        {
            using JsonDocument response = await session.RequestAsync(
                "textDocument/signatureHelp",
                $",\"position\":{{\"line\":{line},\"character\":{character}}}");
            if (!response.RootElement.TryGetProperty("result", out JsonElement result) || result.ValueKind == JsonValueKind.Null)
            {
                return (string.Empty, -1);
            }

            int active = result.GetProperty("activeSignature").GetInt32();
            return (result.GetProperty("signatures")[active].GetProperty("label").GetString() ?? string.Empty,
                result.GetProperty("activeParameter").GetInt32());
        }

        (string Label, int Active) clamp = await HelpAsync(1, 19);
        if (clamp.Label != "clamp(x, lo, hi)" || clamp.Active != 2)
        {
            failures.Add($"LanguageServerSpaceCallSignatureHelp: `clamp a lo ` gave ({clamp.Label}, {clamp.Active}), expected (clamp(x, lo, hi), 2).");
        }

        (string Label, int Active) max = await HelpAsync(2, 19);
        if (max.Label != "max(a, b, ...)" || max.Active != 2)
        {
            failures.Add($"LanguageServerSpaceCallSignatureHelp: `max (a, b) ` gave ({max.Label}, {max.Active}), expected (max(a, b, ...), 2).");
        }
    }

    // Guide §10.3: a rename that would collide, or a new name that is not a legal identifier, is refused with
    // a reason rather than silently doing nothing.
    // #17: a request method sent as a notification (no `id`) gets no response and does not disturb the session;
    // a non-string `method` is an invalid request.
    private static async Task VerifyLanguageServerMalformedMessagesAsync(List<string> failures)
    {
        await using LspProbeSession session = await LspProbeSession.StartAsync(FindWorkspaceRoot(), NormalizeSource("let xs = [1, 2, 3]\n+= xs"));
        _ = await session.ReadDiagnosticsAsync();

        string uri = new Uri(Path.Combine(FindWorkspaceRoot(), ".generated-tests", "lsp-probe.pscp")).AbsoluteUri;
        await session.SendAsync("{\"jsonrpc\":\"2.0\",\"method\":\"textDocument/hover\",\"params\":{\"textDocument\":{\"uri\":\"" + uri + "\"},\"position\":{\"line\":0,\"character\":4}}}");
        await session.SendAsync("{\"jsonrpc\":\"2.0\",\"method\":\"textDocument/rename\",\"params\":{\"textDocument\":{\"uri\":\"" + uri + "\"},\"position\":{\"line\":0,\"character\":4},\"newName\":\"then\"}}");
        await session.SendAsync("{\"jsonrpc\":\"2.0\",\"id\":900,\"method\":123}");
        using (JsonDocument invalid = await session.ReadResponseAsync(900))
        {
            if (!invalid.RootElement.TryGetProperty("error", out JsonElement error) || error.GetProperty("code").GetInt32() != -32600)
            {
                failures.Add($"LanguageServerMalformedMessages: expected -32600 for a non-string method, got {invalid.RootElement.GetRawText()}");
            }
        }

        using JsonDocument hover = await session.RequestAsync("textDocument/hover", ",\"position\":{\"line\":0,\"character\":4}");
        if (!hover.RootElement.TryGetProperty("result", out _))
        {
            failures.Add($"LanguageServerMalformedMessages: hover after the malformed messages failed: {hover.RootElement.GetRawText()}");
        }
    }

    // #16: a local named like a .NET type (`Math`) is the local for hover, and a member name after `.` is not
    // looked up as a top-level type.
    private static async Task VerifyLanguageServerLocalHidesDotNetTypeAsync(List<string> failures)
    {
        await using LspProbeSession session = await LspProbeSession.StartAsync(FindWorkspaceRoot(), NormalizeSource("let Math = 42\n+= Math"));
        _ = await session.ReadDiagnosticsAsync();
        using JsonDocument hover = await session.RequestAsync("textDocument/hover", ",\"position\":{\"line\":1,\"character\":4}");
        string text = hover.RootElement.GetRawText();
        if (text.Contains("System.Math", StringComparison.Ordinal) || !text.Contains("Math", StringComparison.Ordinal))
        {
            failures.Add($"LanguageServerLocalHidesDotNetType: hover on the local `Math` showed {text}");
        }

        int edits = await session.RequestRenameEditCountAsync(1, 4, "m");
        if (edits != 2)
        {
            failures.Add($"LanguageServerLocalHidesDotNetType: renaming the local `Math` edited {edits} places, expected 2.");
        }
    }

    private static Pscp.LanguageServer.PscpAnalysisResult AnalyzeForEditor(string source)
    {
        string text = NormalizeSource(source);
        return new Pscp.LanguageServer.PscpAnalyzer().Analyze(
            new Pscp.LanguageServer.DocumentSnapshot(new Uri("file:///bindings.pscp"), 1, text, new Pscp.LanguageServer.LineIndex(text)));
    }

    // The spans every reference of the symbol declared at the `occurrence`-th `name` points at, or null when
    // that token is not bound to a symbol.
    private static int[]? ReferenceStartsOf(Pscp.LanguageServer.PscpAnalysisResult analysis, string name, int occurrence = 0)
    {
        int[] positions = analysis.Tokens
            .Select((token, index) => (token, index))
            .Where(pair => pair.token.Kind == TokenKind.Identifier && pair.token.Text == name)
            .Select(pair => pair.index)
            .ToArray();
        if (occurrence >= positions.Length || !analysis.TokenToSymbolId.TryGetValue(positions[occurrence], out string? symbolId))
        {
            return null;
        }

        return analysis.References.Where(reference => reference.SymbolId == symbolId).Select(reference => reference.Span.Start).OrderBy(start => start).ToArray();
    }

    private static string? DeclaredTypeOf(Pscp.LanguageServer.PscpAnalysisResult analysis, string name)
        => analysis.Symbols.FirstOrDefault(symbol => symbol.Name == name && !symbol.IsIntrinsic)?.TypeDisplay;

    // Issue #16: the editor binds names like the transpiler (C-style `for` and pattern variables, forward
    // references) and infers the callback helpers, with the token inference as fallback for broken files.
    private static void VerifyAnalyzerFrontEndBindings(List<string> failures)
    {
        Pscp.LanguageServer.PscpAnalysisResult issue = AnalyzeForEditor("""
            let Math = 42
            += Math
            for (int idx = 0; idx < 3; idx++) {
                += idx
            }
            object o = 5
            if o is int v then += v
            """);
        if (ReferenceStartsOf(issue, "idx") is not { Length: 4 })
        {
            failures.Add($"AnalyzerFrontEndBindings: C-style `for` variable `idx` has references [{string.Join(", ", ReferenceStartsOf(issue, "idx") ?? [])}], expected 4.");
        }

        if (ReferenceStartsOf(issue, "v") is not { Length: 2 })
        {
            failures.Add($"AnalyzerFrontEndBindings: pattern variable `v` has references [{string.Join(", ", ReferenceStartsOf(issue, "v") ?? [])}], expected 2.");
        }

        if (ReferenceStartsOf(issue, "Math", 1) is not { Length: 2 })
        {
            failures.Add("AnalyzerFrontEndBindings: `+= Math` is not bound to the local `Math`.");
        }

        // A local of a function is not visible before its declaration (spec §5.1); a function and a top-level
        // variable read inside a function body are (spec §7.3, §10.2).
        Pscp.LanguageServer.PscpAnalysisResult forward = AnalyzeForEditor("""
            += solve()
            int solve() {
                += later
                let later = helper
                later
            }
            let helper = 10
            """);
        if (ReferenceStartsOf(forward, "later") is not null)
        {
            failures.Add("AnalyzerFrontEndBindings: `later` used before its declaration in the same block was bound to it.");
        }

        if (ReferenceStartsOf(forward, "later", 1) is not { Length: 2 })
        {
            failures.Add($"AnalyzerFrontEndBindings: the local `later` has references [{string.Join(", ", ReferenceStartsOf(forward, "later", 1) ?? [])}], expected its declaration and the tail.");
        }

        if (ReferenceStartsOf(forward, "solve") is not { Length: 2 })
        {
            failures.Add("AnalyzerFrontEndBindings: the call to `solve` before its declaration is not bound to it.");
        }

        if (ReferenceStartsOf(forward, "helper") is not { Length: 2 })
        {
            failures.Add("AnalyzerFrontEndBindings: the top-level `helper` read inside `solve` is not bound to it.");
        }

        const string helpers = """
            let xs = [1, 2, 3]
            let doubled = xs.map(x => x * 2L)
            let odd = xs.filter(x => x % 2 == 1)
            let total = xs.fold(0L, (acc, x) => acc + x)
            let prefix = xs.scan(0, (acc, x) => acc + x)
            let named = xs.map(x => $"{x}")
            """;
        foreach ((string label, string source) in new[] { ("front end", helpers), ("token fallback", helpers + "\nlet = \n") })
        {
            Pscp.LanguageServer.PscpAnalysisResult inferred = AnalyzeForEditor(source);
            foreach ((string name, string expected) in new[] { ("doubled", "long[]"), ("odd", "int[]"), ("total", "long"), ("prefix", "int[]"), ("named", "string[]") })
            {
                string? actual = DeclaredTypeOf(inferred, name);
                if (actual != expected)
                {
                    failures.Add($"AnalyzerFrontEndBindings ({label}): `{name}` has type {actual ?? "(none)"}, expected {expected}.");
                }
            }
        }
    }

    private static async Task VerifyLanguageServerCStyleForAndPatternVariableRenameAsync(List<string> failures)
    {
        await using LspProbeSession session = await LspProbeSession.StartAsync(
            FindWorkspaceRoot(),
            NormalizeSource("for (int idx = 0; idx < 3; idx++) {\n    += idx\n}\nobject o = 5\nif o is int v then += v"));
        _ = await session.ReadDiagnosticsAsync();
        int idxEdits = await session.RequestRenameEditCountAsync(1, 7, "k");
        if (idxEdits != 4)
        {
            failures.Add($"LanguageServerCStyleForAndPatternVariableRename: renaming `idx` edited {idxEdits} places, expected 4.");
        }

        int patternEdits = await session.RequestRenameEditCountAsync(4, 12, "w");
        if (patternEdits != 2)
        {
            failures.Add($"LanguageServerCStyleForAndPatternVariableRename: renaming `v` edited {patternEdits} places, expected 2.");
        }
    }

    private static async Task VerifyLanguageServerRenameRefusalsAsync(List<string> failures)
    {
        const string source = """
            int n =
            let xs = [1, 2, 3]
            += n + xs.sum()
            """;

        await using LspProbeSession session = await LspProbeSession.StartAsync(FindWorkspaceRoot(), NormalizeSource(source));
        _ = await session.ReadDiagnosticsAsync();

        async Task<string?> RefusalAsync(string newName)
        {
            using JsonDocument response = await session.RequestAsync(
                "textDocument/rename",
                $",\"position\":{{\"line\":1,\"character\":5}},\"newName\":\"{newName}\"");
            return response.RootElement.TryGetProperty("error", out JsonElement error)
                ? error.GetProperty("message").GetString()
                : null;
        }

        foreach (string rejected in new[] { "n", "then", "__pscpX" })
        {
            if (await RefusalAsync(rejected) is null)
            {
                failures.Add($"LanguageServerRenameRefusals: renaming `xs` to `{rejected}` was accepted.");
            }
        }

        // Shadowing an intrinsic is allowed; it only raises the PSCP5001 information diagnostic.
        if (await RefusalAsync("sum") is string refusal)
        {
            failures.Add($"LanguageServerRenameRefusals: renaming `xs` to `sum` was refused: {refusal}");
        }
    }

    private static async Task VerifyLanguageServerDiagnosticsAndIntrinsicCompletionAsync(List<string> failures)
    {
        const string source = """
            int n =
            stdin.
            """;

        await using LspProbeSession session = await LspProbeSession.StartAsync(FindWorkspaceRoot(), NormalizeSource(source));
        IReadOnlyList<string> diagnostics = await session.ReadDiagnosticsAsync();
        if (diagnostics.Count == 0)
        {
            failures.Add("LanguageServerDiagnosticsAndIntrinsicCompletion: expected diagnostics for incomplete input shorthand.");
            return;
        }

        IReadOnlyList<string> memberLabels = await session.RequestCompletionLabelsAsync(line: 1, character: 6);
        if (!memberLabels.Contains("readInt", StringComparer.Ordinal)
            || !memberLabels.Contains("readArray", StringComparer.Ordinal)
            || !memberLabels.Contains("readCharGrid", StringComparer.Ordinal))
        {
            failures.Add($"LanguageServerDiagnosticsAndIntrinsicCompletion: expected stdin members not found\nActual: {string.Join(", ", memberLabels)}");
        }
    }

    private static async Task VerifyLanguageServerDotNetCompletionAsync(List<string> failures)
    {
        const string source = """
            using System

            let value = Math.Sqrt(4.0)
            Math.
            """;

        await using LspProbeSession session = await LspProbeSession.StartAsync(FindWorkspaceRoot(), NormalizeSource(source));
        _ = await session.ReadDiagnosticsAsync();

        IReadOnlyList<string> rootLabels = await session.RequestCompletionLabelsAsync(line: 2, character: 11);
        if (!rootLabels.Contains("Math", StringComparer.Ordinal)
            || !rootLabels.Contains("Console", StringComparer.Ordinal)
            || !rootLabels.Contains("System", StringComparer.Ordinal))
        {
            failures.Add($"LanguageServerDotNetCompletion: expected root .NET completions not found\nActual: {string.Join(", ", rootLabels)}");
            return;
        }

        IReadOnlyList<string> memberLabels = await session.RequestCompletionLabelsAsync(line: 3, character: 5);
        if (!memberLabels.Contains("Sqrt", StringComparer.Ordinal)
            || !memberLabels.Contains("Pow", StringComparer.Ordinal)
            || memberLabels.Contains("asc", StringComparer.Ordinal))
        {
            failures.Add($"LanguageServerDotNetCompletion: expected Math members not found or comparator leak remained\nActual: {string.Join(", ", memberLabels)}");
        }
    }

    private static async Task VerifyLanguageServerCollectionCompletionRenameAndFreshDiagnosticsAsync(List<string> failures)
    {
        const string source = """
            let value = 1
            += value
            int[] arr = [1, 2, 3]
            arr.
            """;

        await using LspProbeSession session = await LspProbeSession.StartAsync(FindWorkspaceRoot(), NormalizeSource(source));
        _ = await session.ReadDiagnosticsAsync();

        IReadOnlyList<string> memberLabels = await session.RequestCompletionLabelsAsync(line: 3, character: 4);
        if (!memberLabels.Contains("map", StringComparer.Ordinal)
            || !memberLabels.Contains("sortBy", StringComparer.Ordinal)
            || !memberLabels.Contains("Length", StringComparer.Ordinal))
        {
            failures.Add($"LanguageServerCollectionCompletionRenameAndFreshDiagnostics: expected collection and .NET members not found\nActual: {string.Join(", ", memberLabels)}");
        }

        int renameEditCount = await session.RequestRenameEditCountAsync(line: 0, character: 4, newName: "answer");
        if (renameEditCount != 2)
        {
            failures.Add($"LanguageServerCollectionCompletionRenameAndFreshDiagnostics: expected 2 rename edits, got {renameEditCount}");
        }

        await session.SendDidChangeAsync("let ok = [\n1,\n2\n]\n", version: 2);
        IReadOnlyList<string> freshDiagnostics = await session.ReadDiagnosticsAsync();
        if (freshDiagnostics.Count != 0)
        {
            failures.Add($"LanguageServerCollectionCompletionRenameAndFreshDiagnostics: expected diagnostics to clear after a valid edit\nActual: {string.Join(" | ", freshDiagnostics)}");
        }
    }

    private static async Task VerifyLanguageServerLoopBlockAndIndexerDiagnosticsAsync(List<string> failures)
    {
        const string source = """
            int[2][2] grid;
            int[] xs = [0, 1]

            for y in 1..-1..0 {
                if grid[y][xs[0]] == 0 {
                    grid[y][xs[0]] = 1
                    break
                }
            }
            """;

        await using LspProbeSession session = await LspProbeSession.StartAsync(FindWorkspaceRoot(), NormalizeSource(source));
        IReadOnlyList<string> diagnostics = await session.ReadDiagnosticsAsync();
        if (diagnostics.Count != 0)
        {
            failures.Add($"LanguageServerLoopBlockAndIndexerDiagnostics: expected no diagnostics for loop-local break and indexed element assignment\nActual: {string.Join(" | ", diagnostics)}");
        }

        await session.SendDidChangeAsync("let x = 1\nx = 2\n", version: 2);
        IReadOnlyList<string> immutableDiagnostics = await session.ReadDiagnosticsAsync();
        if (!immutableDiagnostics.Any(message => message.Contains("`x` is immutable but is modified here.", StringComparison.Ordinal)))
        {
            failures.Add($"LanguageServerLoopBlockAndIndexerDiagnostics: expected immutable simple assignment diagnostic\nActual: {string.Join(" | ", immutableDiagnostics)}");
        }
    }

    private static async Task VerifyLanguageServerCollectionMutationAndNullableLoopAsync(List<string> failures)
    {
        const string source = """
            mut string? line;
            while (line := Console.ReadLine()) != null {
                let steps = line.Split(' ')
                List<int> errs
                errs += 1
                += steps
            }
            """;

        await using LspProbeSession session = await LspProbeSession.StartAsync(FindWorkspaceRoot(), NormalizeSource(source));
        IReadOnlyList<string> diagnostics = await session.ReadDiagnosticsAsync();
        if (diagnostics.Count != 0)
        {
            failures.Add($"LanguageServerCollectionMutationAndNullableLoop: expected no immutable/nullability diagnostics for collection mutation inside null-guarded loop\nActual: {string.Join(" | ", diagnostics)}");
        }
    }

    private static async Task VerifyLanguageServerRecordCollectionInferenceAndRenameAsync(List<string> failures)
    {
        const string source = """
            record struct Dish(long A, long B) {}

            let dishes = [new Dish(1, 2)]
            let sorted = dishes.copy()
            let best = max (dishes -> x do x.A + x.B)
            += sorted[0].A + best
            """;

        await using LspProbeSession session = await LspProbeSession.StartAsync(FindWorkspaceRoot(), NormalizeSource(source));
        IReadOnlyList<string> diagnostics = await session.ReadDiagnosticsAsync();
        if (diagnostics.Count != 0)
        {
            failures.Add($"LanguageServerRecordCollectionInferenceAndRename: expected no diagnostics\nActual: {string.Join(" | ", diagnostics)}");
        }

        IReadOnlyList<string> inlayHints = await session.RequestInlayHintLabelsAsync();
        if (inlayHints.Count(label => label == ": Dish[]") < 2 || !inlayHints.Contains(": long", StringComparer.Ordinal))
        {
            failures.Add($"LanguageServerRecordCollectionInferenceAndRename: expected Dish[]/long inlay hints\nActual: {string.Join(", ", inlayHints)}");
        }

        IReadOnlyList<string> memberLabels = await session.RequestCompletionLabelsAsync(line: 5, character: 13);
        if (!memberLabels.Contains("A", StringComparer.Ordinal)
            || !memberLabels.Contains("B", StringComparer.Ordinal)
            || memberLabels.Contains("sort", StringComparer.Ordinal))
        {
            failures.Add($"LanguageServerRecordCollectionInferenceAndRename: expected record member completions for indexed element\nActual: {string.Join(", ", memberLabels)}");
        }

        int lambdaRenameEditCount = await session.RequestRenameEditCountAsync(line: 4, character: 26, newName: "dish");
        if (lambdaRenameEditCount != 3)
        {
            failures.Add($"LanguageServerRecordCollectionInferenceAndRename: expected 3 lambda rename edits, got {lambdaRenameEditCount}");
        }

        int memberRenameEditCount = await session.RequestRenameEditCountAsync(line: 0, character: 24, newName: "Alpha");
        if (memberRenameEditCount != 3)
        {
            failures.Add($"LanguageServerRecordCollectionInferenceAndRename: expected 3 record member rename edits, got {memberRenameEditCount}");
        }
    }

    private static void VerifyCodeReviewRegressionShapes(List<string> failures)
    {
        string Emit(string name, string source)
        {
            TranspilationResult result = PscpTranspiler.Transpile(NormalizeSource(source), new TranspilationOptions("Pscp.Generated", name));
            if (result.Diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
            {
                failures.Add($"{name}: unexpected diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
            }

            return GetUserCodePortion(result.CSharpCode);
        }

        // Immutable bounds stay inline; a bound that can change inside the loop is captured once.
        string loops = Emit(
            "RangeBoundInliningProgram",
            """
            int n =
            mut int m = 3
            List<int> v = [1]
            for i in 0..<n do += i
            for i in 0..<m do m -= 1
            for i in 0..<v.Count do v += i
            """);
        if (!loops.Contains("for (int i = 0; i < n; i++)", StringComparison.Ordinal)
            || loops.Contains("i < m;", StringComparison.Ordinal)
            || loops.Contains("i < v.Count;", StringComparison.Ordinal))
        {
            failures.Add($"RangeBoundInlining: expected invariant bounds inline and mutable bounds hoisted\nGenerated:\n{loops}");
        }

        string longRange = Emit(
            "LongRangeCounterProgram",
            """
            long n =
            for i in 0..<n do += i
            """);
        if (!longRange.Contains("for (long i = 0; i < n; i++)", StringComparison.Ordinal))
        {
            failures.Add($"LongRangeCounter: expected a long loop counter for a long bound\nGenerated:\n{longRange}");
        }

        string arrayLiteral = Emit(
            "ArrayLiteralProgram",
            """
            int[] xs = [3, 1, 2]
            += xs
            """);
        if (!arrayLiteral.Contains("int[] xs = new int[] { 3, 1, 2 };", StringComparison.Ordinal)
            || arrayLiteral.Contains("ToArray()", StringComparison.Ordinal))
        {
            failures.Add($"ArrayLiteral: expected a direct array initializer\nGenerated:\n{arrayLiteral}");
        }

        // `--large-stack` is opt-in; by default Main calls Run() on the main thread.
        string largeStack = GetUserCodePortion(
            PscpTranspiler.Transpile(NormalizeSource("+= 1"), new TranspilationOptions("Pscp.Generated", "LargeStackProgram", LargeStack: true)).CSharpCode);
        if (!largeStack.Contains("System.Threading.Thread __pscpThread = new(Run, 268435456);", StringComparison.Ordinal)
            || !largeStack.Contains("__pscpThread.Join();", StringComparison.Ordinal))
        {
            failures.Add($"LargeStack: expected Run on a large-stack thread\nGenerated:\n{largeStack}");
        }

        string classCollision = Emit(
            "main",
            """
            void main() {
                += 1
            }
            main()
            """);
        if (!classCollision.Contains("public static class mainProgram", StringComparison.Ordinal))
        {
            failures.Add($"ClassNameCollision: expected the generated class to be renamed away from `main`\nGenerated:\n{classCollision}");
        }

        string keywordClass = Emit("int", "+= 1");
        if (!keywordClass.Contains("public static class @int", StringComparison.Ordinal))
        {
            failures.Add($"KeywordClassName: expected a verbatim class name\nGenerated:\n{keywordClass}");
        }

        ExpectDiagnostic(failures, "ReservedMainFunction", "void Main() {\n    += 1\n}", "`Main()` is reserved");
        ExpectDiagnostic(failures, "ZeroTupleProjection", "let p = (1, 2)\n+= p.0", "Tuple projection index must be a positive integer");

        const string invalidSource = "+= undefinedThing";
        IReadOnlyList<Diagnostic> checkDiagnostics = PscpTranspiler.Check(NormalizeSource(invalidSource));
        IReadOnlyList<Diagnostic> transpileDiagnostics = PscpTranspiler.Transpile(NormalizeSource(invalidSource)).Diagnostics;
        if (!checkDiagnostics.SequenceEqual(transpileDiagnostics))
        {
            failures.Add($"CheckMatchesTranspile: Check() and Transpile() disagree\nCheck:\n{FormatDiagnostics(checkDiagnostics)}\nTranspile:\n{FormatDiagnostics(transpileDiagnostics)}");
        }
    }

    private static void VerifyBugReviewRegressions(List<string> failures)
    {
        // 1. PruneUsingDirectives keeps System.IO when only __PscpRender (StringWriter/TextWriter) is emitted.
        TranspilationResult renderOnly = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                let pair = (1, 2)
                let text = $"p={pair}"
                Console.WriteLine(text)
                """),
            new TranspilationOptions("Pscp.Generated", "RenderOnlyUsingProgram"));
        if (!renderOnly.Success || !renderOnly.CSharpCode.Contains("using System.IO;", StringComparison.Ordinal))
        {
            failures.Add($"BugReview_RenderOnlyUsing: expected `using System.IO;` to be retained when `__PscpRender` is emitted\nGenerated:\n{renderOnly.CSharpCode}");
        }

        // 2. PruneUsingDirectives keeps user-specified `using` directives and LINQ `.Any(`.
        TranspilationResult linqAny = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                using System.Diagnostics

                int[] xs = [1, 2, 3]
                let ok = xs.Any(x => x == 2)
                += ok
                """),
            new TranspilationOptions("Pscp.Generated", "LinqAnyUsingProgram"));
        if (!linqAny.Success
            || !linqAny.CSharpCode.Contains("using System.Linq;", StringComparison.Ordinal)
            || !linqAny.CSharpCode.Contains("using System.Diagnostics;", StringComparison.Ordinal))
        {
            failures.Add($"BugReview_LinqAnyUsing: expected `using System.Linq;` and user `using System.Diagnostics;` to be retained\nGenerated:\n{linqAny.CSharpCode}");
        }

        // 3. Recursion inside a lambda argument (`map(v => dfs(v))`) requires `rec` (PSCP2201) and does not emit PSCP2208 when `rec` is present.
        ExpectDiagnostic(
            failures,
            "BugReview_MissingRecInsideLambda",
            """
            List<int>[] g = [[1], []]
            int dfs(int u) {
                1 + g[u].map(v => dfs(v)).sum()
            }
            += dfs(0)
            """,
            "`dfs` calls itself, so it must be declared `rec`");

        TranspilationResult validRecInLambda = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                List<int>[] g = [[1], []]
                rec int dfs(int u) {
                    1 + g[u].map(v => dfs(v)).sum()
                }
                += dfs(0)
                """));
        if (Reported(validRecInLambda.Diagnostics).Count > 0)
        {
            failures.Add($"BugReview_ValidRecInLambda: expected no diagnostics for `rec` function calling itself inside `map` lambda\nActual:\n{FormatDiagnostics(validRecInLambda.Diagnostics)}");
        }

        // 4. Transitive ReadBeforeInitialization (PSCP2107): `outer()` calls `inner()` which reads uninitialized top-level `late`.
        TranspilationResult transitiveRead = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                int inner() { late + 1 }
                int outer() { inner() }
                += outer()
                let late = 10
                += outer()
                """));
        if (!transitiveRead.Diagnostics.Any(d => d.EffectiveCode == DiagnosticCodes.ReadBeforeInitialization && d.Message.Contains("`late`", StringComparison.Ordinal)))
        {
            failures.Add($"BugReview_TransitiveReadBeforeInitialization: expected PSCP2107 warning for transitive read of `late`\nActual:\n{FormatDiagnostics(transitiveRead.Diagnostics)}");
        }

        // 5. `--explain` header escapes `*/` inside string literals and strips comments after `"\\"`.
        const string explainInput = """
            // header comment
            let slash = "\\" // trailing comment after escaped backslash
            let pattern = "a*/b" /* block comment */
            += slash + pattern
            """;
        string normalizedExplain = NormalizeSource(explainInput);
        TranspilationResult explainResult = PscpTranspiler.Transpile(
            normalizedExplain,
            new TranspilationOptions("Pscp.Generated", "ExplainSafetyProgram", Explain: true, ExplainSource: normalizedExplain));
        string headerEndMarker = "*/\n// (This file was generated by the PSCP transpiler.)";
        int firstCommentClose = explainResult.CSharpCode.IndexOf("*/", StringComparison.Ordinal);
        int expectedCommentClose = explainResult.CSharpCode.IndexOf(headerEndMarker, StringComparison.Ordinal);
        if (!explainResult.Success
            || firstCommentClose != expectedCommentClose
            || explainResult.CSharpCode.Contains("trailing comment after escaped backslash", StringComparison.Ordinal)
            || explainResult.CSharpCode.Contains("block comment", StringComparison.Ordinal))
        {
            failures.Add($"BugReview_ExplainSafety: expected `--explain` header to sanitize `*/` and strip comments after `\"\\\\\"`\nGenerated:\n{explainResult.CSharpCode}");
        }

        // 6. Hoisting value blocks containing `"return"` in string literals avoids `__PscpThunk.run` inside structs.
        TranspilationResult hoistedReturnLiteral = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                record struct Checker(string[] Words) {
                    public int CountReturns() => count(Words, w => w == "return")
                }
                += new Checker(["return", "ok"]).CountReturns()
                """));
        string hoistedUserCode = GetUserCodePortion(hoistedReturnLiteral.CSharpCode);
        if (!hoistedReturnLiteral.Success || hoistedUserCode.Contains("__PscpThunk.run", StringComparison.Ordinal))
        {
            failures.Add($"BugReview_HoistedReturnLiteral: expected `count` with `\"return\"` literal to hoist without `__PscpThunk.run`\nGenerated:\n{hoistedUserCode}");
        }

        // 7. Operator hover for `..` describes end-inclusive (`<=`), not end-exclusive (`<`).
        string? dotDotHover = Pscp.LanguageServer.PscpOperatorHovers.ForOperator(TokenKind.DotDot);
        if (dotDotHover is null
            || !dotDotHover.Contains("end included", StringComparison.Ordinal)
            || !dotDotHover.Contains("i <= b", StringComparison.Ordinal))
        {
            failures.Add($"BugReview_DotDotHover: expected `..` hover to state end included (`i <= b`), got:\n{dotDotHover}");
        }

        // 8. Generic functions and generic methods on user types resolve without false UndefinedName / unknown member errors.
        TranspilationResult genericMembers = PscpTranspiler.Transpile(
            NormalizeSource(
                """
                class Box {
                    T echo<T>(T v) => v
                }
                T topId<T>(T v) => v
                Box b = new()
                += b.echo<int>(42) + topId<int>(8)
                """));
        if (!genericMembers.Success)
        {
            failures.Add($"BugReview_GenericMethods: expected generic function and method calls to succeed\nActual:\n{FormatDiagnostics(genericMembers.Diagnostics)}");
        }
    }

    private static async Task VerifyCliLargeStdinEarlyExitAsync(string workspaceRoot, string generatedRoot, List<string> failures)
    {
        string cliDll = Path.Combine(workspaceRoot, "src", "Pscp.Cli", "bin", "Debug", "net10.0", "pscp.dll");
        if (!File.Exists(cliDll))
        {
            ProcessResult cliBuild = await RunDotnetAsync(
                $"build \"{Path.Combine(workspaceRoot, "src", "Pscp.Cli", "Pscp.Cli.csproj")}\" -nologo -v q",
                workspaceRoot,
                string.Empty);
            if (cliBuild.ExitCode != 0)
            {
                failures.Add($"CliLargeStdinEarlyExit: failed to build Pscp.Cli\n{cliBuild.StdOut}\n{cliBuild.StdErr}");
                return;
            }
        }

        string testDir = Path.Combine(generatedRoot, "CliEarlyExitTest");
        if (Directory.Exists(testDir))
        {
            Directory.Delete(testDir, recursive: true);
        }

        Directory.CreateDirectory(testDir);
        string sourcePath = Path.Combine(testDir, "main.pscp");
        string inputPath = Path.Combine(testDir, "large.in");
        await File.WriteAllTextAsync(sourcePath, "int n =\n+= n\n", Encoding.UTF8);

        // 512 KB of trailing input that the program never reads before exiting.
        StringBuilder largeInput = new("42\n", 512 * 1024 + 16);
        for (int i = 0; i < 64 * 1024; i++)
        {
            largeInput.Append("1234567\n");
        }

        await File.WriteAllTextAsync(inputPath, largeInput.ToString(), Encoding.UTF8);

        ProcessResult run = await RunDotnetAsync(
            $"\"{cliDll}\" run \"{sourcePath}\" --stdin-file \"{inputPath}\"",
            testDir,
            string.Empty);

        if (run.ExitCode != 0 || NormalizeOutput(run.StdOut).Trim() != "42")
        {
            failures.Add($"CliLargeStdinEarlyExit: expected exit code 0 and output '42', got exit {run.ExitCode}\nSTDOUT:\n{run.StdOut}\nSTDERR:\n{run.StdErr}");
        }
    }

    // #21: `pscp transpile --print` keeps standard output for the generated C#; warnings go to standard error.
    private static async Task VerifyCliTranspilePrintKeepsStdoutCleanAsync(string workspaceRoot, string generatedRoot, List<string> failures)
    {
        string cliDll = Path.Combine(workspaceRoot, "src", "Pscp.Cli", "bin", "Debug", "net10.0", "pscp.dll");
        string testDir = Path.Combine(generatedRoot, "CliTranspilePrintTest");
        if (Directory.Exists(testDir))
        {
            Directory.Delete(testDir, recursive: true);
        }

        Directory.CreateDirectory(testDir);
        string sourcePath = Path.Combine(testDir, "main.pscp");
        await File.WriteAllTextAsync(sourcePath, "let x = 100\nx = 200\n+= x\n", Encoding.UTF8);

        ProcessResult transpile = await RunDotnetAsync(
            $"\"{cliDll}\" transpile \"{sourcePath}\" --print",
            testDir,
            string.Empty);

        if (transpile.ExitCode != 0
            || !transpile.StdOut.TrimStart().StartsWith("using System;", StringComparison.Ordinal)
            || transpile.StdOut.Contains("PSCP2108", StringComparison.Ordinal)
            || !transpile.StdErr.Contains("warning PSCP2108", StringComparison.Ordinal))
        {
            failures.Add($"CliTranspilePrint: expected C# alone on stdout and the warning on stderr, got exit {transpile.ExitCode}\nSTDOUT:\n{transpile.StdOut}\nSTDERR:\n{transpile.StdErr}");
        }
    }

    private static async Task VerifyLanguageServerDestructuringAndV07InferenceAsync(List<string> failures)
    {
        const string source = """
            int twice(int x) => x * 2
            T identity<T>(T v) { v }

            int n, m =
            let grid = stdin.readGrid<int>(n, m)
            let pair = stdin.readTuple<int, long>()
            let hasMore = stdin.hasNext()
            let second = pair.2
            let bigPow = pow(3L, 39)
            let letters = ['a'..'z']

            (int, long)[] edges = [(1, 2L)]
            mut long total = 0
            edges -> (u, w) {
                total += u + w
            }
            for (a, b) in edges {
                total += a + b
            }
            for item in edges {
                total += item.1 + item.2
            }
            class Holder<T> {
                mut T val
                Holder(T v) { val = v }
                T get() => val
            }
            += twice(1) + identity<int>(2) + second + bigPow + total + grid[0][0] + letters.Length + (hasMore ? 1 : 0)
            """;

        await using LspProbeSession session = await LspProbeSession.StartAsync(FindWorkspaceRoot(), NormalizeSource(source));
        IReadOnlyList<string> diagnostics = await session.ReadDiagnosticsAsync();
        if (diagnostics.Count != 0)
        {
            failures.Add($"LanguageServerDestructuringAndV07Inference: expected no diagnostics, got: {string.Join(" | ", diagnostics)}");
        }

        IReadOnlyList<string> hints = await session.RequestInlayHintLabelsAsync();
        foreach (string expectedHint in new[] { ": int[][]", ": (int, long)", ": bool", ": long", ": char[]" })
        {
            if (!hints.Contains(expectedHint, StringComparer.Ordinal))
            {
                failures.Add($"LanguageServerDestructuringAndV07Inference: missing expected inlay hint `{expectedHint}` (actual: {string.Join(", ", hints)})");
            }
        }

        // Outline must include expression-bodied `twice`, generic `identity`, generic `Holder`, and its method `get`.
        using JsonDocument outline = await session.RequestAsync("textDocument/documentSymbol", string.Empty);
        HashSet<string> outlineNames = new(StringComparer.Ordinal);
        foreach (JsonElement symbol in outline.RootElement.GetProperty("result").EnumerateArray())
        {
            outlineNames.Add(symbol.GetProperty("name").GetString() ?? string.Empty);
            if (symbol.TryGetProperty("children", out JsonElement children) && children.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement child in children.EnumerateArray())
                {
                    outlineNames.Add(child.GetProperty("name").GetString() ?? string.Empty);
                }
            }
        }

        foreach (string expectedSymbol in new[] { "twice", "identity", "Holder", "get" })
        {
            if (!outlineNames.Contains(expectedSymbol))
            {
                failures.Add($"LanguageServerDestructuringAndV07Inference: expected function `{expectedSymbol}` in document symbols (found: {string.Join(", ", outlineNames)})");
            }
        }

        // Rename on destructured `-> (u, w)` variable `u` (line 13, character 10) must update both declaration and usage (2 edits).
        int arrowDestructureEdits = await session.RequestRenameEditCountAsync(line: 13, character: 10, newName: "nodeU");
        if (arrowDestructureEdits != 2)
        {
            failures.Add($"LanguageServerDestructuringAndV07Inference: expected 2 rename edits for `u` in `edges -> (u, w)`, got {arrowDestructureEdits}");
        }

        // Rename on destructured `for (a, b) in edges` variable `a` (line 16, character 5) must update both declaration and usage (2 edits).
        int forDestructureEdits = await session.RequestRenameEditCountAsync(line: 16, character: 5, newName: "nodeA");
        if (forDestructureEdits != 2)
        {
            failures.Add($"LanguageServerDestructuringAndV07Inference: expected 2 rename edits for `a` in `for (a, b) in edges`, got {forDestructureEdits}");
        }

        // Rename on `for item in edges { ... }` variable `item` (line 19, character 4) must update declaration and 2 usages in block body (3 edits).
        int forBlockEdits = await session.RequestRenameEditCountAsync(line: 19, character: 4, newName: "edgeItem");
        if (forBlockEdits != 3)
        {
            failures.Add($"LanguageServerDestructuringAndV07Inference: expected 3 rename edits for `item` in `for item in edges {{ ... }}`, got {forBlockEdits}");
        }
    }

    // The language server keeps its own documentation for intrinsics; every intrinsic the transpiler knows must
    // have an entry there so completion and hover never miss one.
    // Guide §8.2: a collection helper has no free-function form, so the language server offers it only as a
    // member or a pipe target. Every other intrinsic call name is an expression-position candidate, and a
    // deprecated name (spec appendix C) is offered nowhere.
    private static void VerifyIntrinsicCatalogsAgree(List<string> failures)
    {
        string[] deprecated = ["groupCount"];
        string[] missing = PscpIntrinsicCatalog.IntrinsicCallNames
            .Where(name => !deprecated.Contains(name, StringComparer.Ordinal))
            .Where(name => !Pscp.LanguageServer.PscpIntrinsics.IntrinsicFunctions.ContainsKey(name)
                && !Pscp.LanguageServer.PscpIntrinsics.CollectionMembers.ContainsKey(name))
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (missing.Length > 0)
        {
            failures.Add($"IntrinsicCatalogsAgree: language server has no entry for {string.Join(", ", missing)}");
        }

        string[] offeredDeprecated = deprecated
            .Where(name => Pscp.LanguageServer.PscpIntrinsics.IntrinsicFunctions.ContainsKey(name)
                || Pscp.LanguageServer.PscpIntrinsics.CollectionMembers.ContainsKey(name))
            .ToArray();
        if (offeredDeprecated.Length > 0)
        {
            failures.Add($"IntrinsicCatalogsAgree: language server still offers the deprecated {string.Join(", ", offeredDeprecated)}");
        }

        string[] freeFormHelpers = PscpIntrinsicCatalog.CollectionHelperNames
            .Where(name => !PscpIntrinsicCatalog.IntrinsicCallNames.Contains(name))
            .Where(Pscp.LanguageServer.PscpIntrinsics.IntrinsicFunctions.ContainsKey)
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (freeFormHelpers.Length > 0)
        {
            failures.Add($"IntrinsicCatalogsAgree: collection helper offered as a free function: {string.Join(", ", freeFormHelpers)}");
        }
    }

    // Code that 0.7.0 accepted and then turned into C# that did not compile, or into a silently wrong program:
    // each case must now be reported in PSCP, with the given code.
    private static void VerifyCodeReviewDiagnostics(List<string> failures)
    {
        (string Name, string Source, string Code, DiagnosticSeverity Severity)[] cases =
        [
            ("DiscardedValueInFunction", """
                bool same(int a, int b) {
                    if a == b then
                        false
                    true
                }
                += same(1, 1)
                """, "PSCP2207", DiagnosticSeverity.Warning),
            ("DiscardedComparison", """
                int n = 3
                n == 3
                """, "PSCP2207", DiagnosticSeverity.Warning),
            ("IfExpressionWithoutCommonType", """
                int idx = 2
                += if idx >= 0 then idx else "NO"
                """, "PSCP2600", DiagnosticSeverity.Error),
            ("ConditionReadAsPattern", """
                object o = 5
                if o is int v and v > 0 then += v
                """, "PSCP1107", DiagnosticSeverity.Error),
            ("IsInsidePattern", """
                string? a = null
                string? b = "x"
                if a is null or b is null then += "one null"
                """, "PSCP1107", DiagnosticSeverity.Error),
            ("IndentedLineAfterInput", """
                int solve(int a, int b) { a + b }
                long ans =
                    solve(1, 2)
                += ans
                """, "PSCP1106", DiagnosticSeverity.Warning),
            ("UntypedGlobalReadByFunction", """
                let data = Enumerable.Range(0, 5).Select(x => x * 2).ToList()
                int get(int i) { data[i] }
                += get(2)
                """, "PSCP2600", DiagnosticSeverity.Error),
            ("RedeclarationInOneScope", """
                let x = 1
                let x = 2
                += x
                """, "PSCP2110", DiagnosticSeverity.Error),
            ("PatternVariableRedeclared", """
                object o = 5
                if o is int v then += v
                let v = 3
                += v
                """, "PSCP2110", DiagnosticSeverity.Error),
            ("PscpKeywordAsName", """
                let default = 3
                += default
                """, "PSCP2101", DiagnosticSeverity.Error),
            ("UntypedPipedLambda", """
                let f = Environment.TickCount
                += f |> (v => v)
                """, "PSCP2203", DiagnosticSeverity.Error),
        ];

        foreach ((string name, string source, string code, DiagnosticSeverity severity) in cases)
        {
            TranspilationResult result = PscpTranspiler.Transpile(NormalizeSource(source));
            if (!result.Diagnostics.Any(diagnostic => diagnostic.EffectiveCode == code && diagnostic.Severity == severity))
            {
                failures.Add($"CodeReview_{name}: expected {severity} {code}\nActual:\n{FormatDiagnostics(result.Diagnostics)}");
            }
        }

        // A tail value, and a value in a function that returns nothing, are not discarded values.
        TranspilationResult tail = PscpTranspiler.Transpile(NormalizeSource(
            """
            int sign(int v) {
                if v > 0 then 1 else if v < 0 then -1 else 0
            }
            += sign(-3)
            """));
        if (tail.Diagnostics.Any(diagnostic => diagnostic.EffectiveCode == "PSCP2207"))
        {
            failures.Add($"CodeReview_TailValueIsNotDiscarded: unexpected PSCP2207\n{FormatDiagnostics(tail.Diagnostics)}");
        }

        // C# keywords that PSCP does not reserve are names; the generated C# escapes them.
        TranspilationResult keywords = PscpTranspiler.Transpile(NormalizeSource(
            """
            let event = 2
            int fixed(int lock) { lock + 1 }
            += fixed(event)
            """));
        if (!keywords.Success || !keywords.CSharpCode.Contains("@event", StringComparison.Ordinal) || !keywords.CSharpCode.Contains("int @fixed(int @lock)", StringComparison.Ordinal))
        {
            failures.Add($"CodeReview_KeywordNamesEscaped: expected @event / @fixed / @lock\n{FormatDiagnostics(keywords.Diagnostics)}\n{keywords.CSharpCode}");
        }
    }

    // Spec §12.7: `a >=> b` / `a <=< b` are conditional assignment statements; `>=` and `<=` only compare.
    private static void VerifyConditionalAssignment(List<string> failures)
    {
        TranspilationResult lowered = PscpTranspiler.Transpile(NormalizeSource(
            """
            mut int low = 9
            low >=> 3
            mut int high = 0
            high <=< low + 1
            += (low, high)
            """));
        if (!lowered.Success
            || !lowered.CSharpCode.Contains("if (3 < low) low = 3;", StringComparison.Ordinal)
            || !Regex.IsMatch(lowered.CSharpCode, @"int (__pscp_candidate\d+) = \(low \+ 1\); if \(\1 > high\) high = \1;"))
        {
            failures.Add($"ConditionalAssignment_Lowering: expected a compare-then-assign statement\n{FormatDiagnostics(lowered.Diagnostics)}\n{lowered.CSharpCode}");
        }

        (string Name, string Source, string Code, DiagnosticSeverity Severity, string Message)[] cases =
        [
            ("TailHasNoValue", """
                int f(int a) {
                    mut int b = a
                    b >=> 0
                }
                += f(1)
                """, "PSCP2202", DiagnosticSeverity.Error, "conditional assignment"),
            ("InsideExpression", """
                mut int a = 1
                let b = (a >=> 0)
                += a
                """, "PSCP2600", DiagnosticSeverity.Error, "has no value"),
            ("NoDefaultOrder", """
                record struct P(int x)
                mut P p = P(1)
                p >=> P(0)
                += p.x
                """, "PSCP2502", DiagnosticSeverity.Error, "`>=>` cannot compare"),
            ("ImmutableTarget", """
                let a = 1
                a >=> 0
                += a
                """, "PSCP2108", DiagnosticSeverity.Warning, "immutable"),
            ("ComparisonStatementIsDiscarded", """
                mut int a = 1
                a >= 0
                += a
                """, "PSCP2207", DiagnosticSeverity.Warning, "discards"),
            ("ChminDeprecated", """
                mut int a = 1
                chmin(ref a, 0)
                += a
                """, "PSCP2900", DiagnosticSeverity.Warning, "`target >=> value`"),
            ("ChmaxDeprecated", """
                mut int a = 1
                if chmax(ref a, 5) then += a
                """, "PSCP2900", DiagnosticSeverity.Warning, "`target <=< value`"),
        ];

        foreach ((string name, string source, string code, DiagnosticSeverity severity, string message) in cases)
        {
            TranspilationResult result = PscpTranspiler.Transpile(NormalizeSource(source));
            if (!result.Diagnostics.Any(diagnostic => diagnostic.EffectiveCode == code && diagnostic.Severity == severity && diagnostic.Message.Contains(message, StringComparison.Ordinal)))
            {
                failures.Add($"ConditionalAssignment_{name}: expected {severity} {code} mentioning '{message}'\nActual:\n{FormatDiagnostics(result.Diagnostics)}");
            }
        }

        // A one-line `if` statement whose branches are conditional assignments, and a method expression body.
        TranspilationResult shapes = PscpTranspiler.Transpile(NormalizeSource(
            """
            class Best {
                public mut int v = 10
                public void Offer(int x) => v >=> x
            }
            mut int lo = 5
            mut int hi = 5
            for i in 0..<6 {
                if i % 2 == 0 then lo >=> i else hi <=< i
            }
            let b = Best()
            b.Offer(3)
            += (lo, hi, b.v)
            """));
        if (!shapes.Success)
        {
            failures.Add($"ConditionalAssignment_Shapes: expected no errors\n{FormatDiagnostics(shapes.Diagnostics)}\n{shapes.CSharpCode}");
        }

        // Language server: the operator explains itself, the target is a write, and `chmin` offers the rewrite.
        string text = "mut int best = 9\nbest >=> 3\n_ = chmin(ref best, 2 + 1)\nchmax(ref best, best > 1 ? 4 : 0)\n+= best\n";
        Pscp.LanguageServer.PscpAnalysisResult analysis = new Pscp.LanguageServer.PscpAnalyzer().Analyze(
            new Pscp.LanguageServer.DocumentSnapshot(new Uri("file:///conditional.pscp"), 1, text, new Pscp.LanguageServer.LineIndex(text)));
        int operatorIndex = analysis.Tokens.ToList().FindIndex(token => token.Kind == TokenKind.GreaterEqualGreater);
        if (operatorIndex < 0
            || !analysis.HoverByTokenIndex.TryGetValue(operatorIndex, out Pscp.LanguageServer.PscpHoverEntry? hover)
            || !hover.Markdown.Contains("Conditional assignment", StringComparison.Ordinal))
        {
            failures.Add("ConditionalAssignment_Hover: expected the conditional assignment hover on `>=>`.");
        }

        int targetStart = text.IndexOf("best >=>", StringComparison.Ordinal);
        if (!analysis.References.Any(reference => reference.IsWrite && reference.Span.Start == targetStart))
        {
            failures.Add("ConditionalAssignment_WriteReference: expected `best` in `best >=> 3` to be a write reference.");
        }

        string FixFor(string callee)
        {
            int start = text.IndexOf(callee, StringComparison.Ordinal);
            Pscp.LanguageServer.PscpQuickFix? fix = Pscp.LanguageServer.PscpCodeActions.Compute(analysis, new TextSpan(start, callee.Length))
                .FirstOrDefault(candidate => candidate.Diagnostic.Code == DiagnosticCodes.Deprecated);
            return fix is null ? "<none>" : string.Join(" | ", fix.Edits.Select(edit => $"{text.Substring(edit.Span.Start, edit.Span.Length)} => {edit.NewText}"));
        }

        if (FixFor("chmin") != "_ = chmin(ref best, 2 + 1) => best >=> 2 + 1")
        {
            failures.Add($"ConditionalAssignment_ChminQuickFix: got {FixFor("chmin")}");
        }

        if (FixFor("chmax") != "chmax(ref best, best > 1 ? 4 : 0) => best <=< best > 1 ? 4 : 0")
        {
            failures.Add($"ConditionalAssignment_ChmaxQuickFix: got {FixFor("chmax")}");
        }

        if (Pscp.LanguageServer.PscpIntrinsics.IsOffered("chmin") || Pscp.LanguageServer.PscpIntrinsics.IsOffered("chmax"))
        {
            failures.Add("ConditionalAssignment_Completion: deprecated `chmin` / `chmax` are still offered.");
        }
    }

    private static void ExpectDiagnostic(List<string> failures, string name, string source, string expectedMessage)
    {

        TranspilationResult result = PscpTranspiler.Transpile(NormalizeSource(source));
        if (!result.Diagnostics.Any(diagnostic => diagnostic.Message.Contains(expectedMessage, StringComparison.Ordinal)))
        {
            failures.Add($"{name}: expected diagnostic '{expectedMessage}' not found\nActual:\n{FormatDiagnostics(result.Diagnostics)}\nGenerated:\n{result.CSharpCode}");
        }
    }
    private static string FindWorkspaceRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Pscp.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate the workspace root.");
    }

    private static string NormalizeSource(string source)
        => source.Replace("\r\n", "\n").Trim() + "\n";

    private static string NormalizeSampleOutput(string text)
    {
        List<string> lines = text.Replace("\r\n", "\n").Split('\n').Select(line => line.TrimEnd()).ToList();
        while (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        return string.Join("\n", lines);
    }

    // The v0.7 conformance programs: each `name.pscp` with `name.in` must print `name.out`.
    private static IEnumerable<TestCase> LoadConformanceCases(string workspaceRoot)
    {
        string directory = Path.Combine(workspaceRoot, "tests", "TestCodes", "v0.7");
        if (!Directory.Exists(directory))
        {
            yield break;
        }

        foreach (string sourcePath in Directory.EnumerateFiles(directory, "*.pscp").OrderBy(path => path, StringComparer.Ordinal))
        {
            string stem = Path.Combine(directory, Path.GetFileNameWithoutExtension(sourcePath));
            if (!File.Exists(stem + ".out"))
            {
                continue;
            }

            yield return new TestCase(
                "V07_" + Path.GetFileNameWithoutExtension(sourcePath),
                File.ReadAllText(sourcePath),
                File.Exists(stem + ".in") ? File.ReadAllText(stem + ".in") : string.Empty,
                File.ReadAllText(stem + ".out"))
            {
                CompareAsSample = true,
                // Programs written for 0.7.0 keep `chmin` / `chmax`, deprecated in 0.7.1 (spec appendix C).
                ExpectedWarnings = Regex.IsMatch(File.ReadAllText(sourcePath), @"\bch(min|max)\s*\(") ? ["deprecated"] : [],
            };

        }
    }

    private static string NormalizeOutput(string text)
        => text.Replace("\r\n", "\n");

    private static string Escape(string text)
        => text.Replace("\n", "\\n");

    private static string FormatDiagnostics(IReadOnlyList<Diagnostic> diagnostics)
        => string.Join("\n", diagnostics.Select(diagnostic => $"{diagnostic.EffectiveCode} {diagnostic.Message} at {diagnostic.Span.Start}"));

    // Errors and warnings, as `pscp check` reports them; editor-only information (PSCP5xxx) is left out.
    private static IReadOnlyList<Diagnostic> Reported(IReadOnlyList<Diagnostic> diagnostics)
        => diagnostics.Where(diagnostic => diagnostic.Severity != DiagnosticSeverity.Info).ToArray();

    private static string GetUserCodePortion(string generatedCode)
    {
        string[] runtimeMarkers =
        [
            "public static class __PscpArray",
            "public static class __PscpCollection",
            "public static class __PscpThunk",
            "public static class __PscpSeq",
            "public sealed class __PscpStdin",
            "public sealed class __PscpStdout",
            "public static class __PscpRender",
            "public static class __PscpOrder",
            "public sealed class __PscpOrderCore",
        ];

        int index = runtimeMarkers
            .Select(marker => generatedCode.IndexOf(marker, StringComparison.Ordinal))
            .Where(position => position >= 0)
            .DefaultIfEmpty(-1)
            .Min();

        return index >= 0 ? generatedCode[..index] : generatedCode;
    }

    private static string GetRuntimeCodePortion(string generatedCode)
    {
        string userCode = GetUserCodePortion(generatedCode);
        return userCode.Length < generatedCode.Length ? generatedCode[userCode.Length..] : string.Empty;
    }

    // Every program under tests/TestCodes must transpile without errors and compile as C#. They are built
    // together as one library, each in its own namespace, so a single `dotnet build` covers all of them.
    private static async Task VerifySampleProgramsBuildAsync(string workspaceRoot, string generatedRoot, List<string> failures)
    {
        string samplesDirectory = Path.Combine(workspaceRoot, "tests", "TestCodes");
        // The v0.7 conformance programs are compiled too, so every sample is checked against C# 10.
        string[] samples = Directory.GetFiles(samplesDirectory, "*.pscp", SearchOption.AllDirectories).OrderBy(path => path, StringComparer.Ordinal).ToArray();
        if (samples.Length == 0)
        {
            failures.Add($"SamplePrograms: no .pscp files found in {samplesDirectory}");
            return;
        }

        string projectDirectory = Path.Combine(generatedRoot, "SamplePrograms");
        if (Directory.Exists(projectDirectory))
        {
            Directory.Delete(projectDirectory, recursive: true);
        }

        Directory.CreateDirectory(projectDirectory);
        bool anyTranspiled = false;
        foreach (string sample in samples)
        {
            string sampleName = Path.GetRelativePath(samplesDirectory, sample);
            string safeName = "S" + string.Concat(Path.ChangeExtension(sampleName, null).Where(char.IsLetterOrDigit));
            string source = await File.ReadAllTextAsync(sample, Encoding.UTF8);
            TranspilationResult result = PscpTranspiler.Transpile(
                NormalizeSource(source),
                new TranspilationOptions("Pscp.Samples." + safeName, safeName + "Program"));

            if (!result.Success)
            {
                failures.Add($"SamplePrograms/{sampleName}: transpiler diagnostics\n{FormatDiagnostics(result.Diagnostics)}");
                continue;
            }

            await File.WriteAllTextAsync(Path.Combine(projectDirectory, safeName + ".cs"), result.CSharpCode, Encoding.UTF8);
            anyTranspiled = true;
        }

        if (!anyTranspiled)
        {
            return;
        }

        await File.WriteAllTextAsync(
            Path.Combine(projectDirectory, "SamplePrograms.csproj"),
            // LangVersion 10 keeps the generated code usable by `pscp build --older` (net6.0 / C# 10) projects.
            CreateProjectFile()
                .Replace("<OutputType>Exe</OutputType>", "<OutputType>Library</OutputType>", StringComparison.Ordinal)
                .Replace("<Nullable>enable</Nullable>", "<Nullable>enable</Nullable>\n    <LangVersion>10.0</LangVersion>", StringComparison.Ordinal),
            Encoding.UTF8);

        ProcessResult build = await RunDotnetAsync(
            "build \"" + Path.Combine(projectDirectory, "SamplePrograms.csproj") + "\" -nologo -v q -clp:NoSummary",
            projectDirectory,
            string.Empty);

        if (build.ExitCode != 0)
        {
            string errors = string.Join(
                "\n",
                (build.StdOut + "\n" + build.StdErr)
                    .Split('\n')
                    .Where(line => line.Contains(" error ", StringComparison.Ordinal))
                    .Distinct(StringComparer.Ordinal));
            failures.Add($"SamplePrograms: generated C# failed to compile\n{errors}\n{build.StdErr}");
        }
    }

    private static string CreateProjectFile()
        => """
           <Project Sdk="Microsoft.NET.Sdk">
             <PropertyGroup>
               <OutputType>Exe</OutputType>
               <TargetFramework>net10.0</TargetFramework>
               <ImplicitUsings>disable</ImplicitUsings>
               <Nullable>enable</Nullable>
             </PropertyGroup>
           </Project>
           """;

    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromMinutes(3);

    private static async Task<ProcessResult> RunDotnetAsync(string arguments, string workingDirectory, string stdIn)
    {
        ProcessStartInfo startInfo = new("dotnet", arguments)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // Generated programs read and write UTF-8 whatever the console code page is.
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        string dotnetHome = Path.Combine(FindWorkspaceRoot(), ".dotnet");
        startInfo.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        startInfo.Environment["DOTNET_CLI_HOME"] = dotnetHome;
        startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";

        using Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start dotnet process.");

        // Drain the output pipes before writing input so a chatty child cannot deadlock on a full pipe.
        Task<string> stdOutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stdErrTask = process.StandardError.ReadToEndAsync();

        if (!string.IsNullOrEmpty(stdIn))
        {
            await process.StandardInput.WriteAsync(stdIn);
        }

        process.StandardInput.Close();

        using CancellationTokenSource timeout = new(ProcessTimeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            return new ProcessResult(-1, await stdOutTask, $"Timed out after {ProcessTimeout.TotalSeconds:0}s: dotnet {arguments}\n{await stdErrTask}");
        }

        return new ProcessResult(process.ExitCode, await stdOutTask, await stdErrTask);
    }

    private sealed record ProcessResult(int ExitCode, string StdOut, string StdErr);

    private sealed class LspProbeSession : IAsyncDisposable
    {
        private static bool _serverBuilt;
        private readonly Process _process;
        private readonly Stream _inputStream;
        private readonly Stream _outputStream;
        private readonly string _uri;
        private int _nextRequestId = 2;

        private LspProbeSession(Process process, Stream inputStream, Stream outputStream, string uri)
        {
            _process = process;
            _inputStream = inputStream;
            _outputStream = outputStream;
            _uri = uri;
        }

        public static async Task<LspProbeSession> StartAsync(string workspaceRoot, string source)
        {
            string uri = new Uri(Path.Combine(workspaceRoot, ".generated-tests", "lsp-probe.pscp")).AbsoluteUri;
            string rootUri = new Uri(workspaceRoot + Path.DirectorySeparatorChar).AbsoluteUri;
            string escapedSource = JsonEncodedText.Encode(source).ToString();
            string serverDll = Path.Combine(AppContext.BaseDirectory, "Pscp.LanguageServer.dll");
            if (!File.Exists(serverDll))
            {
                serverDll = Path.Combine(workspaceRoot, "src", "Pscp.LanguageServer", "bin", "Debug", "net10.0", "Pscp.LanguageServer.dll");
            }

            if (!File.Exists(serverDll) && !_serverBuilt)
            {
                string serverProject = Path.Combine(workspaceRoot, "src", "Pscp.LanguageServer", "Pscp.LanguageServer.csproj");
                ProcessResult build = await RunDotnetAsync($"build \"{serverProject}\" -nologo -v q", workspaceRoot, string.Empty);
                if (build.ExitCode != 0)
                {
                    throw new InvalidOperationException($"Failed to build PSCP language server.\n{build.StdOut}\n{build.StdErr}");
                }

                _serverBuilt = true;
            }

            ProcessStartInfo startInfo = new("dotnet", $"\"{serverDll}\"")
            {
                WorkingDirectory = workspaceRoot,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            string dotnetHome = Path.Combine(workspaceRoot, ".dotnet");
            startInfo.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
            startInfo.Environment["DOTNET_CLI_HOME"] = dotnetHome;
            startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";

            Process process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Failed to start PSCP language server process.");

            _ = Task.Run(async () =>
            {
                string stderr = await process.StandardError.ReadToEndAsync();
                if (!string.IsNullOrWhiteSpace(stderr))
                {
                    Console.Error.WriteLine(stderr);
                }
            });

            LspProbeSession session = new(process, process.StandardInput.BaseStream, process.StandardOutput.BaseStream, uri);
            await session.SendAsync($"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{{\"processId\":1234,\"clientInfo\":{{\"name\":\"pscp-tests\",\"version\":\"0.7.0\"}},\"rootUri\":\"{rootUri}\",\"capabilities\":{{}}}}}}");
            _ = await session.ReadResponseAsync(1);
            await session.SendAsync("""{"jsonrpc":"2.0","method":"initialized","params":{}}""");
            await session.SendAsync($"{{\"jsonrpc\":\"2.0\",\"method\":\"textDocument/didOpen\",\"params\":{{\"textDocument\":{{\"uri\":\"{uri}\",\"languageId\":\"pscp\",\"version\":1,\"text\":\"{escapedSource}\"}}}}}}");
            return session;
        }

        public async Task<IReadOnlyList<string>> ReadDiagnosticsAsync()
        {
            // The server also sends `pscp/status` around each analysis (guide §13.3); skip to the diagnostics.
            while (true)
            {
                JsonDocument message = await ReadMessageAsync();
                if (message.RootElement.TryGetProperty("method", out JsonElement method)
                    && method.GetString() != "textDocument/publishDiagnostics")
                {
                    message.Dispose();
                    continue;
                }

                JsonElement diagnostics = message.RootElement.GetProperty("params").GetProperty("diagnostics");
                List<string> results = [];
                foreach (JsonElement diagnostic in diagnostics.EnumerateArray())
                {
                    results.Add(diagnostic.GetProperty("message").GetString() ?? string.Empty);
                }

                message.Dispose();
                return results;
            }
        }

        // A raw request, for the features whose results the other helpers do not shape.
        public async Task<JsonDocument> RequestAsync(string method, string paramsJson)
        {
            int id = _nextRequestId++;
            await SendAsync("{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"method\":\"" + method
                + "\",\"params\":{\"textDocument\":{\"uri\":\"" + _uri + "\"}" + paramsJson + "}}");
            return await ReadResponseAsync(id);
        }

        public async Task<IReadOnlyList<string>> RequestCompletionLabelsAsync(int line, int character)
        {
            int id = _nextRequestId++;
            string request = "{\"jsonrpc\":\"2.0\",\"id\":" + id
                + ",\"method\":\"textDocument/completion\",\"params\":{\"textDocument\":{\"uri\":\"" + _uri
                + "\"},\"position\":{\"line\":" + line + ",\"character\":" + character + "}}}";
            await SendAsync(request);
            JsonDocument response = await ReadResponseAsync(id);
            List<string> labels = [];
            foreach (JsonElement item in response.RootElement.GetProperty("result").GetProperty("items").EnumerateArray())
            {
                labels.Add(item.GetProperty("label").GetString() ?? string.Empty);
            }

            response.Dispose();
            return labels;
        }

        public async Task<int> RequestRenameEditCountAsync(int line, int character, string newName)
        {
            int id = _nextRequestId++;
            string request = "{\"jsonrpc\":\"2.0\",\"id\":" + id
                + ",\"method\":\"textDocument/rename\",\"params\":{\"textDocument\":{\"uri\":\"" + _uri
                + "\"},\"position\":{\"line\":" + line + ",\"character\":" + character
                + "},\"newName\":\"" + JsonEncodedText.Encode(newName) + "\"}}";
            await SendAsync(request);
            JsonDocument response = await ReadResponseAsync(id);
            int count = 0;
            if (response.RootElement.TryGetProperty("result", out JsonElement result)
                && result.ValueKind == JsonValueKind.Object
                && result.TryGetProperty("changes", out JsonElement changes)
                && changes.TryGetProperty(_uri, out JsonElement edits))
            {
                count = edits.GetArrayLength();
            }

            response.Dispose();
            return count;
        }

        public async Task<IReadOnlyList<string>> RequestInlayHintLabelsAsync()
        {
            int id = _nextRequestId++;
            string request = "{\"jsonrpc\":\"2.0\",\"id\":" + id
                + ",\"method\":\"textDocument/inlayHint\",\"params\":{\"textDocument\":{\"uri\":\"" + _uri
                + "\"},\"range\":{\"start\":{\"line\":0,\"character\":0},\"end\":{\"line\":200,\"character\":0}}}}";
            await SendAsync(request);
            JsonDocument response = await ReadResponseAsync(id);
            List<string> labels = [];
            if (response.RootElement.TryGetProperty("result", out JsonElement result)
                && result.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in result.EnumerateArray())
                {
                    JsonElement label = item.GetProperty("label");
                    labels.Add(label.ValueKind == JsonValueKind.String ? label.GetString() ?? string.Empty : label.ToString());
                }
            }

            response.Dispose();
            return labels;
        }

        public async Task SendDidChangeAsync(string source, int version)
        {
            string escapedSource = JsonEncodedText.Encode(source).ToString();
            await SendAsync($"{{\"jsonrpc\":\"2.0\",\"method\":\"textDocument/didChange\",\"params\":{{\"textDocument\":{{\"uri\":\"{_uri}\",\"version\":{version}}},\"contentChanges\":[{{\"text\":\"{escapedSource}\"}}]}}}}");
        }

        // For a server that no longer answers; `DisposeAsync` still has to follow.
        public void Kill() => _process.Kill();

        public async ValueTask DisposeAsync()
        {
            try
            {
                int shutdownId = _nextRequestId++;
                await SendAsync($"{{\"jsonrpc\":\"2.0\",\"id\":{shutdownId},\"method\":\"shutdown\",\"params\":{{}}}}");
                JsonDocument response = await ReadResponseAsync(shutdownId);
                response.Dispose();
                await SendAsync("""{"jsonrpc":"2.0","method":"exit","params":{}}""");
            }
            catch
            {
                // Ignore probe shutdown failures so test cleanup does not hide useful assertions.
            }

            if (!_process.HasExited)
            {
                await _process.WaitForExitAsync();
            }

            _process.Dispose();
        }

        public async Task SendAsync(string json)
        {
            byte[] body = Encoding.UTF8.GetBytes(json);
            byte[] header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
            await _inputStream.WriteAsync(header);
            await _inputStream.WriteAsync(body);
            await _inputStream.FlushAsync();
        }

        // A notification (`pscp/status`, `publishDiagnostics`) can arrive before the response, so skip to it.
        public async Task<JsonDocument> ReadResponseAsync(int id)
        {
            while (true)
            {
                JsonDocument message = await ReadMessageAsync();
                if (message.RootElement.TryGetProperty("id", out JsonElement responseId)
                    && responseId.ValueKind == JsonValueKind.Number
                    && responseId.GetInt32() == id)
                {
                    return message;
                }

                message.Dispose();
            }
        }

        private async Task<JsonDocument> ReadMessageAsync()
        {
            List<byte> headerBytes = [];
            byte[] one = new byte[1];
            while (true)
            {
                int read = await _outputStream.ReadAsync(one.AsMemory(0, 1));
                if (read == 0)
                {
                    throw new EndOfStreamException("Unexpected end of LSP header stream.");
                }

                headerBytes.Add(one[0]);
                int count = headerBytes.Count;
                if (count >= 4
                    && headerBytes[count - 4] == '\r'
                    && headerBytes[count - 3] == '\n'
                    && headerBytes[count - 2] == '\r'
                    && headerBytes[count - 1] == '\n')
                {
                    break;
                }
            }

            string headerText = Encoding.ASCII.GetString(headerBytes.ToArray());
            int contentLength = 0;
            foreach (string line in headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                {
                    contentLength = int.Parse(line["Content-Length:".Length..].Trim());
                    break;
                }
            }

            if (contentLength <= 0)
            {
                throw new InvalidOperationException("Missing LSP content length.");
            }

            byte[] buffer = new byte[contentLength];
            int offset = 0;
            while (offset < buffer.Length)
            {
                int read = await _outputStream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset));
                if (read == 0)
                {
                    throw new EndOfStreamException("Unexpected end of LSP body stream.");
                }

                offset += read;
            }

            return JsonDocument.Parse(buffer);
        }
    }
}


