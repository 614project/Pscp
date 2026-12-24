using System.Text.RegularExpressions;

namespace Pscp.Transpiler;

// Runtime helpers appended to the generated program. Each helper class is a template whose members are kept
// only when the program, or another kept member, refers to them by name (spec §31).
internal sealed partial class CSharpEmitter
{
    partial void EmitRuntimeHelpers()
    {
        string programText = _writer.ToString();
        bool verbose = _options.HelperEmission == HelperEmissionMode.Verbose;
        List<string> blocks = [];
        string usedText = programText;

        void Add(string block)
        {
            blocks.Add(block);
            usedText += "\n" + block;
        }

        if (verbose || programText.Contains("__PscpArray.", StringComparison.Ordinal))
        {
            Add(PruneRuntimeClass(ArrayHelpersTemplate, name => verbose || programText.Contains("__PscpArray." + name, StringComparison.Ordinal)));
        }

        if (verbose || programText.Contains("__PscpCollection.", StringComparison.Ordinal))
        {
            Add(CollectionHelpersTemplate);
        }

        if (verbose || programText.Contains("__PscpThunk.run(", StringComparison.Ordinal))
        {
            Add(ThunkHelpersTemplate);
        }

        if (_emitStdin || verbose)
        {
            Add(PruneRuntimeClass(StdinTemplate, name => verbose || programText.Contains($"{PscpBinder.StdinName}.{name}(", StringComparison.Ordinal)));
        }

        if (_emitStdout || verbose)
        {
            Add(PruneRuntimeClass(StdoutTemplate, (name, key) => verbose || _stdoutMembers.Contains(key) || _stdoutMembers.Contains(name)));
        }

        // The sequence helpers are extension methods, so a member call such as `xs.sort()` also uses them.
        string sequenceText = usedText;
        HashSet<string> sequenceHelpers = GetRuntimeClassMemberNames(SequenceHelpersTemplate);
        if (verbose || sequenceHelpers.Any(name => UsesSequenceHelper(sequenceText, name)))
        {
            Add(PruneRuntimeClass(SequenceHelpersTemplate, name => verbose || UsesSequenceHelper(sequenceText, name)));
        }

        // `__PscpWriter.WriteDouble` and `__PscpRender` refer to each other.
        string renderText = usedText;
        bool WritesDoubles() => usedText.Contains(".WriteDouble(", StringComparison.Ordinal);
        if (verbose || renderText.Contains("__PscpRender.", StringComparison.Ordinal) || WritesDoubles())
        {
            Add(PruneRuntimeClass(RenderTemplate, name => verbose
                || renderText.Contains("__PscpRender." + name + "(", StringComparison.Ordinal)
                || (name == "formatDouble" && WritesDoubles())));
        }

        if (verbose || usedText.Contains("__PscpWriter", StringComparison.Ordinal))
        {
            bool writesDoubles = verbose || WritesDoubles();
            bool writesIntegers = verbose || usedText.Contains(".WriteLong(", StringComparison.Ordinal);
            Add(PruneRuntimeClass(WriterTemplate, name => name switch
            {
                "WriteDouble" => writesDoubles,
                "WriteLong" => writesIntegers,
                _ => true,
            }));
        }

        if (verbose || usedText.Contains("__PscpOrder", StringComparison.Ordinal))
        {
            Add(OrderTemplate);
        }

        for (int i = 0; i < blocks.Count; i++)
        {
            if (i > 0)
            {
                _writer.WriteLine();
            }

            WriteRuntimeBlock(blocks[i]);
        }
    }

    private static bool UsesSequenceHelper(string text, string name)
        => text.Contains("__PscpSeq." + name + "(", StringComparison.Ordinal)
            || text.Contains("." + name + "(", StringComparison.Ordinal);

    // The class header, the kept members and the closing brace. Members are separated at brace depth 1; a member
    // is kept when `isRoot` accepts its name or a kept member refers to it (constructors and fields included).
    private static string PruneRuntimeClass(string template, Func<string, bool> isRoot)
        => PruneRuntimeClass(template, (name, _) => isRoot(name));

    // Roots are chosen by member name or by overload key (`writeln(int)`); a name a kept member refers to keeps
    // every overload of that name.
    private static string PruneRuntimeClass(string template, Func<string, string, bool> isRoot)
    {
        RuntimeClass runtime = GetRuntimeClass(template);
        IReadOnlyList<RuntimeMember> members = runtime.Members;
        bool[] kept = new bool[members.Count];
        Queue<int> pending = new();

        void Keep(int index)
        {
            if (!kept[index])
            {
                kept[index] = true;
                pending.Enqueue(index);
            }
        }

        for (int i = 0; i < members.Count; i++)
        {
            RuntimeMember member = members[i];
            if (member.Name.Length == 0 || member.Name == runtime.ClassName || isRoot(member.Name, member.Key))
            {
                Keep(i);
            }
        }

        while (pending.Count > 0)
        {
            HashSet<string> referenced = members[pending.Dequeue()].References;
            for (int i = 0; i < members.Count; i++)
            {
                if (!kept[i] && members[i].Name.Length > 0 && referenced.Contains(members[i].Name))
                {
                    Keep(i);
                }
            }
        }

        System.Text.StringBuilder builder = new();
        builder.Append(runtime.Header);
        for (int i = 0; i < members.Count; i++)
        {
            if (kept[i])
            {
                builder.Append(members[i].Text);
            }
        }

        builder.Append(runtime.Footer);
        return builder.ToString();
    }

