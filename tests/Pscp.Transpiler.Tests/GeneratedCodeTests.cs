using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Pscp.Transpiler;

// Cases for the runtime helpers and lowerings that have a fast path. The runner executes them in Debug and in Release:
// most fast paths exist in Release only, and both must behave as the spec says.
internal static class GeneratedCodeTests
{
    private const int BufferSize = 1 << 16;

    public static IReadOnlyList<TestCase> Cases { get; } = [.. Constants(), .. NestedBuilders(), .. Input(), .. Output(), .. Sorting(), .. Numeric(), .. TypesFromDotNetCalls()];

    private static IEnumerable<TestCase> Constants()
    {
        yield return new(
            "ConstantsReadByFunctions",
            """
            let MOD = 998244353L
            let NEG = -7
            let TEXT = "a\"b\\"
            let QUOTE = '\''
            let EPS = 1e-9
            let ON = true
            let PRICE = 5.50m
            let SMALLEST = -9223372036854775807L - 1
            let DERIVED = NEG * 2
            long LIMIT = 5
            long mulmod(long x) { x * MOD % MOD + LIMIT }
            int neg(int x) { x - NEG }
            string text() { TEXT + QUOTE }
            double eps() { EPS * 2 }
            string on() { if ON then return "on"; "off" }
            decimal price() { PRICE * 2 }
            long smallest() { SMALLEST }
            int derived() { DERIVED % 4 }
            int pattern(int x) => x switch { NEG => 1, _ => 0 }
            += mulmod 3
            += neg 5
            += text()
            += eps()
            += on()
            += price()
            += smallest()
            += derived()
            += (pattern(-7), pattern(7))
            """,
            "",
            "5\n12\na\"b\\'\n0.000000002\non\n11.00\n-9223372036854775808\n-2\n1 0\n");

        yield return new(
            "ConstantsKeepRunTimeArithmetic",
            """
            let ZERO = 0
            let LONGZERO = 3L - 3L
            let DZERO = 0.0
            let BIG = 2147483647
            let BIGLONG = 9223372036854775807L
            int div(int x) { x / ZERO }
            long rem(long x) { x % LONGZERO }
            double fdiv(double x) { x / DZERO }
            int over() { BIG * 3 }
            int next() { BIG + 1 }
            int negated() { -(-BIG - 1) }
            long overLong() { BIGLONG + BIG }
            int nested() { (BIG + 1) / 2 + BIG * 2 }
            try { += div 3 } catch (DivideByZeroException ex) { += "int" }
            try { += rem 3 } catch (DivideByZeroException ex) { += "long" }
            += fdiv 1
            += over()
            += next()
            += negated()
            += overLong()
            += nested()
            """,
            "",
            "int\nlong\nInfinity\n2147483645\n-2147483648\n-2147483648\n-9223372034707292162\n-1073741826\n");

        yield return new(
            "NegatedMinimumConstantsWrap",
            """
            let LOW = -2147483647 - 1
            let WRAPPED = 1 << 31
            let LOWLONG = -9223372036854775807L - 1
            let MASKED = 6 & 1
            let OVERFLOWED = 65536 * 65536
            let HIGH = 2147483647
            int low() { -LOW }
            long lowLong() { -LOWLONG }
            int div(int x) { if x > 0 then x / MASKED else x / OVERFLOWED }
            += (-LOW, low(), -WRAPPED, -LOWLONG, lowLong())
            += -(-HIGH - 1)
            += (-HIGH, -(-HIGH), LOW - 1)
            [1, 0] -> x { try { += div(x) } catch (DivideByZeroException) { += "zero" } }
            let local = -2147483647 - 1
            += -local
            """,
            "",
            "-2147483648 -2147483648 -2147483648 -9223372036854775808 -9223372036854775808\n-2147483648\n-2147483647 2147483647 2147483647\nzero\nzero\n-2147483648\n");

        yield return new(
            "ConstantsAndOtherBindingsOfTheSameName",
            """
            let k = 10
            mut int changed = 4
            let checked = 9
            let n = 3
            int parameter(int k) { k - 1 }
            int local() { let k = 7; k % 4 }
            int loop() { sum (0..<3 -> k do k) + k }
            int lambda() { [1, 2].map(k => k * 2)[1] + k }
            int bump() { changed = changed + 1; changed }
            int keyword() { checked + 1 }
            int inner() {
                rec int go(int n) { if n == 0 then return k; go(n - 1) }
                go(n)
            }
            struct Holder {
                public mut int k
                public int get() { k }
            }
            += parameter 5
            += local()
            += loop()
            += lambda()
            += (bump(), bump(), changed)
            += { mut Holder h = new(); h.k = 2; h.get() }
            += keyword()
            += inner()
            """,
            "",
            "4\n3\n13\n14\n5 6 6\n2\n10\n10\n");

        yield return new(
            "ValuesFromInputStayVariables",
            """
            int n =
            let m = n * 2
            let xs = [1, 2, 3]
            let now = xs.Length
            int f() { n + m + now + xs[2] }
            += f()
            """,
            "4\n",
            "18\n");
    }