    // The templates are constants, so each is split once per process.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, RuntimeClass> RuntimeClasses = new(ReferenceEqualityComparer.Instance);

    private static RuntimeClass GetRuntimeClass(string template)
        => RuntimeClasses.GetOrAdd(template, static text =>
        {
            (string header, List<(string Name, string Text)> members, string footer) = SplitRuntimeClass(text);
            return new RuntimeClass(header, members.Select(member => new RuntimeMember(member.Name, member.Text)).ToArray(), footer);
        });

    private sealed class RuntimeClass(string header, IReadOnlyList<RuntimeMember> members, string footer)
    {
        public string Header { get; } = header;

        public IReadOnlyList<RuntimeMember> Members { get; } = members;

        public string Footer { get; } = footer;

        public string ClassName { get; } = Regex.Match(header, @"(?:class|struct)\s+([A-Za-z_][A-Za-z0-9_]*)").Groups[1].Value;
    }

    private sealed class RuntimeMember(string name, string text)
    {
        private string? _key;
        private HashSet<string>? _references;

        public string Name { get; } = name;

        public string Text { get; } = text;

        public string Key => _key ??= GetRuntimeMemberKey(Text, Name);

        public HashSet<string> References => _references ??= CollectReferences();

        // The member's own name in its declaration is not a reference to its other overloads.
        private HashSet<string> CollectReferences()
        {
            HashSet<string> references = new(StringComparer.Ordinal);
            string code = StripRuntimeLiterals(Text);
            bool sawDeclaration = false;
            for (int i = 0; i < code.Length; i++)
            {
                if (!char.IsAsciiLetter(code[i]) && code[i] != '_')
                {
                    continue;
                }

                int start = i;
                while (i < code.Length && (char.IsAsciiLetterOrDigit(code[i]) || code[i] == '_'))
                {
                    i++;
                }

                string identifier = code[start..i];
                if (!sawDeclaration && identifier == Name)
                {
                    sawDeclaration = true;
                    continue;
                }

                references.Add(identifier);
            }

            return references;
        }
    }

    // `public void writeln(int value) { ... }` → `writeln(int)`; members without parameters use their name.
    private static string GetRuntimeMemberKey(string memberText, string name)
    {
        string signature = memberText.TrimStart();
        while (signature.StartsWith("//", StringComparison.Ordinal))
        {
            int newline = signature.IndexOf('\n');
            signature = newline < 0 ? string.Empty : signature[(newline + 1)..].TrimStart();
        }

        int open = FindRuntimeParameterList(signature, name);
        if (open < 0)
        {
            return name;
        }

        int depth = 0;
        int close = open;
        for (int i = open; i < signature.Length; i++)
        {
            if (signature[i] is '(' or '<' or '[')
            {
                depth++;
            }
            else if (signature[i] is ')' or '>' or ']')
            {
                depth--;
                if (depth == 0)
                {
                    close = i;
                    break;
                }
            }
        }

        string parameters = signature[(open + 1)..close];
        List<string> types = [];
        foreach (string parameter in SplitRuntimeParameters(parameters))
        {
            string trimmed = parameter.Trim();
            int lastSpace = trimmed.LastIndexOf(' ');
            types.Add(lastSpace < 0 ? trimmed : trimmed[..lastSpace].Trim());
        }

        return $"{name}({string.Join(",", types)})";
    }

    // Index of the `(` after `name` or `name<...>`, or -1.
    private static int FindRuntimeParameterList(string signature, string name)
    {
        for (int index = signature.IndexOf(name, StringComparison.Ordinal); index >= 0; index = signature.IndexOf(name, index + 1, StringComparison.Ordinal))
        {
            if (index > 0 && IsIdentifierCharacter(signature[index - 1]))
            {
                continue;
            }

            int end = SkipSpaces(signature, index + name.Length);
            if (end < signature.Length && signature[end] == '<' && signature.IndexOf('>', end) is int close && close >= 0)
            {
                end = SkipSpaces(signature, close + 1);
            }

            if (end < signature.Length && signature[end] == '(')
            {
                return end;
            }
        }

        return -1;

        static int SkipSpaces(string text, int position)
        {
            while (position < text.Length && char.IsWhiteSpace(text[position]))
            {
                position++;
            }

            return position;
        }
    }