    private static IEnumerable<TestCase> NestedBuilders()
    {
        yield return new(
            "NestedBuildersInPlace",
            """
            int n =
            int[n] a =
            += [0..<n -> i do [0..<i -> j do i * 10 + j]]
            let cube = [0..<2 -> i do [0..<2 -> j do [0..<2 -> k do i * 4 + j * 2 + k]]]
            += cube[1][0][1]
            += [0..<n -> i do [1..i]]
            += [0..<n -> i do ['a'..'c']]
            += [0..<3 -> i do [0..<0 -> q do q + i]].Length
            += [0..<n -> i do if i > 0 then [0..<i -> z do z] else [9]]
            List<int[]> rows = [0..<n -> i do [0..<2 -> q do q + i]]
            += rows
            let deep = [0..<3 -> i do [0..<2 -> u do (i, [0..<u -> x do x + i])]]
            += (deep[2][1].1, deep[2][1].2[0], deep[2][0].2.Length)
            """,
            "3\n5 2 8\n",
            "\n10\n20 21\n5\n\n1\n1 2\nabc\nabc\nabc\n3\n9\n0\n0 1\n0 1\n1 2\n2 3\n2 2 0\n");

        yield return new(
            "NestedAggregatesInPlace",
            """
            int n =
            int[n] a =
            += max (0..<n -> i do sum (0..<n -> j do a[i] * a[j]))
            += min (0..<n -> i do max (a -> x do x ^ i))
            += max (0..<n -> i do min (a -> x do x ^ i))
            += sum (0..<n -> i do count (a, x => x > a[i]))
            += a.count(x => a.any(y => y == x + 1))
            += a.all(x => a.any(y => y >= x))
            += a.any(x => a.all(y => y >= x))
            += a.findIndex(x => sum (a -> y do y * x) > 20)
            += a.findLastIndex(x => a.all(y => y >= x))
            += a.minBy(x => sum (a -> y do abs(x - y)))
            += a.maxBy(x => sum (a -> y do abs(x - y)))
            += sum { for i in 0..<n do max (0..<n -> k do a[k] - i) }
            += min { for i in 0..<n where i > 0 do max (0..<n -> k do a[k] - i) }
            += sum (0..<3 -> i do sum (0..<2 -> j do i * 0.5))
            """,
            "4\n5 2 8 3\n",
            "144\n8\n2\n6\n1\ntrue\ntrue\n0\n1\n5\n8\n26\n5\n3\n");

        yield return new(
            "NestedBuildersRunEffectsInOrder",
            """
            mut int calls = 0
            int next() { calls += 1; calls }
            += [0..<2 -> _ do [0..<3 -> _ do next()]]
            += sum (0..<2 -> i do max (0..<2 -> j do next()))
            += (next(), sum (0..<2 -> _ do next()), next())
            bool probe(int x) { calls += 1; x == 1 }
            calls = 0
            += [0..<5 -> i do i].any(x => [x].any(y => probe y))
            += calls
            += false && [0..<5 -> i do i].any(x => probe x)
            += calls
            """,
            "",
            "1 2 3\n4 5 6\n18\n11 25 14\ntrue\n2\nfalse\n2\n");

        yield return new(
            "NestedBuildersKeepNamesApart",
            """
            int[] a = [3, 1, 2]
            void fill(ref int s, int[] b) {
                let r = [0..<2 -> i do [0..<2 -> j do b[i] + j]]
                s += r[1][1] + sum (0..<2 -> i do sum (0..<2 -> j do r[i][j]))
            }
            mut int acc = 0
            fill(ref acc, a)
            += acc
            let later = [0..<2 -> q do [0..<2 -> w do q + w]]
            let w = 5
            let q = 6
            += w + q + later[1][1]
            if a.Length > 2 {
                let i = 3
                let u = [0..<2 -> i do [0..<2 -> v do i + v]]
                += u
                += i
            }
            let result = [0..<2 -> i do [0..<2 -> j do sum (0..<2 -> i do i + j)]]
            += result
            for t in 0..<2 {
                let result = [0..<2 -> i do max (0..<2 -> j do i + j + t)]
                += result
            }
            """,
            "",
            "12\n13\n0 1\n1 2\n3\n1 3\n1 3\n1 2\n2 3\n");

        yield return new(
            "NestedBuildersPassExceptionsOn",
            """
            int fail(int x) { if x == 2 then throw new InvalidOperationException("stop"); x }
            mut int seen = 0
            try {
                let xs = [0..<4 -> i do [0..<2 -> j do { seen += 1; fail(i) }]]
                += xs
            } catch (InvalidOperationException ex) { += ex.Message }
            += seen
            """,
            "",
            "stop\n5\n");
    }