    private static IEnumerable<string> SplitRuntimeParameters(string parameters)
    {
        if (parameters.Trim().Length == 0)
        {
            yield break;
        }

        int depth = 0;
        int start = 0;
        for (int i = 0; i < parameters.Length; i++)
        {
            switch (parameters[i])
            {
                case '(' or '<' or '[':
                    depth++;
                    break;
                case ')' or '>' or ']':
                    depth--;
                    break;
                case ',' when depth == 0:
                    yield return parameters[start..i];
                    start = i + 1;
                    break;
            }
        }

        yield return parameters[start..];
    }

    private static HashSet<string> GetRuntimeClassMemberNames(string template)
        => GetRuntimeClass(template).Members.Select(member => member.Name).Where(name => name.Length > 0).ToHashSet(StringComparer.Ordinal);

    private static (string Header, List<(string Name, string Text)> Members, string Footer) SplitRuntimeClass(string template)
    {
        string[] lines = template.Replace("\r", string.Empty).Split('\n');
        System.Text.StringBuilder header = new();
        int index = 0;
        for (; index < lines.Length; index++)
        {
            header.Append(lines[index]).Append('\n');
            if (lines[index].Trim() == "{")
            {
                index++;
                break;
            }
        }

        List<(string Name, string Text)> members = [];
        System.Text.StringBuilder footer = new();
        while (index < lines.Length)
        {
            string trimmed = lines[index].Trim();
            if (trimmed.Length == 0)
            {
                index++;
                continue;
            }

            if (trimmed == "}")
            {
                for (; index < lines.Length; index++)
                {
                    footer.Append(lines[index]).Append('\n');
                }

                break;
            }

            System.Text.StringBuilder member = new();
            int depth = 0;
            bool opened = false;
            int start = index;
            while (index < lines.Length)
            {
                string line = lines[index];
                member.Append(line).Append('\n');
                string stripped = StripRuntimeLiterals(line);
                string code = line.TrimStart().StartsWith("#", StringComparison.Ordinal) ? string.Empty : stripped;
                foreach (char ch in code)
                {
                    if (ch == '{')
                    {
                        depth++;
                        opened = true;
                    }
                    else if (ch == '}')
                    {
                        depth--;
                    }
                }

                index++;
                string lineTrimmed = stripped.TrimEnd();
                if (depth == 0 && (opened ? lineTrimmed.EndsWith('}') || lineTrimmed.EndsWith(';') : lineTrimmed.EndsWith(';')))
                {
                    break;
                }
            }

            // Leading comments belong to the member that follows them.
            int signature = start;
            while (signature < index - 1 && lines[signature].TrimStart().StartsWith("//", StringComparison.Ordinal))
            {
                signature++;
            }

            members.Add((GetRuntimeMemberName(lines[signature].Trim()), member.ToString()));
        }

        return (header.ToString(), members, footer.ToString());
    }

    private static string StripRuntimeLiterals(string text)
    {
        System.Text.StringBuilder builder = new();
        bool inString = false;
        bool inChar = false;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (inString || inChar)
            {
                if (ch == '\\')
                {
                    i++;
                }
                else if ((inString && ch == '"') || (inChar && ch == '\''))
                {
                    inString = false;
                    inChar = false;
                }

                continue;
            }

            if (ch == '"')
            {
                inString = true;
                continue;
            }

            if (ch == '\'')
            {
                inChar = true;
                continue;
            }

            if (ch == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                while (i < text.Length && text[i] != '\n')
                {
                    i++;
                }

                builder.Append('\n');
                continue;
            }

            builder.Append(ch);
        }