    private static IEnumerable<TestCase> Input()
    {
        yield return new(
            "IntegerTokenEdges",
            """
            int a =
            int b =
            int c =
            int d =
            long e =
            long f =
            long g =
            long z =
            += (a, b)
            += (c, d)
            += (e, f, g)
            += z
            """,
            "  +7 \t\v\f -0\r\n2147483647 -2147483648\n\n\n9223372036854775807 -9223372036854775808 000000000000000000000000012\n-1",
            "7 0\n2147483647 -2147483648\n9223372036854775807 -9223372036854775808 12\n-1\n");

        // Tokens of every length and separators of one to three bytes around each refill of the reader's buffer.
        foreach (int shift in new[] { 0, 1, 7, 19 })
        {
            Random random = new(shift);
            StringBuilder text = new();
            List<long> numbers = [];
            text.Append(' ', shift);
            while (text.Length < 3 * BufferSize)
            {
                long number = random.NextInt64(long.MinValue, long.MaxValue) >> random.Next(0, 63);
                numbers.Add(number);
                text.Append(number.ToString(CultureInfo.InvariantCulture)).Append(random.Next(4) switch { 0 => "\r\n", 1 => "\n", 2 => " \t ", _ => " " });
            }

            ulong hash = 0;
            foreach (long number in numbers) hash = unchecked((hash * 31) + (ulong)number);
            yield return new(
                $"IntegersAcrossBuffers{shift}",
                """
                int n =
                mut long hash = 0
                0..<n -> _ {
                    long x =
                    hash = hash * 31 + x
                }
                += hash
                += stdin.hasNext()
                """,
                numbers.Count.ToString(CultureInfo.InvariantCulture) + "\n" + text,
                unchecked((long)hash).ToString(CultureInfo.InvariantCulture) + "\nfalse\n");
        }

        // A token that starts in one buffer and ends in the next, at every split point.
        for (int split = 0; split <= 6; split += 2)
        {
            string head = new string('a', BufferSize - 1 - split);
            yield return new(
                $"TokensSplitByBuffer{split}",
                """
                string head =
                long x =
                double d =
                string s =
                += (head.Length, x, d)
                += s
                """,
                $"{head} -12345 2.5 가나다😀",
                $"{head.Length} -12345 2.5\n가나다😀\n");
            yield return new(
                $"DoubleSplitByBuffer{split}",
                """
                string head =
                double d =
                char c =
                char e =
                string rest = stdin.readLine()
                += (head.Length, d, c)
                += e
                += rest
                """,
                $"{head} -3.75 한글 끝\n",
                $"{head.Length} -3.75 한\n글\n끝\n");
        }

        yield return new(
            "TokenLongerThanBuffer",
            """
            string s =
            string t =
            string line = stdin.readLine()
            string last = stdin.readLine()
            += (s.Length, t, line.Length)
            += last
            """,
            new string('x', 3 * BufferSize + 5) + "\nab\n" + new string('나', BufferSize) + "\nend",
            $"{3 * BufferSize + 5} ab {BufferSize}\nend\n");

        yield return new(
            "DoubleTokenEdges",
            """
            int n =
            double[n] xs =
            xs -> x { += x }
            += 1 / xs[3] < 0
            """,
            "17\n1.5 -2 +.5 -0.0 3. 1e3 -1E-7 0.1 123456789012345678 9007199254740993 0.30000000000000004 4.9e-324 1.7976931348623157e308 00000000000000000000001.25 0.1234567890123456789 -000.0010 9007199254740991.5",
            "1.5\n-2\n0.5\n0\n3\n1000\n-0.0000001\n0.1\n123456789012345680\n9007199254740992\n0.30000000000000004\n0." + new string('0', 323) + "5\n17976931348623157" + new string('0', 292) + "\n1.25\n0.12345678901234568\n-0.001\n9007199254740992\ntrue\n");

        // The parser's exact path must agree with the library on numbers of every shape.
        {
            Random random = new(5);
            StringBuilder text = new();
            const int count = 4000;
            ulong hash = 0;
            for (int i = 0; i < count; i++)
            {
                string token = (random.Next(3) == 0 ? "-" : "") + random.NextInt64(0, 1L << random.Next(1, 60)).ToString(CultureInfo.InvariantCulture);
                int fraction = random.Next(0, 12);
                if (fraction > 0)
                {
                    token += ".";
                    for (int j = 0; j < fraction; j++) token += (char)('0' + random.Next(10));
                }

                if (random.Next(8) == 0) token += "e" + random.Next(-30, 30).ToString(CultureInfo.InvariantCulture);
                text.Append(token).Append(' ');
                hash = unchecked((hash * 31) + (ulong)BitConverter.DoubleToInt64Bits(double.Parse(token, CultureInfo.InvariantCulture)));
            }

            yield return new(
                "DoublesMatchLibraryBits",
                """
                int n =
                mut long hash = 0
                0..<n -> _ {
                    double x =
                    hash = hash * 31 + BitConverter.DoubleToInt64Bits(x)
                }
                += hash
                """,
                $"{count} {text}",
                unchecked((long)hash).ToString(CultureInfo.InvariantCulture) + "\n");
        }

        yield return new(
            "InputErrorsInDebug",
            """
            void attempt(Func<object> read) {
                try { += $"read {read()}" } catch (Exception ex) { += ex.GetType().Name }
            }
            0..<7 -> _ { attempt(() => (object)stdin.readInt()); stdin.readRestOfLine() }
            0..<3 -> _ { attempt(() => (object)stdin.readLong()); stdin.readRestOfLine() }
            0..<4 -> _ { attempt(() => (object)stdin.readDouble()); stdin.readRestOfLine() }
            attempt(() => (object)stdin.readInt())
            attempt(() => (object)stdin.readDouble())
            attempt(() => (object)stdin.readChar())
            attempt(() => (object)stdin.readString())
            """,
            "12x\nabc\n-\n+ 5\n2147483648\n-2147483649\n1.5\n9223372036854775808\n-9223372036854775809\n99999999999999999999999\n1,5\n1.2.3\n-\n.\n  \n",
            "FormatException\nFormatException\nFormatException\nFormatException\nOverflowException\nOverflowException\nFormatException\nOverflowException\nOverflowException\nOverflowException\nFormatException\nFormatException\nFormatException\nFormatException\nEndOfStreamException\nEndOfStreamException\nEndOfStreamException\nEndOfStreamException\n")
        {
            DebugOnly = true,
        };

        yield return new(
            "TokensThenLines",
            """
            int n =
            let rest = stdin.readRestOfLine()
            let first = stdin.readLine()
            char c =
            let tail = stdin.readRestOfLine()
            int k =
            let line = stdin.readLine()
            let empty = stdin.readLine()
            double d =
            let next = stdin.readLine()
            string s =
            let end = stdin.readLine()
            += $"[{n}][{rest}][{first}][{c}][{tail}][{k}]"
            += $"[{line}][{empty}][{d}][{next}][{s}][{end}]"
            += stdin.hasNextLine()
            """,
            "5  x y \r\n  first line\r\nqrs t\r\n-3\r\nafter\r\n\r\n2.5\t\r\n다음 줄\r\nword   \r\n끝",
            "[5][  x y ][  first line][q][rs t][-3]\n[after][][2.5][다음 줄][word][끝]\nfalse\n");

        yield return new(
            "ByteOrderMarkAndHasNext",
            """
            mut long total = 0
            mut int count = 0
            while stdin.hasNext() {
                long x =
                total += x
                count += 1
            }
            += (count, total)
            """,
            "\uFEFF1 2\r\n3\n\n  \t",
            "3 6\n");

        yield return new(
            "CharacterGridWithAndWithoutSpaces",
            """
            int h, w =
            char[h][w] a =
            char[h][w] b =
            char[][] lines = stdin.readCharGrid(1)
            += a
            += b
            += lines
            """,
            "2 3\n#.가\n나.#\n# . x\r\ny z w\r\na b",
            "#.가\n나.#\n#.x\nyzw\na b\n");
    }

    private static IEnumerable<TestCase> Output()
    {
        yield return new(
            "IntegerOutputEdges",
            """
            += [0, -1, 9, 10, -10, 99, 100, 2147483647, -2147483648]
            += [0L, 999999999, 1000000000, 4294967295, 4294967296, 9999999999, -4294967296, 9223372036854775807, -9223372036854775807L - 1]
            += (-9223372036854775807L - 1, -2147483647 - 1)
            = -9223372036854775807L - 1
            = ' '
            = 0
            = 7
            """,
            "",
            "0 -1 9 10 -10 99 100 2147483647 -2147483648\n0 999999999 1000000000 4294967295 4294967296 9999999999 -4294967296 9223372036854775807 -9223372036854775808\n-9223372036854775808 -2147483648\n-9223372036854775808 07");

        yield return new(
            "DoubleOutputEdges",
            """
            double[] xs = [0.0, -0.0, 0.1 + 0.2, 1e15, 1e16, 1e17, 1e21, 0.0001, 0.00001, 1.5e-7, 123456789.125, 5e-324, double.NaN, double.PositiveInfinity, double.NegativeInfinity, -1.0 / 3, 100]
            xs -> x { += x }
            += xs[..<3]
            += (xs[7], xs[8], -xs[6])
            += $"{xs[8]} {xs[1]} {xs[12]}"
            """,
            "",
            "0\n0\n0.30000000000000004\n1000000000000000\n10000000000000000\n100000000000000000\n1000000000000000000000\n0.0001\n0.00001\n0.00000015\n123456789.125\n0." + new string('0', 323) + "5\nNaN\nInfinity\n-Infinity\n-0.3333333333333333\n100\n0 0 0.30000000000000004\n0.0001 0.00001 -1000000000000000000000\n0.00001 0 NaN\n");

        yield return new(
            "DoubleOutputRoundTrips",
            """
            let random = new Random(7)
            mut int bad = 0
            0..<20000 -> i {
                let bits = random.NextInt64()
                let x = if i % 2 == 0 then BitConverter.Int64BitsToDouble(bits) else random.Next(-1000000, 1000000) / 1000.0
                let text = $"{x}"
                if text.Contains('E') then bad += 1
                if !double.IsNaN(x) && double.Parse(text, System.Globalization.CultureInfo.InvariantCulture) != x then bad += 1
            }
            += bad
            """,
            "",
            "0\n");

        yield return new(
            "SurrogatePairsAcrossWrites",
            """
            string s = "😀"
            = s[0]
            = s[1]
            Console.Write(s[0])
            Console.Write(s[1])
            Console.Write("a" + s[0])
            Console.Write(s[1] + "b")
            += ""
            += ['x', s[0], s[1], 'y']
            += "가😀나"
            = '가'
            += 'é'
            """,
            "",
            "😀😀a😀b\nx😀y\n가😀나\n가é\n");

        yield return new(
            "UnpairedSurrogatesAreReplaced",
            """
            string s = "😀"
            = s[0]
            = 12
            = s[0]
            = 1.5
            = s[0]
            = s[0]
            = s[1]
            += s[1]
            = s[0]
            += "x"
            += s[0]
            = s[0]
            """,
            "",
            "\uFFFD12\uFFFD1.5\uFFFD😀\uFFFD\n\uFFFDx\n\uFFFD\n\uFFFD");

        // Texts that do not fit the output buffer, and multi-byte characters at every alignment of its end.
        yield return new(
            "TextsLongerThanTheOutputBuffer",
            """
            0..<4 -> shift {
                = new string('a', shift)
                += new string('가', 70000)
                let builder = new System.Text.StringBuilder()
                0..<40000 -> _ { builder.Append("😀") }
                += builder.ToString()
                0..<30000 -> i { = '나'; = i % 10 }
                += ""
            }
            """,
            "",
            string.Concat(Enumerable.Range(0, 4).Select(shift =>
                new string('a', shift) + new string('가', 70000) + "\n"
                + string.Concat(Enumerable.Repeat("😀", 40000)) + "\n"
                + string.Concat(Enumerable.Range(0, 30000).Select(i => "나" + (i % 10))) + "\n")));

        yield return new(
            "NumbersAcrossOutputBuffers",
            """
            0..<40000 -> i { = long(i) * 1000003 - 20000000000L; = ' '; = i * 0.25; += "" }
            """,
            "",
            string.Concat(Enumerable.Range(0, 40000).Select(i =>
                (i * 1000003L - 20000000000L).ToString(CultureInfo.InvariantCulture) + " " + (i * 0.25).ToString(CultureInfo.InvariantCulture) + "\n")));

        yield return new(
            "CollectionOutputShapes",
            """
            int[] none = []
            int[][] rows = [[1, 2], [], [3]]
            List<(int, string)> pairs = [(1, "a"), (2, "b")]
            char[][] grid = [['a', 'b'], ['c']]
            string?[] words = ["x", null, "y"]
            double[][] reals = [[0.5, 1e-7], [1e20]]
            bool[] flags = [true, false]
            List<List<long>> lists = [[1, 2], [3]]
            += none
            += rows
            += pairs
            += grid
            += words
            += reals
            += flags
            += lists
            += [(1, 'c', 2.50), (2, 'd', 3.0)]
            += [2.50m, 3m]
            += { let q = new Queue<int>(); q.Enqueue(4); q.Enqueue(5); q }
            += ((1, 2), (3, 4))
            object[] covariant = ["s", "t"]
            += covariant
            """,
            "",
            "\n1 2\n\n3\n1 a\n2 b\nab\nc\nx  y\n0.5 0.0000001\n100000000000000000000\ntrue false\n1 2\n3\n1 c 2.5\n2 d 3\n2.50 3\n4 5\n1 2 3 4\ns t\n");

        yield return new(
            "ConsoleSharesTheOutputBuffer",
            """
            += 1
            Console.WriteLine("two")
            Console.Write(3)
            Console.Write(' ')
            Console.Write(4L)
            Console.WriteLine()
            Console.Write("{0}-{1}", 5, "six")
            Console.WriteLine(true)
            Console.Out.Flush()
            char[] letters = ['x', 'y', 'z']
            Console.WriteLine(letters)
            Console.Write(letters, 1, 2)
            Console.WriteLine(2.5m)
            stdout.flush()
            += "end"
            """,
            "",
            "1\ntwo\n3 4\n5-sixTrue\nxyz\nyz2.5\nend\n");
    }