        return builder.ToString();
    }

    private static readonly Regex RuntimeMemberAttributePattern = new(@"^\[[^\]]*\]\s*(?=\S)", RegexOptions.CultureInvariant);
    private static readonly Regex RuntimeNestedClassPattern = new(@"^[a-z ]*\bclass\s+([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.CultureInvariant);

    // `public static T[] sort<T>(...)` → `sort`; `private int _length;` → `_length`; `public Foo()` → `Foo`;
    // `private static class Separator<T>` → `Separator`. An attribute on the same line is not part of the name.
    private static string GetRuntimeMemberName(string signature)
    {
        signature = RuntimeMemberAttributePattern.Replace(signature, string.Empty);
        if (RuntimeNestedClassPattern.Match(signature) is { Success: true } nested)
        {
            return nested.Groups[1].Value;
        }

        if (signature.StartsWith("//", StringComparison.Ordinal) || signature.StartsWith("#", StringComparison.Ordinal) || signature.StartsWith("[", StringComparison.Ordinal))
        {
            return string.Empty;
        }

        // The parameter list follows a name; a `(` after a space opens a tuple return type.
        int paren = signature.IndexOf('(');
        while (paren > 0 && signature[paren - 1] == ' ')
        {
            paren = signature.IndexOf('(', paren + 1);
        }

        int equals = signature.IndexOf(" = ", StringComparison.Ordinal);
        int semicolon = signature.IndexOf(';');
        int end = paren >= 0 && (equals < 0 || paren < equals) ? paren : equals >= 0 ? equals : semicolon >= 0 ? semicolon : signature.Length;
        string beforeEnd = signature[..end].TrimEnd();
        int genericDepth = 0;
        int nameEnd = beforeEnd.Length;
        for (int i = beforeEnd.Length - 1; i >= 0; i--)
        {
            char ch = beforeEnd[i];
            if (ch == '>')
            {
                genericDepth++;
            }
            else if (ch == '<')
            {
                genericDepth--;
                if (genericDepth == 0)
                {
                    nameEnd = i;
                }
            }
            else if (genericDepth == 0 && !(char.IsLetterOrDigit(ch) || ch == '_'))
            {
                return beforeEnd[(i + 1)..nameEnd];
            }
        }

        return beforeEnd[..nameEnd];
    }

    private const string ArrayHelpersTemplate =
        """
        public static class __PscpArray
        {
            public static T[] zero<T>(int n) => new T[n];

            public static T[] fillNew<T>(int n) where T : new()
            {
                T[] result = new T[n];
                for (int i = 0; i < n; i++)
                {
                    result[i] = new T();
                }

                return result;
            }

            public static T[][] jagged<T>(int n, int m)
            {
                T[][] result = new T[n][];
                for (int i = 0; i < n; i++)
                {
                    result[i] = new T[m];
                }

                return result;
            }
        }
        """;

    private const string CollectionHelpersTemplate =
        """
        public static class __PscpCollection
        {
            public static void enqueue<TElement, TPriority>(PriorityQueue<TElement, TPriority> queue, (TElement, TPriority) entry) => queue.Enqueue(entry.Item1, entry.Item2);
            public static bool tryAdd<TKey, TValue>(Dictionary<TKey, TValue> dictionary, (TKey, TValue) entry) where TKey : notnull => dictionary.TryAdd(entry.Item1, entry.Item2);
        }
        """;

    private const string ThunkHelpersTemplate =
        """
        public static class __PscpThunk
        {
            public static T run<T>(Func<T> thunk) => thunk();
        }
        """;

    // PSCP default order (spec §25.1): strings compare ordinally, tuples element by element, other types use
    // `Comparer<T>.Default` (numbers, `char`, `bool`, `IComparable<T>` including `operator<=>`).
    private const string OrderTemplate =
        """
        public static class __PscpOrder<T>
        {
            public static readonly IComparer<T> Asc = Create();
            public static readonly IComparer<T> Desc = Comparer<T>.Create((left, right) => Asc.Compare(right, left));
            // Whether equal values cannot be told apart, so that an unstable sort shows no difference (spec §24.6).
            public static readonly bool EqualIsSame = __PscpOrderCore.EqualIsSame(typeof(T));

            private static IComparer<T> Create()
            {
                if (typeof(T) == typeof(string)) return (IComparer<T>)(object)StringComparer.Ordinal;
                if (__PscpOrderCore.NeedsOrdinal(typeof(T))) return Comparer<T>.Create(static (left, right) => __PscpOrderCore.Instance.Compare(left, right));
                return Comparer<T>.Default;
            }
        }

        public sealed class __PscpOrderCore : System.Collections.IComparer
        {
            public static readonly __PscpOrderCore Instance = new();

            public static bool NeedsOrdinal(Type type)
            {
                if (type == typeof(string)) return true;
                Type? underlying = Nullable.GetUnderlyingType(type);
                if (underlying is not null) return NeedsOrdinal(underlying);
                return type.IsGenericType
                    && (type.FullName ?? string.Empty).StartsWith("System.ValueTuple`", StringComparison.Ordinal)
                    && Array.Exists(type.GetGenericArguments(), NeedsOrdinal);
            }

            public static bool EqualIsSame(Type type)
                => (type.IsPrimitive && type != typeof(double) && type != typeof(float))
                    || type.IsEnum
                    || (type.IsGenericType
                        && (type.FullName ?? string.Empty).StartsWith("System.ValueTuple`", StringComparison.Ordinal)
                        && Array.TrueForAll(type.GetGenericArguments(), EqualIsSame));

            public int Compare(object? left, object? right)
            {
                if (left is string leftText && right is string rightText) return string.CompareOrdinal(leftText, rightText);
                if (left is System.Collections.IStructuralComparable structural && right is not null) return structural.CompareTo(right, this);
                return System.Collections.Comparer.Default.Compare(left, right);
            }
        }
        """;
}