    private static IEnumerable<TestCase> Sorting()
    {
        yield return new(
            "SortByIsStable",
            """
            [0, 1, 2, 15, 16, 17, 31, 32, 33, 64, 100, 1000, 1025] -> n {
                [1, 2, 5, 1000000] -> kinds {
                    let random = new Random(n * 31 + kinds)
                    (int, int)[] items = [0..<n -> i do (random.Next(-kinds, kinds), i)]
                    bool good((int, int)[] sorted, bool descending) {
                        if sorted.Length != n then return false
                        1..<n -> i {
                            let a = sorted[i - 1]
                            let b = sorted[i]
                            if a.1 == b.1 && a.2 >= b.2 then return false
                            if a.1 != b.1 && (a.1 > b.1) != descending then return false
                        }
                        true
                    }
                    let ok = good(items.sortBy(x => x.1), false)
                        && good(items.sortBy(x => long(x.1) * 10000000000L), false)
                        && good(items.sortBy(x => x.1 * 0.5), false)
                        && good(items.sortBy(x => (x.1, 'a')), false)
                        && good(items.sortBy(x => decimal(x.1)), false)
                        && good(items.sortBy(x => -x.1), true)
                        && good(items.sortWith((x, y) => x.1 <=> y.1), false)
                        && good(items.sortWith((x, y) => y.1 <=> x.1), true)
                        && good(items.sort(), false)
                    if !ok { += (n, kinds) }
                }
            }
            += "done"
            """,
            "",
            "done\n");

        yield return new(
            "SortMatchesAPlainSort",
            """
            [0, 1, 2, 16, 17, 33, 257, 1000] -> n {
                let random = new Random(n)
                int[] a = [0..<n -> _ do random.Next(-50, 50)]
                long[] b = [a -> x do long(x) * 3000000000L]
                double[] c = [a -> x do x / 4.0]
                string[] d = [a -> x do $"{x}"]
                let e = [a -> x do (x % 5, x)]
                bool same(int[] s) {
                    let t = a.copy()
                    Array.Sort(t)
                    0..<n -> i { if s[i] != t[i] then return false }
                    true
                }
                let ok = same(a.sort()) && same([b.sort() -> x do int(x / 3000000000L)]) && same([c.sort() -> x do int(x * 4)])
                    && same(a.sortWith(int.desc).reverse()) && same(a.sortWith(int.asc)) && same([a.sortBy(x => -x) -> x do x].reverse())
                    && same([e.sort().sortBy(x => x.2) -> x do x.2])
                if !ok { += n }
                let s = d.sort()
                1..<n -> i { if string.CompareOrdinal(s[i - 1], s[i]) > 0 { += (n, i) } }
                let r = d.sortWith(string.desc)
                1..<n -> i { if string.CompareOrdinal(r[i - 1], r[i]) < 0 { += (n, i) } }
            }
            += "done"
            """,
            "",
            "done\n");

        yield return new(
            "SortKeyLimits",
            """
            int[] xs = [2147483647, -2147483648, 0, -1, 1, 2147483647, -2147483648]
            += xs.sort()
            += xs.sortBy(x => x)
            += xs.sortWith(int.desc)
            += [0..<7 -> i do i].sortBy(i => xs[i])
            long[] ys = [9223372036854775807L, 0L, -9223372036854775807L]
            += [0..<3 -> i do i].sortBy(i => ys[i])
            += [0..<4 -> i do i].sortBy(i => "bBaA"[i])
            += ["b", "B", "a", "A", "", "aa"].sort()
            += [0..<4 -> i do i].sortBy(i => i % 2 == 0)
            += xs
            """,
            "",
            "-2147483648 -2147483648 -1 0 1 2147483647 2147483647\n-2147483648 -2147483648 -1 0 1 2147483647 2147483647\n2147483647 2147483647 1 0 -1 -2147483648 -2147483648\n1 6 3 2 4 0 5\n2 1 0\n3 1 2 0\n A B a aa b\n1 3 0 2\n2147483647 -2147483648 0 -1 1 2147483647 -2147483648\n");

        yield return new(
            "SortDoublesWithNaNAndNegativeZero",
            """
            double[] xs = [1.5, double.NaN, -0.0, 0.0, double.NegativeInfinity, -0.0, double.PositiveInfinity, double.NaN, 0.0, -3]
            string signs(double[] v) { string.Join(" ", v.map(x => if x == 0 then (if double.IsNegative(x) then "-z" else "+z") else $"{x}")) }
            += signs(xs.sort())
            += signs(xs.sortWith(double.desc))
            += signs(xs.sortWith(double.asc))
            += [0..<10 -> i do i].sortBy(i => xs[i])
            += signs([1.0, 0.0, -1.0].sortWith(double.desc))
            += [[(0.0, 1), (-0.0, 0), (0.0, 0)].sort() -> t do double.IsNegative(t.1)]
            """,
            "",
            "NaN NaN -Infinity -3 -z +z -z +z 1.5 Infinity\nInfinity 1.5 -z +z -z +z -3 -Infinity NaN NaN\nNaN NaN -Infinity -3 -z +z -z +z 1.5 Infinity\n1 7 4 9 2 3 5 8 0 6\n1 +z -1\ntrue false false\n");

        yield return new(
            "SortOwnTypesAndLists",
            """
            record struct Job(int Time, int Id) {
                operator<=>(other) => Time <=> other.Time
            }
            enum Color { Red, Green, Blue }
            List<Job> jobs = [0..<40 -> i do new Job(i * 7 % 5, i)]
            let sorted = jobs.sort()
            += [sorted -> j do j.Id][..<10]
            += [jobs.sortBy(j => j) -> j do j.Id][..<10]
            += [jobs.sortWith(Job.desc) -> j do j.Id][..<10]
            += [Color.Blue, Color.Red, Color.Green].sort()
            += [3, 1, 2].filter(x => x > 1).sort()
            HashSet<int> set = [5, 3, 4]
            += set.sort()
            += [(2, "b", 'x'), (1, "b", 'y'), (2, "B", 'z'), (1, "a", 'w')].sort()
            """,
            "",
            "0 5 10 15 20 25 30 35 3 8\n0 5 10 15 20 25 30 35 3 8\n2 7 12 17 22 27 32 37 4 9\nRed Green Blue\n2 3\n3 4 5\n1 a w\n1 b y\n2 B z\n2 b x\n");

        yield return new(
            "SortWithComparerThatNeverReturnsZero",
            """
            let sorted = [5, 3, 5, 1, 4, 3, 2, 5, 1, 3, 4, 5, 6, 7, 1, 2, 3, 4, 5, 6, 7, 8, 9, 1].sortWith((a, b) => if a < b then -1 else 1)
            += sorted
            """,
            "",
            "1 1 1 1 2 2 3 3 3 3 4 4 4 5 5 5 5 5 6 6 7 7 8 9\n");

        yield return new(
            "BoundsOnArraysAndLists",
            """
            [0, 1, 2, 3, 8, 50] -> n {
                let random = new Random(n)
                int[] drawn = [0..<n -> _ do random.Next(0, 12)]
                let a = drawn.sort()
                List<int> b = [..a]
                double[] c = [a -> x do x / 2.0]
                string[] d = [a -> x do new string('b', x)]
                let e = [a -> x do (x, 'k')]
                let down = a.reverse()
                -1..13 -> v {
                    let lo = a.count(x => x < v)
                    let hi = a.count(x => x <= v)
                    let ok = a.lowerBound(v) == lo && a.upperBound(v) == hi && b.lowerBound(v) == lo && b.upperBound(v) == hi
                        && c.lowerBound(v / 2.0) == lo && c.upperBound(v / 2.0) == hi
                        && e.lowerBound((v, 'k')) == lo && e.upperBound((v, 'k')) == hi && e.upperBound((v, 'a')) == lo
                        && down.lowerBound(v, int.desc) == n - hi && down.upperBound(v, int.desc) == n - lo
                        && (v < 0 || d.lowerBound(new string('b', v)) == lo && d.upperBound(new string('b', v)) == hi)
                    if !ok { += (n, v) }
                }
            }
            += ["A", "B", "a", "b"].lowerBound("a")
            += [double.NaN, 1.0, 2.0].upperBound(double.NaN)
            += "done"
            """,
            "",
            "2\n1\ndone\n");
    }

    private static IEnumerable<TestCase> Numeric()
    {
        yield return new(
            "MinMaxOfDoublesAndMixedTypes",
            """
            double nan = double.NaN
            += (min(1.0, nan), min(nan, 1.0), max(1.0, nan))
            += (max(nan, 1.0), max(nan, nan), min(nan, nan))
            += 1 / min(0.0, -0.0)
            += 1 / max(-0.0, 0.0)
            += (min(double.NegativeInfinity, nan), max(double.PositiveInfinity, nan))
            long big = 9223372036854775807L
            int small = -2147483648
            += (min(big, small), max(small, big), max(2.5, small))
            += min(3, 1, 2)
            += (max(1.5, 2, 1.75), min(big, 5, 7L))
            mut double d = 3
            += chmin(ref d, nan)
            += (d, chmax(ref d, 1.0), d)
            d >=> 3.5
            += d
            """,
            "",
            "NaN NaN 1\n1 NaN NaN\nInfinity\n-Infinity\nNaN Infinity\n-2147483648 9223372036854775807 2.5\n1\n2 5\ntrue\nNaN true 1\n1\n")
        {
            ExpectedWarnings = ["`chmin` is deprecated", "`chmax` is deprecated"],
        };

        yield return new(
            "PowModAgreesWithBigInteger",
            """
            long[] mods = [1, 2, 3, 4, 97, 998244353, 2147483647, 2147483648L, 4294967295L, 4294967296L, 4294967297L, 4294967311L, 1000000000039L, 1000000000040L, 4611686018427387903L, 4611686018427387904L, 9223372036854775807L, 9223372036854775806L, 9223372036854775783L]
            long[] values = [0, 1, 2, -1, -2, 7, 998244352, 4294967295L, 4294967296L, 9223372036854775807L, -9223372036854775807L]
            long[] exponents = [0, 1, 2, 3, 63, 64, 65, 1000000007, 9223372036854775807L]
            mut int bad = 0
            mods -> m {
                values -> v {
                    exponents -> e {
                        let expected = (long)System.Numerics.BigInteger.ModPow(((System.Numerics.BigInteger)v % m + m) % m, e, m)
                        if pow(v, e, m) != expected { bad += 1; if bad < 5 { += (v, e, m) } }
                    }
                }
            }
            let random = new Random(3)
            0..<3000 -> _ {
                let m = random.NextInt64(1L, 9223372036854775807L) >> random.Next(0, 62)
                if m > 0 {
                    let v = random.NextInt64()
                    let e = random.NextInt64() >> random.Next(0, 62)
                    if pow(v, e, m) != (long)System.Numerics.BigInteger.ModPow(v, e, m) then bad += 1
                }
            }
            += bad
            """,
            "",
            "0\n");

        yield return new(
            "ArrayHelpersAgreeWithOtherSources",
            """
            int[] a = [1..6]
            List<int> b = [1..6]
            HashSet<int> c = [1..6]
            int[] none = []
            += (a.map(x => x * 2).sum(), b.map(x => x * 2).sum(), c.map(x => x * 2).sum())
            += a.filter(x => x % 2 == 0)
            += b.filter(x => x % 2 == 0)
            += (a.fold("", (s, x) => s + x), b.fold("", (s, x) => s + x), c.fold("", (s, x) => s + x))
            += (none.map(x => x).Length, none.filter(x => true).Length, none.fold(7, (s, x) => s + x))
            let pref, total = a.mapFold(0, (acc, x) => { let next = acc + x; (next, next) })
            += pref
            += total
            += a.scan(0, (s, x) => s + x)
            string[] words = ["b", "a", "b"]
            += words.map(w => w + w)
            += words.freq()["b"]
            object[] boxes = words
            += boxes.map(x => x.ToString())
            """,
            "",
            "42 42 42\n2 4 6\n2 4 6\n123456 123456 123456\n0 0 7\n1 3 6 10 15 21\n21\n0 1 3 6 10 15 21\nbb aa bb\n2\nb a b\n");
    }

    // `random.Next(k, k + 1)` is always `k`, but PSCP does not know its type.
    private static IEnumerable<TestCase> TypesFromDotNetCalls()
    {
        yield return new(
            "CollectionHelpersOnUnknownElementTypes",
            """
            let n = 4
            let random = new Random(1)
            int[] sorted = [0..<n -> i do random.Next(9 - i, 10 - i)].sort()
            += sorted
            List<int> source = [3, 1, 2]
            int[] fromList = [source -> x do random.Next(x, x + 1)].sort()
            += fromList
            let plain = [0..<n -> i do random.Next(9 - i, 10 - i)]
            += plain.sort()
            += plain.map(x => x + 1)
            += plain.Length
            += plain[1] + 1
            int[] reversed = [0..<n -> i do random.Next(i, i + 1)].reverse()
            int[] distinct = [0..<n -> i do random.Next(i / 2, i / 2 + 1)].distinct()
            += reversed
            += distinct
            int total = [0..<n -> i do random.Next(i, i + 1)].sum()
            int most = [0..<n -> i do random.Next(i, i + 1)].max()
            += (total, most)
            += [0..<n -> i do random.Next(i, i + 1)].sortBy(x => -x)
            += [0..<n -> i do random.Next(i, i + 1)].filter(x => x > 1).fold(0, (s, x) => s + x)
            int[] listed = [random.Next(5, 6), random.Next(4, 5)].sort()
            += listed
            int[][] rows = [0..<2 -> i do [0..<3 -> j do random.Next(9 - i - j, 10 - i - j)].sort()]
            += rows
            int[] empty = [0..<0 -> i do random.Next(i, i + 1)].sort()
            += empty.Length
            double[] reals = [0..<3 -> i do Math.Sqrt((3 - i) * (3 - i))].sort()
            += reals
            """,
            "",
            "6 7 8 9\n1 2 3\n6 7 8 9\n10 9 8 7\n4\n9\n3 2 1 0\n0 1\n6 3\n3 2 1 0\n5\n4 5\n7 8 9\n6 7 8\n0\n1 2 3\n");

        yield return new(
            "CollectionsOfUnknownElementTypes",
            """
            let random = new Random(1)
            List<int> source = [7, 8, 9]
            let mixed = [random.Next(3, 4), ..source.GetRange(0, 2), 0..<2 -> i do random.Next(i, i + 1)]
            += mixed
            let table = [0..<2 -> i do [0..<2 -> j do random.Next(i + j, i + j + 1)]]
            += table
            += table[1][1] + 1
            for row in table { += row }
            let lazy = (0..<3 -> i do random.Next(i, i + 1))
            += sum lazy
            += max (0..<3 -> i do random.Next(i, i + 1))
            += [source -> i, x do random.Next(i + x, i + x + 1)]
            += [0..<2 -> i do { let t = random.Next(i, i + 1); random.Next(t, t + 1) }]
            mut int order = 0
            int next() { order += 1; random.Next(order, order + 1) }
            += [next(), 0..<2 -> _ do random.Next(next(), order + 1), next()]
            int[] made() { [0..<3 -> i do random.Next(i, i + 1)] }
            int added(int[] xs) { sum xs }
            += made()
            += added([random.Next(1, 2)].reverse())
            HashSet<int> set = [0..<3 -> i do random.Next(i / 2, i / 2 + 1)]
            += set.Count
            List<int[]> arrays = []
            arrays += [random.Next(1, 2), random.Next(2, 3)]
            += arrays
            """,
            "",
            "3 7 8 0 1\n0 1\n1 2\n3\n0 1\n1 2\n3\n2\n7 9 11\n0 1\n1 2 3 4\n0 1 2\n1\n2\n1 2\n");

        yield return new(
            "TuplesWithUnknownElementTypes",
            """
            let random = new Random(1)
            let p = (random.Next(1, 2), 5)
            += p
            += p.1 + p.2
            let a, b = (random.Next(1, 2), 5)
            += a + b
            (int, int) pair() { (random.Next(1, 2), 7) }
            += pair()
            (int, int)[] sorted = [0..<3 -> i do (random.Next(9 - i, 10 - i), i)].sort()
            += sorted
            let ps = [0..<2 -> i do (random.Next(i, i + 1), i)]
            += ps.map(x => x.1 + x.2)
            ps -> (u, v) { += u + v }
            let x, (y, z) = (1, (random.Next(1, 2), 3))
            += x + y + z
            List<(int, string)> list = []
            list += (random.Next(1, 2), "a")
            += list
            """,
            "",
            "1 5\n6\n6\n1 7\n7 2\n8 1\n9 0\n0 2\n0\n2\n5\n1 a\n");
    }

    // Shapes of the generated C#: what the behavior of a run cannot show.
    public static void VerifyShapes(List<string> failures)
    {
        void Shape(string name, string source, string[] expected, string[] unexpected)
        {
            TranspilationResult result = PscpTranspiler.Transpile(source.Replace("\r\n", "\n", StringComparison.Ordinal), new TranspilationOptions("Pscp.Generated", "ShapeProgram"));
            string[] missing = expected.Where(text => !Regex.IsMatch(result.CSharpCode, text)).ToArray();
            string[] extra = unexpected.Where(text => Regex.IsMatch(result.CSharpCode, text)).ToArray();
            if (result.Diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error) || missing.Length > 0 || extra.Length > 0)
            {
                failures.Add($"GeneratedCode shape {name}: missing [{string.Join(", ", missing)}], unexpected [{string.Join(", ", extra)}]\nGenerated:\n{result.CSharpCode}");
            }
        }

        Shape(
            "ConstantReadByFunction",
            """
            let MOD = 1000000007L
            let ZERO = 0
            mut int changed = 1
            long f(long x) { x % MOD + ZERO + changed }
            += f 5
            """,
            [@"private const long MOD = 1000000007L;", @"static int ZERO", @"static int changed"],
            [@"const int ZERO", @"const int changed"]);

        Shape(
            "NestedBuilderHasNoLambda",
            """
            int n =
            let g = [0..<n -> i do [0..<n -> j do i * j]]
            += max (0..<n -> i do sum (0..<n -> j do g[i][j]))
            """,
            [],
            [@"Func<", @"\(\(\)\s*=>"]);

        Shape(
            "HelpersAreKeptOnlyWhenUsed",
            """
            int n =
            int[n] a =
            += a.sort()
            += [a -> x do long(x)].sortWith((x, y) => y <=> x)
            += [a -> x do (x, 1)]
            """,
            [@"class __PscpWriter", @" sortWith<T>\(", @" MergeSort<T>\(", @"class Separator<T>"],
            [@" mapFold<", @" sortBy<", @" lowerBound<", @"PowMontgomery", @"ParseDouble"]);

        Shape(
            "TextOnlyOutputNeedsNoNumberHelpers",
            """
            += "hello"
            """,
            [@"class __PscpWriter"],
            [@"__PscpRender", @"WriteDouble", @"WriteLong", @"__PscpSeq", @"__PscpOrder"]);

        Shape(
            "DoubleOutputKeepsItsFallback",
            """
            = 1.5
            """,
            [@"void WriteDouble\(", @"string formatDouble\("],
            [@"formatFloat", @"WriteItems"]);

        foreach (string helper in new[] { "all", "find", "findIndex", "findLastIndex" })
        {
            foreach (string call in new[] { $"xs.{helper}()", $"{helper} (xs -> x do x > 0)", $"{helper} [true, false]" })
            {
                IReadOnlyList<Diagnostic> diagnostics = PscpTranspiler.Check($"int[] xs = [1, 2]\nlet r = {call}\n");
                if (!diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error && diagnostic.EffectiveCode == "PSCP2507"))
                {
                    failures.Add($"MissingPredicate: expected PSCP2507 for `{call}`\n{string.Join("\n", diagnostics)}");
                }
            }
        }

        foreach (string call in new[] { "xs.all(x => x > 0)", "all (xs, x => x > 0)", "xs.any()", "xs.count()", "xs.find(x => x > 5, -1)", "xs.findLastIndex(x => x > 1)" })
        {
            IReadOnlyList<Diagnostic> diagnostics = PscpTranspiler.Check($"int[] xs = [1, 2]\n+= {call}\n");
            if (diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
            {
                failures.Add($"MissingPredicate: unexpected error for `{call}`\n{string.Join("\n", diagnostics)}");
            }
        }
    }
}
