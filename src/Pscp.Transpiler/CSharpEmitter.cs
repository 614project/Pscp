using System.Text;

namespace Pscp.Transpiler;

internal sealed partial class CSharpEmitter
{
    private readonly TranspilationOptions _options;
    private readonly SemanticAnalysisResult? _semantic;
    private readonly CodeWriter _writer = new();
    private readonly Stack<TypeDeclaration> _currentTypeStack = new();
    private readonly HashSet<DeclarationStatement> _hoistedGlobalDeclarations = [];
    // The hoisted declarations written as `const` fields: they have no initialization statement.
    private readonly HashSet<DeclarationStatement> _hoistedConstants = [];
    private readonly HashSet<string> _declaredTypeNames = new(StringComparer.Ordinal);
    private readonly HashSet<string> _declaredValueNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Stack<string>> _identifierAliases = new(StringComparer.Ordinal);

    // Names emitted as C# `const`. Integer arithmetic over constants only is a C# constant expression, which
    // the compiler checks for overflow (CS0220); PSCP arithmetic wraps (§8.1), so it is written `unchecked`.
    private readonly HashSet<string> _constNames = new(StringComparer.Ordinal);
    // Those of them that may hold `int.MinValue` or `long.MinValue`, whose negation overflows.
    private readonly HashSet<string> _minimumConstNames = new(StringComparer.Ordinal);
    private int _uncheckedDepth;
    private readonly Dictionary<string, DeclaredTypeShape> _declaredTypeShapes = new(StringComparer.Ordinal);
    private string _className = string.Empty;
    private string _runMethodName = "Run";
    private bool _emitStdin;
    private bool _emitStdout;
    private int _temporaryId;

    // Return types of the functions being emitted: a `return` value and a tail value are target-typed (§22.6).
    private readonly Stack<TypeSyntax?> _returnTypes = new();

    private TypeSyntax? CurrentReturnType => _returnTypes.Count > 0 ? _returnTypes.Peek() : null;

    private T WithReturnType<T>(TypeSyntax? returnType, Func<T> emit)
    {
        _returnTypes.Push(returnType is null || GetIsVoid(returnType) ? null : returnType);
        try
        {
            return emit();
        }
        finally
        {
            _returnTypes.Pop();
        }
    }

    private void WithReturnType(TypeSyntax? returnType, Action emit)
        => WithReturnType(returnType, () =>
        {
            emit();
            return 0;
        });

    private sealed record ConstructorShape(int ParameterCount);

    private sealed record DeclaredFieldShape(string Name, TypeSyntax Type);

    private sealed record DeclaredTypeShape(
        string Name,
        bool IsValueType,
        IReadOnlyList<DeclaredFieldShape> Fields,
        IReadOnlyList<ConstructorShape> Constructors);

    public CSharpEmitter(TranspilationOptions options, SemanticAnalysisResult? semantic = null)
    {
        _options = options;
        _semantic = semantic;
    }

    public string Emit(PscpProgram program)
    {
        (_emitStdin, _emitStdout) = AnalyzeRuntimeUsage(program);
        CollectDeclaredTypeNames(program.Types);
        CollectDeclaredValueNames(program);
        CollectDeclaredTypeShapes(program.Types, null);
        CollectHoistedGlobalDeclarations(program);
        ChooseGeneratedMemberNames();

        CollectTypeVisibleConstants(program);
        foreach (string usingLine in CollectUsings(program))
        {
            _writer.WriteLine(usingLine);
        }

        // Types see the top-level constants they use (spec §7.4) through the program class.
        if (_typeVisibleConstants.Count > 0 || TypesUseRuntime(program))
        {
            _writer.WriteLine($"using static {program.NamespaceName ?? _options.Namespace}.{_className};");
        }

        _writer.WriteLine();
        _writer.WriteLine("#nullable enable");
        _writer.WriteLine();
        if (_options.Explain && !string.IsNullOrWhiteSpace(_options.ExplainSource))
        {
            EmitExplainSourceHeader(_options.ExplainSource!);
            _writer.WriteLine();
        }

        _writer.WriteLine($"namespace {program.NamespaceName ?? _options.Namespace};");
        _writer.WriteLine();

        foreach (TypeDeclaration type in program.Types)
        {
            EmitTypeDeclaration(type);
            _writer.WriteLine();
        }

        _writer.WriteLine($"public static class {_className}");
        _writer.WriteLine("{");
        _writer.Indent();
        // Generated names use the reserved `__pscp` prefix, so they never collide with user names (spec §5.4).
        // They are internal so type declarations can reach them through `using static`.
        if (_emitStdin)
        {
            _writer.WriteLine($"internal static readonly __PscpStdin {PscpBinder.StdinName} = new();");
        }

        if (_emitStdout)
        {
            _writer.WriteLine($"internal static readonly __PscpStdout {PscpBinder.StdoutName} = new();");
        }

        if (_emitStdin || _emitStdout)
        {
            _writer.WriteLine();
        }

        EmitTypeVisibleConstants();
        EmitHoistedGlobalFields();

        foreach (FunctionDeclaration function in program.Functions)
        {
            EmitFunction(function, includeAccessibility: true, isStatic: true);
            _writer.WriteLine();
        }

        EmitMain(program.GlobalStatements);
        _writer.Unindent();
        _writer.WriteLine("}");
        _writer.WriteLine();
        EmitRuntimeHelpers();
        return PruneUsingDirectives(_writer.ToString(), program.Usings);
    }

    private static string NormalizeUsingLine(string text)
    {
        string trimmed = text.Trim();
        return trimmed.EndsWith(';') ? trimmed : trimmed + ";";
    }

    private static IEnumerable<string> CollectUsings(PscpProgram program)
    {
        HashSet<string> seen = new(StringComparer.Ordinal);
        string[] defaults =
        [
            "using System;",
            "using System.Collections.Generic;",
            "using System.Globalization;",
            "using System.IO;",
            "using System.Linq;",
            "using System.Text;",
        ];

        foreach (string line in defaults)
        {
            if (seen.Add(line))
            {
                yield return line;
            }
        }

        foreach (UsingDirective directive in program.Usings)
        {
            string text = NormalizeUsingLine(directive.Text);
            if (seen.Add(text))
            {
                yield return text;
            }
        }
    }

    private static string PruneUsingDirectives(string code, IReadOnlyList<UsingDirective> explicitUsings)
    {
        HashSet<string> userUsings = explicitUsings
            .Select(directive => NormalizeUsingLine(directive.Text))
            .ToHashSet(StringComparer.Ordinal);
        string normalized = code.Replace("\r", string.Empty);
        string[] lines = normalized.Split('\n');
        int bodyStart = 0;
        while (bodyStart < lines.Length && (lines[bodyStart].StartsWith("using ", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(lines[bodyStart])))
        {
            bodyStart++;
        }

        string body = string.Join("\n", lines.Skip(bodyStart));
        bool needsCollectionsGeneric =
            body.Contains("List<", StringComparison.Ordinal)
            || body.Contains("Dictionary<", StringComparison.Ordinal)
            || body.Contains("HashSet<", StringComparison.Ordinal)
            || body.Contains("Queue<", StringComparison.Ordinal)
            || body.Contains("Stack<", StringComparison.Ordinal)
            || body.Contains("LinkedList<", StringComparison.Ordinal)
            || body.Contains("PriorityQueue<", StringComparison.Ordinal)
            || body.Contains("SortedSet<", StringComparison.Ordinal)
            || body.Contains("SortedDictionary<", StringComparison.Ordinal)
            || body.Contains("SortedList<", StringComparison.Ordinal)
            || body.Contains("KeyValuePair<", StringComparison.Ordinal)
            || body.Contains("Comparer<", StringComparison.Ordinal)
            || body.Contains("EqualityComparer<", StringComparison.Ordinal)
            || body.Contains("IEnumerable<", StringComparison.Ordinal)
            || body.Contains("IEnumerator<", StringComparison.Ordinal)
            || body.Contains("ICollection<", StringComparison.Ordinal)
            || body.Contains("IList<", StringComparison.Ordinal)
            || body.Contains("ISet<", StringComparison.Ordinal)
            || body.Contains("IDictionary<", StringComparison.Ordinal)
            || body.Contains("IReadOnlyList<", StringComparison.Ordinal)
            || body.Contains("IReadOnlyCollection<", StringComparison.Ordinal)
            || body.Contains("IReadOnlyDictionary<", StringComparison.Ordinal)
            || body.Contains("IReadOnlySet<", StringComparison.Ordinal)
            || body.Contains("IComparer<", StringComparison.Ordinal)
            || body.Contains("IEqualityComparer<", StringComparison.Ordinal)
            || body.Contains("Comparison<", StringComparison.Ordinal);
        bool needsGlobalization =
            body.Contains("CultureInfo", StringComparison.Ordinal)
            || body.Contains("NumberStyles", StringComparison.Ordinal);
        bool needsIO =
            body.Contains("StreamReader", StringComparison.Ordinal)
            || body.Contains("StreamWriter", StringComparison.Ordinal)
            || body.Contains("StringWriter", StringComparison.Ordinal)
            || body.Contains("StringReader", StringComparison.Ordinal)
            || body.Contains("TextWriter", StringComparison.Ordinal)
            || body.Contains("TextReader", StringComparison.Ordinal)
            || body.Contains("Stream", StringComparison.Ordinal)
            || body.Contains("EndOfStreamException", StringComparison.Ordinal)
            || body.Contains("IOException", StringComparison.Ordinal)
            || body.Contains("File.", StringComparison.Ordinal)
            || body.Contains("Directory.", StringComparison.Ordinal)
            || body.Contains("Path.", StringComparison.Ordinal);
        bool needsLinq =
            body.Contains("Enumerable", StringComparison.Ordinal)
            || body.Contains("SelectMany", StringComparison.Ordinal)
            || body.Contains(".ToArray(", StringComparison.Ordinal)
            || body.Contains(".ToList(", StringComparison.Ordinal)
            || body.Contains(".ToHashSet(", StringComparison.Ordinal)
            || body.Contains(".ToDictionary(", StringComparison.Ordinal)
            || body.Contains(".Distinct(", StringComparison.Ordinal)
            || body.Contains(".Reverse(", StringComparison.Ordinal)
            || body.Contains(".Any(", StringComparison.Ordinal)
            || body.Contains(".All(", StringComparison.Ordinal)
            || body.Contains(".Where(", StringComparison.Ordinal)
            || body.Contains(".Select(", StringComparison.Ordinal)
            || body.Contains(".OrderBy(", StringComparison.Ordinal)
            || body.Contains(".OrderByDescending(", StringComparison.Ordinal)
            || body.Contains(".ThenBy(", StringComparison.Ordinal)
            || body.Contains(".ThenByDescending(", StringComparison.Ordinal)
            || body.Contains(".Sum(", StringComparison.Ordinal)
            || body.Contains(".Min(", StringComparison.Ordinal)
            || body.Contains(".Max(", StringComparison.Ordinal)
            || body.Contains(".Count(", StringComparison.Ordinal)
            || body.Contains(".First(", StringComparison.Ordinal)
            || body.Contains(".FirstOrDefault(", StringComparison.Ordinal)
            || body.Contains(".Last(", StringComparison.Ordinal)
            || body.Contains(".LastOrDefault(", StringComparison.Ordinal)
            || body.Contains(".Single(", StringComparison.Ordinal)
            || body.Contains(".SingleOrDefault(", StringComparison.Ordinal)
            || body.Contains(".Take(", StringComparison.Ordinal)
            || body.Contains(".Skip(", StringComparison.Ordinal)
            || body.Contains(".Zip(", StringComparison.Ordinal)
            || body.Contains(".Aggregate(", StringComparison.Ordinal)
            || body.Contains(".GroupBy(", StringComparison.Ordinal);
        bool needsText =
            body.Contains("StringBuilder", StringComparison.Ordinal)
            || body.Contains("Encoding", StringComparison.Ordinal)
            || body.Contains("UTF8Encoding", StringComparison.Ordinal);

        List<string> result = [];
        foreach (string line in lines)
        {
            if (!line.StartsWith("using ", StringComparison.Ordinal))
            {
                result.Add(line);
                continue;
            }

            if (userUsings.Contains(line.Trim()))
            {
                result.Add(line);
                continue;
            }

            bool keep = line switch
            {
                "using System;" => true,
                "using System.Collections.Generic;" => needsCollectionsGeneric,
                "using System.Globalization;" => needsGlobalization,
                "using System.IO;" => needsIO,
                "using System.Linq;" => needsLinq,
                "using System.Text;" => needsText,
                _ => true,
            };

            if (keep)
            {
                result.Add(line);
            }
        }

        return string.Join("\n", result);
    }

    // Top-level `let` constants read inside type declarations become class-level constants (spec §7.5).
    private readonly List<DeclarationStatement> _typeVisibleConstants = [];

    private void CollectTypeVisibleConstants(PscpProgram program)
    {
        if (_semantic is null || _semantic.ConstantsUsedByTypes.Count == 0)
        {
            return;
        }

        foreach (DeclarationStatement declaration in program.GlobalStatements.OfType<DeclarationStatement>())
        {
            if (declaration is { IsInputShorthand: false, Initializer: not null, Targets.Count: 1 }
                && declaration.Targets[0] is NameTarget name
                && _semantic.ConstantsUsedByTypes.Contains(name.Name))
            {
                _typeVisibleConstants.Add(declaration);
            }
        }
    }

    private void EmitTypeVisibleConstants()
    {
        foreach (DeclarationStatement declaration in _typeVisibleConstants)
        {
            string name = EscapeName(((NameTarget)declaration.Targets[0]).Name);
            TypeSyntax? type = GetDeclarationEmissionType(declaration);
            string typeText = type is null ? "object" : EmitType(type);
            if (TryGetConstInitializer(declaration.Initializer!, out string? constText, out string? constType)
                && (type is null ? constType : TryGetConstTypeText(type)) is string constTypeText
                && IsConstInitializerCompatible(constTypeText, constType!))
            {
                _writer.WriteLine($"public const {constTypeText} {name} = {constText};");
                RegisterConst(name, constTypeText, declaration.Initializer!);
            }
            else
            {
                _writer.WriteLine($"public static readonly {typeText} {name} = {EmitExpression(declaration.Initializer!, type)};");
            }
        }

        if (_typeVisibleConstants.Count > 0)
        {
            _writer.WriteLine();
        }
    }

    private void CollectHoistedGlobalDeclarations(PscpProgram program)
    {
        HashSet<string> referencedNames = [];
        foreach (FunctionDeclaration function in program.Functions)
        {
            CollectReferencedNames(function.Body, referencedNames);
        }

        foreach (DeclarationStatement declaration in program.GlobalStatements.OfType<DeclarationStatement>())
        {
            if (!_typeVisibleConstants.Contains(declaration) && CanHoistGlobalDeclaration(declaration) && IsReferencedOutsideMain(declaration, referencedNames))
            {
                _hoistedGlobalDeclarations.Add(declaration);
            }
        }
    }

    private void EmitHoistedGlobalFields()
    {
        foreach (DeclarationStatement declaration in _hoistedGlobalDeclarations)
        {
            if (!TryGetFieldEntries(declaration, out IReadOnlyList<(string Name, TypeSyntax Type, Expression? Initializer)>? entries))
            {
                continue;
            }

            // A constant that functions read (`let MOD = 998244353`) stays a C# constant, so that the JIT can turn
            // `x % MOD` into a multiplication. C# rejects a division by a constant zero, which must stay a
            // run-time error, so a zero stays a field.
            if (TryGetConstDeclaration(declaration, out string? constTypeText, out string? constText)
                && (constTypeText is not ("int" or "long") || (TryEvaluateConst(constTypeText, declaration.Initializer!, out long constValue) && constValue != 0)))
            {
                string constName = entries!.Single().Name;
                _writer.WriteLine($"private const {constTypeText} {constName} = {constText};");
                RegisterConst(constName, constTypeText!, declaration.Initializer!);
                _hoistedConstants.Add(declaration);
                continue;
            }

            foreach ((string name, TypeSyntax type, _) in entries!)
            {
                _writer.WriteLine($"private static {EmitType(type)} {name} = default!;");
            }
        }

        if (_hoistedGlobalDeclarations.Count > 0)
        {
            _writer.WriteLine();
        }
    }

    private bool CanHoistGlobalDeclaration(DeclarationStatement declaration)
        => TryGetFieldEntries(declaration, out _);

    private static bool IsReferencedOutsideMain(DeclarationStatement declaration, HashSet<string> referencedNames)
        => declaration.Targets.Any(target => TargetContainsReferencedName(target, referencedNames));

    private static bool TargetContainsReferencedName(BindingTarget target, HashSet<string> referencedNames)
        => target switch
        {
            NameTarget nameTarget => referencedNames.Contains(nameTarget.Name),
            TupleTarget tupleTarget => tupleTarget.Elements.Any(element => TargetContainsReferencedName(element, referencedNames)),
            _ => false,
        };

    private void EmitHoistedDeclarationInitialization(DeclarationStatement declaration)
    {
        if (declaration.IsInputShorthand)
        {
            EmitHoistedInputDeclaration(declaration);
            return;
        }

        if (declaration.Targets.Count > 1)
        {
            string initializer = declaration.Initializer is null ? "default!" : EmitExpression(declaration.Initializer, declaration.ExplicitType);
            _writer.WriteLine($"({string.Join(", ", declaration.Targets.Select(EmitBindingPattern))}) = {initializer};");
            return;
        }

        if (declaration.Targets[0] is DiscardTarget)
        {
            if (declaration.Initializer is not null)
            {
                _writer.WriteLine($"_ = {EmitExpression(declaration.Initializer, declaration.ExplicitType)};");
            }

            return;
        }

        string name = EmitBindingPattern(declaration.Targets[0]);
        if (declaration.ExplicitType is SizedArrayTypeSyntax sizedType && declaration.Initializer is null)
        {
            _writer.WriteLine($"{name} = {EmitSizedArrayCreationExpression(sizedType)};");
            return;
        }

        if (declaration.Initializer is not null
            && TryEmitLoweredHoistedDeclarationInitialization(declaration, name))
        {
            return;
        }

        TypeSyntax? declaredType = GetDeclarationEmissionType(declaration);
        string initializerText = declaration.Initializer is null
            ? EmitImplicitInitializer(declaration.ExplicitType)
            : EmitExpression(declaration.Initializer, declaredType);
        _writer.WriteLine($"{name} = {initializerText};");
    }

    private void EmitHoistedInputDeclaration(DeclarationStatement declaration)
    {
        if (declaration.ExplicitType is null)
        {
            return;
        }

        if (TryEmitDirectInputDeclaration(declaration, hoisted: true))
        {
            return;
        }

        if (declaration.Targets.Count == 1 && declaration.Targets[0] is TupleTarget tupleTarget)
        {
            _writer.WriteLine($"{EmitBindingPattern(tupleTarget)} = {EmitInputRead(declaration.ExplicitType)};");
            return;
        }

        foreach (BindingTarget target in declaration.Targets)
        {
            string readExpression = EmitInputRead(declaration.ExplicitType);
            if (target is DiscardTarget)
            {
                _writer.WriteLine($"_ = {readExpression};");
            }
            else
            {
                _writer.WriteLine($"{EmitBindingPattern(target)} = {readExpression};");
            }
        }
    }

    private static void CollectReferencedNames(BlockStatement block, HashSet<string> names)
    {
        IdentifierCollector collector = new(names);
        collector.VisitBlock(block);
    }

    // Names of all identifiers referenced below a node.
    private sealed class IdentifierCollector : SyntaxRewriter
    {
        private readonly HashSet<string> _names;

        public IdentifierCollector(HashSet<string> names)
            : base(SyntaxSpans.Empty)
        {
            _names = names;
        }

        public override Expression VisitIdentifier(IdentifierExpression identifier)
        {
            _names.Add(identifier.Name);
            return identifier;
        }
    }

    private void EmitTypeDeclaration(TypeDeclaration declaration, bool isNested = false)
    {
        _currentTypeStack.Push(declaration);
        string emittedHeader = GetEmittedTypeHeader(declaration);
        if (isNested && !HasAccessModifier(emittedHeader))
        {
            emittedHeader = "public " + emittedHeader;
        }

        if (!declaration.HasBody)
        {
            string header = emittedHeader;
            _writer.WriteLine(header.EndsWith(";", StringComparison.Ordinal)
                ? header
                : header + ";");
            _currentTypeStack.Pop();
            return;
        }

        _writer.WriteLine(emittedHeader);
        _writer.WriteLine("{");
        _writer.Indent();
        if (NeedsStructInitializingConstructor(declaration))
        {
            // C# 10 requires a declared constructor in a struct with field initializers (CS8983). `new T()` runs
            // the initializers, so auto-constructed collection fields exist after `new()` (§28.2).
            _writer.WriteLine($"public {declaration.Name}() {{ }}");
            _writer.WriteLine();
        }

        foreach (TypeMember member in declaration.Members)
        {
            EmitTypeMember(member);
        }
        _writer.Unindent();
        _writer.WriteLine("}");
        _currentTypeStack.Pop();
    }

    private static bool NeedsStructInitializingConstructor(TypeDeclaration declaration)
    {
        if (!IsValueTypeDeclaration(declaration.HeaderText)
            || declaration.HeaderText.Contains('(')
            || declaration.Members.OfType<MethodMember>().Any(method => method.IsConstructor))
        {
            return false;
        }

        return declaration.Members.Any(member => member switch
        {
            FieldMember field => !field.Modifiers.Contains("static", StringComparer.Ordinal)
                && !field.Modifiers.Contains("const", StringComparer.Ordinal)
                && (field.Declaration.Initializer is not null
                    || field.Declaration.ExplicitType is SizedArrayTypeSyntax
                    || field.Declaration.ExplicitType is NamedTypeSyntax named && IsKnownAutoConstructType(named)),
            PropertyMember property => property.Initializer is not null && !property.Modifiers.Contains("static", StringComparer.Ordinal),
            _ => false,
        });
    }

    private static bool HasAccessModifier(string header)
        => System.Text.RegularExpressions.Regex.IsMatch(header, @"^\s*(?:[a-z]+\s+)*?(?:public|private|protected|internal|file)\b");

    private void EmitTypeMember(TypeMember member)
    {
        switch (member)
        {
            case NestedTypeMember nested:
                EmitTypeDeclaration(nested.Declaration, isNested: true);
                break;
            case RawTypeMember raw:
                _writer.WriteLine(raw.Text.Trim());
                break;
            case FieldMember field:
                EmitDeclaration(field.Declaration, isField: true, modifiers: field.Modifiers);
                break;
            case MethodMember method:
                EmitMethodMember(method);
                break;
            case PropertyMember property:
                EmitPropertyMember(property);
                break;
            case OperatorMember @operator:
                EmitOperatorMember(@operator);
                break;
            case OrderingShorthandMember ordering:
                EmitOrderingShorthandMember(ordering);
                break;
        }

        _writer.WriteLine();
    }

    private void EmitOrderingShorthandMember(OrderingShorthandMember ordering)
    {
        string currentType = GetCurrentDeclaringTypeName();
        if (ordering.ParameterNames.Count >= 2)
        {
            string leftName = EscapeName(ordering.ParameterNames[0]);
            string rightName = EscapeName(ordering.ParameterNames[1]);
            WithReturnType(new NamedTypeSyntax("int", Immutable.List<TypeSyntax>()), () => EmitMethodLike($"public static int CompareTo({currentType} {leftName}, {currentType} {rightName})", ordering.Body, isVoidLike: false));
            _writer.WriteLine($"public int CompareTo({currentType} other) => CompareTo(this, other);");
        }
        else
        {
            string otherName = ordering.ParameterNames.Count == 0 ? "other" : EscapeName(ordering.ParameterNames[0]);
            WithReturnType(new NamedTypeSyntax("int", Immutable.List<TypeSyntax>()), () => EmitMethodLike($"public int CompareTo({currentType} {otherName})", ordering.Body, isVoidLike: false));
            _writer.WriteLine($"public static int CompareTo({currentType} left, {currentType} right) => left.CompareTo(right);");
        }

        // Spec §25.3: relational operators follow the order unless the type declares them itself.
        HashSet<string> declaredOperators = _currentTypeStack.Peek().Members.OfType<OperatorMember>().Select(member => member.OperatorTokenText.Trim()).ToHashSet(StringComparer.Ordinal);
        foreach (string op in new[] { "<", ">", "<=", ">=" })
        {
            if (!declaredOperators.Contains(op))
            {
                _writer.WriteLine($"public static bool operator {op}({currentType} left, {currentType} right) => CompareTo(left, right) {op} 0;");
            }
        }
    }

    private void EmitMethodMember(MethodMember method)
    {
        // Explicit interface implementations and static constructors take no access modifier.
        string modifiers = method.Name.Contains('.') || (method.IsConstructor && method.Modifiers.Contains("static", StringComparer.Ordinal))
            ? (method.Modifiers.Count == 0 ? string.Empty : string.Join(" ", method.Modifiers) + " ")
            : FormatMemberModifiers(method.Modifiers);
        string parameters = string.Join(", ", method.Parameters.Select(EmitParameter));
        string signature = method.IsConstructor
            ? $"{modifiers}{method.Name}({parameters})"
            : $"{modifiers}{EmitType(method.ReturnType!)} {EscapeMemberName(method.Name)}({parameters})";
        if (!string.IsNullOrWhiteSpace(method.InitializerText))
        {
            signature += " " + method.InitializerText;
        }

        if (!string.IsNullOrWhiteSpace(method.ConstraintText))
        {
            signature += " " + method.ConstraintText;
        }

        WithReturnType(method.IsConstructor ? null : method.ReturnType, () => EmitMethodLike(signature, method.Body, method.IsConstructor || (method.ReturnType is not null && GetIsVoid(method.ReturnType))));
    }

    private void EmitPropertyMember(PropertyMember property)
    {
        // An explicit interface implementation (`int IFoo.Size => n`) takes no access modifier.
        string modifiers = property.Name.Contains('.')
            ? (property.Modifiers.Count == 0 ? string.Empty : string.Join(" ", property.Modifiers) + " ")
            : FormatMemberModifiers(property.Modifiers);
        string name = property.IndexerParameters is null
            ? EscapeMemberName(property.Name)
            : $"this[{string.Join(", ", property.IndexerParameters.Select(EmitParameter))}]";
        string signature = $"{modifiers}{EmitType(property.Type)} {name}";
        if (property.Accessors is null)
        {
            WithReturnType(property.Type, () => EmitPropertyBody(signature, property.Body));
            return;
        }

        EmitPropertyAccessors(signature, property);
    }

    // The C# accessor forms: `{ get; set; }` stays on one line, accessors with bodies get a block each.
    private void EmitPropertyAccessors(string signature, PropertyMember property)
    {
        IReadOnlyList<PropertyAccessor> accessors = property.Accessors!;
        string initializer = property.Initializer is null ? string.Empty : $" = {EmitExpression(property.Initializer, property.Type)};";
        static string AccessorHead(PropertyAccessor accessor)
            => (accessor.Modifiers.Count == 0 ? string.Empty : string.Join(" ", accessor.Modifiers) + " ") + accessor.Kind;

        if (accessors.All(accessor => accessor.Body is null))
        {
            _writer.WriteLine($"{signature} {{ {string.Join(" ", accessors.Select(accessor => AccessorHead(accessor) + ";"))} }}{initializer}");
            return;
        }

        _writer.WriteLine(signature);
        _writer.WriteLine("{");
        _writer.Indent();
        foreach (PropertyAccessor accessor in accessors)
        {
            if (accessor.Body is null)
            {
                _writer.WriteLine(AccessorHead(accessor) + ";");
                continue;
            }

            bool isGetter = accessor.Kind == "get";
            _writer.WriteLine(AccessorHead(accessor));
            _writer.WriteLine("{");
            _writer.Indent();
            WithReturnType(isGetter ? property.Type : null, () =>
            {
                switch (accessor.Body)
                {
                    case BlockMethodBody block:
                        EmitBlockContents(block.Block, isVoidLike: !isGetter);
                        break;
                    case ExpressionMethodBody expression when isGetter:
                        EmitStatement(new ReturnStatement(expression.Expression));
                        break;
                    case ExpressionMethodBody expression:
                        EmitStatement(new ExpressionStatement(expression.Expression, false));
                        break;
                }
            });
            _writer.Unindent();
            _writer.WriteLine("}");
        }

        _writer.Unindent();
        _writer.WriteLine("}" + initializer);
    }

    private void EmitPropertyBody(string signature, MethodBody body)
    {
        switch (body)
        {
            case ExpressionMethodBody expressionBody:
                if (!TryEmitHoistedExpressionBody(signature, expressionBody.Expression, isVoidLike: false, isProperty: true))
                {
                    _writer.WriteLine($"{signature} => {EmitExpression(expressionBody.Expression, CurrentReturnType)};");
                }
                break;
            case BlockMethodBody blockBody:
                _writer.WriteLine(signature);
                _writer.WriteLine("{");
                _writer.Indent();
                _writer.WriteLine("get");
                _writer.WriteLine("{");
                _writer.Indent();
                EmitBlockContents(blockBody.Block, isVoidLike: false);
                _writer.Unindent();
                _writer.WriteLine("}");
                _writer.Unindent();
                _writer.WriteLine("}");
                break;
        }
    }

    private void EmitOperatorMember(OperatorMember @operator)
    {
        // C# requires `public static` on every operator (CS0558), whatever the declaration wrote.
        List<string> modifiers = [.. @operator.Modifiers.Where(modifier => modifier is not ("public" or "private" or "protected" or "internal" or "static"))];
        modifiers.InsertRange(0, ["public", "static"]);

        string signature = $"{string.Join(" ", modifiers)} {EmitType(@operator.ReturnType)} operator {@operator.OperatorTokenText}({string.Join(", ", @operator.Parameters.Select(EmitParameter))})";
        WithReturnType(@operator.ReturnType, () => EmitMethodLike(signature, @operator.Body, isVoidLike: GetIsVoid(@operator.ReturnType)));
    }

    private void EmitMethodLike(string signature, MethodBody body, bool isVoidLike)
    {
        switch (body)
        {
            case NoMethodBody:
                _writer.WriteLine(signature + ";");
                break;
            case ExpressionMethodBody { Expression: AssignmentExpression { Operator: AssignmentOperator.MinAssign or AssignmentOperator.MaxAssign } conditional }:
                // `void Relax(int v) => best >=> v`: a conditional assignment is a statement, so the body is a block.
                EmitMethodLike(signature, new BlockMethodBody(new BlockStatement(Immutable.List<Statement>(new ExpressionStatement(conditional, false)))), isVoidLike);
                break;
            case ExpressionMethodBody expressionBody:
                if (!TryEmitHoistedExpressionBody(signature, expressionBody.Expression, isVoidLike, isProperty: false))

                {
                    _writer.WriteLine($"{signature} => {(isVoidLike ? EmitExpression(expressionBody.Expression) : EmitExpression(expressionBody.Expression, CurrentReturnType))};");
                }
                break;
            case BlockMethodBody blockBody:
                _writer.WriteLine(signature);
                _writer.WriteLine("{");
                _writer.Indent();
                if (isVoidLike)
                {
                    EmitBlockContents(blockBody.Block, isVoidLike: true);
                }
                else
                {
                    EmitValueAwareBlockContents(blockBody.Block);
                }
                _writer.Unindent();
                _writer.WriteLine("}");
                break;
        }
    }

    // The body of a function that returns a value: its tail statement returns (spec §10.5).
    private void EmitValueAwareBlockContents(BlockStatement block)
    {
        for (int i = 0; i < block.Statements.Count - 1; i++)
        {
            EmitStatement(block.Statements[i]);
        }

        if (block.Statements.Count > 0)
        {
            EmitTailStatement(block.Statements[^1]);
        }
    }

    // Tail position: the last statement of the body, of a nested block in tail position, and each branch of an
    // `if` with `else` in tail position. Loops and `try` do not propagate it.
    private void EmitTailStatement(Statement statement)
    {
        switch (statement)
        {
            case ExpressionStatement expressionStatement when IsTailReturnEligible(expressionStatement.Expression):
                EmitStatement(new ReturnStatement(expressionStatement.Expression));
                return;
            case BlockStatement block:
                _writer.WriteLine("{");
                _writer.Indent();
                EmitValueAwareBlockContents(block);
                _writer.Unindent();
                _writer.WriteLine("}");
                return;
            case IfStatement { ElseBranch: not null } ifStatement:
                EmitStatementWithHoisting(ifStatement.Condition, null, () => EmitTailIf(ifStatement, isElseIf: false));
                return;
            default:
                EmitStatement(statement);
                return;
        }
    }

    private void EmitTailIf(IfStatement ifStatement, bool isElseIf)
    {
        _writer.WriteLine($"{(isElseIf ? "else if" : "if")} ({EmitExpression(ifStatement.Condition)})");
        EmitTailEmbedded(ifStatement.ThenBranch);
        if (ifStatement.ElseBranch is IfStatement { ElseBranch: not null } elseIf)
        {
            EmitTailIf(elseIf, isElseIf: true);
            return;
        }

        _writer.WriteLine("else");
        EmitTailEmbedded(ifStatement.ElseBranch!);
    }

    private void EmitTailEmbedded(Statement statement)
    {
        if (statement is BlockStatement block)
        {
            EmitTailStatement(block);
            return;
        }

        _writer.WriteLine("{");
        _writer.Indent();
        EmitTailStatement(statement);
        _writer.Unindent();
        _writer.WriteLine("}");
    }

    private void EmitFunction(FunctionDeclaration function, bool includeAccessibility, bool isStatic)
    {
        string parameters = string.Join(", ", function.Parameters.Select(EmitParameter));
        string prefix = includeAccessibility ? "public " : string.Empty;
        if (isStatic)
        {
            prefix += "static ";
        }

        _writer.WriteLine($"{prefix}{EmitType(function.ReturnType)} {EscapeName(function.Name)}{function.TypeParameterText}({parameters}){(function.ConstraintText is null ? string.Empty : " " + function.ConstraintText)}");
        _writer.WriteLine("{");
        _writer.Indent();
        WithReturnType(function.ReturnType, () =>
        {
            if (GetIsVoid(function.ReturnType))
            {
                EmitBlockContents(function.Body, isVoidLike: true);
            }
            else
            {
                EmitValueAwareBlockContents(function.Body);
            }
        });
        _writer.Unindent();
        _writer.WriteLine("}");
    }

    // The generated class and its `Run` body must not clash with names the program declares: a member named like
    // its enclosing class is CS0542 (e.g. `void main()` in `main.pscp`), and a user `Run()` would be CS0111.
    private void ChooseGeneratedMemberNames()
    {
        bool IsTaken(string name)
            => _declaredValueNames.Contains(name) || _declaredTypeNames.Contains(name);

        string className = _options.ClassName;
        while (IsTaken(className) || className is "Main")
        {
            className += "Program";
        }

        _className = PscpIntrinsicCatalog.CSharpReservedKeywords.Contains(className) ? "@" + className : className;

        _runMethodName = "Run";
        while (IsTaken(_runMethodName) || _runMethodName == className)
        {
            _runMethodName = "__Pscp" + _runMethodName;
        }
    }

    // Most online judges already give the main thread a generous stack, so `Run()` is called directly. With
    // `LargeStack` (`--large-stack`) the body runs on a 256 MB thread instead, for environments with the default
    // 1 MB (Windows) / 8 MB (Linux) main-thread stack and deep recursion.
    private const int ProgramThreadStackSize = 256 * 1024 * 1024;

    private void EmitMain(IReadOnlyList<Statement> statements)
    {
        _writer.WriteLine("public static void Main()");
        _writer.WriteLine("{");
        _writer.Indent();
        if (_options.LargeStack)
        {
            _writer.WriteLine($"System.Threading.Thread __pscpThread = new({_runMethodName}, {ProgramThreadStackSize});");
            _writer.WriteLine("__pscpThread.Start();");
            _writer.WriteLine("__pscpThread.Join();");
        }
        else
        {
            _writer.WriteLine($"{_runMethodName}();");
        }

        if (_emitStdout)
        {
            _writer.WriteLine("__pscp_stdout.flush();");
        }
        _writer.Unindent();
        _writer.WriteLine("}");
        _writer.WriteLine();
        _writer.WriteLine($"private static void {_runMethodName}()");
        _writer.WriteLine("{");
        _writer.Indent();
        EmitTopLevelBlockContents(new BlockStatement(statements));
        _writer.Unindent();
        _writer.WriteLine("}");
    }

    private void EmitTopLevelBlockContents(BlockStatement block)
    {
        foreach (Statement statement in block.Statements)
        {
            if (statement is DeclarationStatement constant && (_typeVisibleConstants.Contains(constant) || _hoistedConstants.Contains(constant)))
            {
                continue;
            }

            if (statement is DeclarationStatement declaration && _hoistedGlobalDeclarations.Contains(declaration))
            {
                EmitHoistedDeclarationInitialization(declaration);
            }
            else
            {
                EmitStatement(statement);
            }
        }
    }

    private void EmitBlockContents(BlockStatement block, bool isVoidLike)
    {
        if (!isVoidLike)
        {
            EmitValueAwareBlockContents(block);
            return;
        }

        foreach (Statement statement in block.Statements)
        {
            EmitStatement(statement);
        }
    }

    private void EmitStatement(Statement statement)
    {
        switch (statement)
        {
            case BlockStatement block:
                _writer.WriteLine("{");
                _writer.Indent();
                EmitBlockContents(block, isVoidLike: true);
                _writer.Unindent();
                _writer.WriteLine("}");
                break;
            case DeclarationStatement declaration:
                EmitStatementWithHoisting(
                    declaration.IsInputShorthand || declaration.Targets.Count != 1 ? null : declaration.Initializer,
                    declaration.ExplicitType,
                    () => EmitDeclaration(declaration, isField: false, modifiers: null));
                break;
            case ExpressionStatement expressionStatement:
                (Expression? hoistRoot, TypeSyntax? hoistHint) = GetExpressionStatementHoistRoot(expressionStatement.Expression);
                EmitStatementWithHoisting(
                    hoistRoot,
                    hoistHint,
                    () => _writer.WriteLine($"{EmitStatementExpression(expressionStatement.Expression)};"));
                break;
            case AssignmentStatement assignment:
                EmitAssignment(assignment);
                break;
            case OutputStatement output:
                EmitStatementWithHoisting(output.Expression, null, () =>
                {
                    if (!TryEmitLoweredOutput(output))
                    {
                        _writer.WriteLine(EmitOutputInvocation(output.Kind, output.Expression));
                    }
                });
                break;
            case IfStatement ifStatement:
                EmitStatementWithHoisting(ifStatement.Condition, null, () => EmitIfStatement(ifStatement));
                break;
            case WhileStatement whileStatement:
                _writer.WriteLine($"while ({EmitExpression(whileStatement.Condition)})");
                EmitEmbeddedStatement(whileStatement.Body);
                break;
            case ForInStatement forIn:
                EmitForInStatement(forIn);
                break;
            case CStyleForStatement cStyleFor:
                _writer.WriteLine($"for ({cStyleFor.HeaderText})");
                EmitEmbeddedStatement(cStyleFor.Body);
                break;
            case FastForStatement fastFor:
                EmitFastForStatement(fastFor);
                break;
            case ReturnStatement returnStatement:
                EmitStatementWithHoisting(returnStatement.Expression, CurrentReturnType, () => _writer.WriteLine(returnStatement.Expression is null
                    ? "return;"
                    : $"return {EmitExpression(returnStatement.Expression, CurrentReturnType)};"));
                break;
            case BreakStatement:
                _writer.WriteLine("break;");
                break;
            case ContinueStatement:
                _writer.WriteLine("continue;");
                break;
            case LocalFunctionStatement localFunction:
                EmitFunction(localFunction.Function, includeAccessibility: false, isStatic: false);
                break;
            case TryStatement tryStatement:
                EmitTryStatement(tryStatement);
                break;
            case ThrowStatement throwStatement:
                EmitStatementWithHoisting(throwStatement.Expression, null, () => _writer.WriteLine(throwStatement.Expression is null
                    ? "throw;"
                    : $"throw {EmitExpression(throwStatement.Expression)};"));
                break;
        }
    }

    // `try`/`catch`/`finally` pass through (spec §12); catch filters are PSCP expressions.
    private void EmitTryStatement(TryStatement tryStatement)
    {
        _writer.WriteLine("try");
        EmitEmbeddedStatement(tryStatement.Body);
        foreach (CatchClause catchClause in tryStatement.Catches)
        {
            _writer.WriteLine(EmitCatchHeader(catchClause));
            EmitEmbeddedStatement(catchClause.Body);
        }

        if (tryStatement.Finally is not null)
        {
            _writer.WriteLine("finally");
            EmitEmbeddedStatement(tryStatement.Finally);
        }
    }

    private string EmitCatchHeader(CatchClause catchClause)
    {
        string header = catchClause.Type is null
            ? "catch"
            : $"catch ({EmitType(catchClause.Type)}{(catchClause.Name is null ? string.Empty : " " + EscapeName(catchClause.Name))})";
        return catchClause.Filter is null ? header : $"{header} when ({EmitExpression(catchClause.Filter)})";
    }

    private void EmitEmbeddedStatement(Statement statement)
    {
        if (statement is BlockStatement block)
        {
            EmitStatement(block);
            return;
        }

        _writer.WriteLine("{");
        _writer.Indent();
        EmitStatement(statement);
        _writer.Unindent();
        _writer.WriteLine("}");
    }

    private void EmitDeclaration(DeclarationStatement declaration, bool isField, IReadOnlyList<string>? modifiers)
    {
        if (declaration.IsInputShorthand)
        {
            if (isField)
            {
                _writer.WriteLine("// input shorthand is not supported for fields");
            }
            else
            {
                EmitInputDeclaration(declaration);
            }
            return;
        }

        if (isField)
        {
            EmitFieldDeclaration(modifiers ?? [], declaration);
            return;
        }

        if (TryEmitAmbiguousCallLikeDeclaration(declaration))
        {
            return;
        }

        if (declaration.Targets.Count == 1 && declaration.Targets[0] is TupleTarget tupleTarget)
        {
            string initializer = declaration.Initializer is null ? "default!" : EmitExpression(declaration.Initializer, declaration.ExplicitType);
            // `(long x, string? s) = e` keeps its element types (spec §9.5); only an untyped pattern uses `var`.
            if (declaration.ExplicitType is not null
                && NormalizeSizedTypeOrNull(declaration.ExplicitType) is TupleTypeSyntax tupleType
                && tupleType.Elements.Count == tupleTarget.Elements.Count)
            {
                _writer.WriteLine($"{EmitTypedBindingPattern(tupleTarget, tupleType)} = {initializer};");
                return;
            }

            _writer.WriteLine($"var {EmitBindingPattern(tupleTarget)} = {initializer};");
            return;
        }

        if (declaration.Targets.Count > 1)
        {
            EmitMultiDeclaration(declaration);
            return;
        }

        BindingTarget target = declaration.Targets[0];
        if (target is DiscardTarget)
        {
            if (declaration.Initializer is not null)
            {
                _writer.WriteLine($"_ = {EmitExpression(declaration.Initializer, declaration.ExplicitType)};");
            }

            return;
        }

        string name = EmitBindingPattern(target);
        if (declaration.ExplicitType is SizedArrayTypeSyntax sizedType && declaration.Initializer is null)
        {
            EmitSizedArrayDeclaration(name, sizedType);
            return;
        }

        if (declaration.Initializer is not null
            && TryEmitLoweredDeclarationInitializer(declaration, name))
        {
            return;
        }

        if (TryEmitConstDeclaration(declaration, name))
        {
            return;
        }

        string typeText = declaration.ExplicitType is null ? "var" : EmitType(NormalizeSizedType(declaration.ExplicitType));
        string initializerText = declaration.Initializer is null
            ? EmitImplicitInitializer(declaration.ExplicitType)
            : EmitExpression(declaration.Initializer, declaration.ExplicitType);
        _writer.WriteLine($"{typeText} {name} = {initializerText};");
    }

    private bool TryEmitConstDeclaration(DeclarationStatement declaration, string name)
    {
        if (!TryGetConstDeclaration(declaration, out string? typeText, out string? initializerText))
        {
            return false;
        }

        _writer.WriteLine($"const {typeText} {name} = {initializerText};");
        RegisterConst(name, typeText!, declaration.Initializer!);
        return true;
    }

    private void RegisterConst(string name, string typeText, Expression initializer)
    {
        _constNames.Add(name);
        if (typeText is "int" or "long"
            && !(TryEvaluateConst(typeText, initializer, out long value) && value is not (int.MinValue or long.MinValue)))
        {
            _minimumConstNames.Add(name);
        }
    }

    private static bool TryEvaluateConst(string typeText, Expression initializer, out long value)
    {
        bool evaluated = PscpSyntaxFacts.TryEvaluateIntegerConstant(initializer, out value);
        if (typeText == "int")
        {
            value = unchecked((int)value);
        }

        return evaluated;
    }

    // Whether an immutable declaration can be a C# `const`, with the type and the value to write.
    private bool TryGetConstDeclaration(DeclarationStatement declaration, out string? typeText, out string? initializerText)
    {
        typeText = null;
        initializerText = null;
        if (declaration.Mutability != MutabilityKind.Immutable
            || declaration.Initializer is null
            || declaration.Targets.Count != 1
            || declaration.Targets[0] is not NameTarget nameTarget
            || _semantic?.IsReassignedImmutable(nameTarget) == true)
        {
            return false;
        }

        if (!TryGetConstInitializer(declaration.Initializer, out initializerText, out string? literalType)
            || literalType is null)
        {
            return false;
        }

        TypeSyntax? effectiveType = NormalizeSizedTypeOrNull(declaration.ExplicitType)
            ?? NormalizeSizedTypeOrNull(_semantic?.GetExpressionType(declaration.Initializer));
        typeText = effectiveType is null ? literalType : TryGetConstTypeText(effectiveType);
        return typeText is not null && IsConstInitializerCompatible(typeText, literalType);
    }

    private bool TryGetConstInitializer(Expression expression, out string? initializerText, out string? literalType)
    {
        // A constant expression over literals (`1L << 20`, `2 * 5`) keeps its C# form; its type is the analyzed
        // type. Arithmetic wraps like at run time (spec §8.1), so it is written in an `unchecked` context.
        if (expression is BinaryExpression && PscpSyntaxFacts.IsConstantExpression(expression)
            && _semantic?.GetExpressionType(expression) is NamedTypeSyntax { TypeArguments.Count: 0 } constantType
            && TryGetConstTypeText(constantType) is string constantTypeText)
        {
            if (constantTypeText is "string" or "bool")
            {
                initializerText = EmitExpression(expression);
            }
            else
            {
                _uncheckedDepth++;
                try
                {
                    initializerText = $"unchecked({EmitExpression(expression)})";
                }
                finally
                {
                    _uncheckedDepth--;
                }
            }

            literalType = constantTypeText;
            return true;
        }

        if (expression is LiteralExpression literal)
        {
            return TryGetLiteralConstInitializer(literal, prefix: null, out initializerText, out literalType);
        }

        if (expression is UnaryExpression { Operator: UnaryOperator.Plus or UnaryOperator.Negate, Operand: LiteralExpression numericLiteral }
            && numericLiteral.Kind is LiteralKind.Integer or LiteralKind.Float)
        {
            string prefix = expression is UnaryExpression { Operator: UnaryOperator.Negate } ? "-" : "+";
            return TryGetLiteralConstInitializer(numericLiteral, prefix, out initializerText, out literalType);
        }

        initializerText = null;
        literalType = null;
        return false;
    }

    private static bool TryGetLiteralConstInitializer(
        LiteralExpression literal,
        string? prefix,
        out string? initializerText,
        out string? literalType)
    {
        literalType = literal.Kind switch
        {
            LiteralKind.Integer => PscpNumericLiterals.GetTypeName(literal.RawText, isFloat: false),
            LiteralKind.Float => PscpNumericLiterals.GetTypeName(literal.RawText, isFloat: true),
            LiteralKind.String => "string",
            LiteralKind.Char => "char",
            LiteralKind.True or LiteralKind.False => "bool",
            _ => null,
        };

        if (literalType is null)
        {
            initializerText = null;
            return false;
        }

        initializerText = prefix is null ? literal.RawText : prefix + literal.RawText;
        return true;
    }

    private static string? TryGetConstTypeText(TypeSyntax type)
        => type is NamedTypeSyntax { TypeArguments.Count: 0 } named
            && named.Name is "int" or "long" or "double" or "decimal" or "bool" or "char" or "string"
                ? named.Name
                : null;

    private static bool IsConstInitializerCompatible(string typeText, string literalType)
        => typeText == literalType
            || literalType == "int" && typeText is "long" or "double" or "decimal";

    private void CollectDeclaredTypeNames(IReadOnlyList<TypeDeclaration> types)
    {
        foreach (TypeDeclaration type in types)
        {
            _declaredTypeNames.Add(type.Name);
            CollectDeclaredTypeNames(type.Members.OfType<NestedTypeMember>().Select(member => member.Declaration).ToArray());
        }
    }

    private void CollectDeclaredValueNames(PscpProgram program)
    {
        foreach (FunctionDeclaration function in program.Functions)
        {
            _declaredValueNames.Add(function.Name);
            CollectDeclaredValueNames(function.Parameters);
            CollectDeclaredValueNames(function.Body);
        }

        foreach (Statement statement in program.GlobalStatements)
        {
            CollectDeclaredValueNames(statement);
        }

        foreach (TypeDeclaration type in program.Types)
        {
            CollectDeclaredValueNames(type);
        }
    }

    private void CollectDeclaredValueNames(TypeDeclaration type)
    {
        foreach (TypeMember member in type.Members)
        {
            switch (member)
            {
                case FieldMember field:
                    CollectDeclaredValueNames(field.Declaration.Targets);
                    break;
                case PropertyMember property:
                    _declaredValueNames.Add(property.Name);
                    CollectDeclaredValueNames(property.Body);
                    if (property.IndexerParameters is not null)
                    {
                        CollectDeclaredValueNames(property.IndexerParameters);
                    }

                    foreach (PropertyAccessor accessor in property.Accessors ?? [])
                    {
                        if (accessor.Body is not null)
                        {
                            CollectDeclaredValueNames(accessor.Body);
                        }
                    }

                    break;
                case MethodMember method:
                    _declaredValueNames.Add(method.Name);
                    CollectDeclaredValueNames(method.Parameters);
                    CollectDeclaredValueNames(method.Body);
                    break;
                case OperatorMember @operator:
                    CollectDeclaredValueNames(@operator.Parameters);
                    CollectDeclaredValueNames(@operator.Body);
                    break;
                case NestedTypeMember nested:
                    CollectDeclaredValueNames(nested.Declaration);
                    break;
            }
        }
    }

    private void CollectDeclaredValueNames(MethodBody body)
    {
        if (body is BlockMethodBody block)
        {
            CollectDeclaredValueNames(block.Block);
        }
    }

    private void CollectDeclaredValueNames(BlockStatement block)
    {
        foreach (Statement statement in block.Statements)
        {
            CollectDeclaredValueNames(statement);
        }
    }

    private void CollectDeclaredValueNames(Statement statement)
    {
        switch (statement)
        {
            case BlockStatement block:
                CollectDeclaredValueNames(block);
                break;
            case DeclarationStatement declaration:
                CollectDeclaredValueNames(declaration.Targets);
                break;
            case IfStatement ifStatement:
                CollectDeclaredValueNames(ifStatement.ThenBranch);
                if (ifStatement.ElseBranch is not null)
                {
                    CollectDeclaredValueNames(ifStatement.ElseBranch);
                }
                break;
            case WhileStatement whileStatement:
                CollectDeclaredValueNames(whileStatement.Body);
                break;
            case ForInStatement forIn:
                CollectDeclaredValueNames(forIn.Body);
                break;
            case FastForStatement fastFor:
                CollectDeclaredValueNames(fastFor.Body);
                break;
            case CStyleForStatement cStyleFor:
                CollectDeclaredValueNames(cStyleFor.Body);
                break;
            case LocalFunctionStatement localFunction:
                _declaredValueNames.Add(localFunction.Function.Name);
                CollectDeclaredValueNames(localFunction.Function.Parameters);
                CollectDeclaredValueNames(localFunction.Function.Body);
                break;
        }
    }

    private void CollectDeclaredValueNames(IEnumerable<ParameterSyntax> parameters)
    {
        foreach (ParameterSyntax parameter in parameters)
        {
            CollectDeclaredValueNames(parameter.Target);
        }
    }

    private void CollectDeclaredValueNames(IEnumerable<BindingTarget> targets)
    {
        foreach (BindingTarget target in targets)
        {
            CollectDeclaredValueNames(target);
        }
    }

    private void CollectDeclaredValueNames(BindingTarget target)
    {
        switch (target)
        {
            case NameTarget nameTarget:
                _declaredValueNames.Add(nameTarget.Name);
                break;
            case TupleTarget tupleTarget:
                foreach (BindingTarget element in tupleTarget.Elements)
                {
                    CollectDeclaredValueNames(element);
                }
                break;
        }
    }

    private void CollectDeclaredTypeShapes(IReadOnlyList<TypeDeclaration> types, string? containerName)
    {
        foreach (TypeDeclaration type in types)
        {
            string fullName = string.IsNullOrWhiteSpace(containerName)
                ? type.Name
                : containerName + "." + type.Name;
            DeclaredTypeShape shape = CreateDeclaredTypeShape(type);
            _declaredTypeShapes[fullName] = shape;
            _declaredTypeShapes.TryAdd(type.Name, shape);
            CollectDeclaredTypeShapes(type.Members.OfType<NestedTypeMember>().Select(member => member.Declaration).ToArray(), fullName);
        }
    }

    private DeclaredTypeShape CreateDeclaredTypeShape(TypeDeclaration declaration)
    {
        List<DeclaredFieldShape> fields = [];
        foreach (FieldMember field in declaration.Members.OfType<FieldMember>())
        {
            if (!TryGetFieldEntries(field.Declaration, out IReadOnlyList<(string Name, TypeSyntax Type, Expression? Initializer)>? entries))
            {
                continue;
            }

            foreach ((string name, TypeSyntax type, _) in entries!)
            {
                fields.Add(new DeclaredFieldShape(name, type));
            }
        }

        List<ConstructorShape> constructors = [];
        if (TryCountHeaderParameters(declaration.HeaderText, out int headerParameterCount))
        {
            constructors.Add(new ConstructorShape(headerParameterCount));
        }

        foreach (MethodMember constructor in declaration.Members.OfType<MethodMember>().Where(member => member.IsConstructor))
        {
            constructors.Add(new ConstructorShape(constructor.Parameters.Count));
        }

        return new DeclaredTypeShape(
            declaration.Name,
            IsValueTypeDeclaration(declaration.HeaderText),
            fields,
            constructors);
    }

    private static bool TryCountHeaderParameters(string headerText, out int parameterCount)
    {
        parameterCount = 0;
        int openParen = headerText.IndexOf('(');
        int closeParen = headerText.LastIndexOf(')');
        if (openParen < 0 || closeParen <= openParen)
        {
            return false;
        }

        string parameterText = headerText[(openParen + 1)..closeParen].Trim();
        if (parameterText.Length == 0)
        {
            return true;
        }

        int depth = 0;
        parameterCount = 1;
        foreach (char ch in parameterText)
        {
            switch (ch)
            {
                case '<':
                case '(':
                case '[':
                case '{':
                    depth++;
                    break;
                case '>':
                case ')':
                case ']':
                case '}':
                    if (depth > 0)
                    {
                        depth--;
                    }
                    break;
                case ',' when depth == 0:
                    parameterCount++;
                    break;
            }
        }

        return true;
    }

    private static bool IsValueTypeDeclaration(string headerText)
    {
        string normalized = headerText.TrimStart();
        return normalized.StartsWith("struct ", StringComparison.Ordinal)
            || normalized.StartsWith("readonly struct ", StringComparison.Ordinal)
            || normalized.StartsWith("record struct ", StringComparison.Ordinal)
            || normalized.StartsWith("readonly record struct ", StringComparison.Ordinal);
    }

    private bool TryGetDeclaredTypeShape(TypeSyntax? type, out DeclaredTypeShape? shape)
    {
        shape = null;
        if (UnwrapNullableType(type) is not NamedTypeSyntax named)
        {
            return false;
        }

        if (_declaredTypeShapes.TryGetValue(named.Name, out shape))
        {
            return true;
        }

        if (_declaredTypeShapes.TryGetValue(PscpIntrinsicCatalog.StripGenericSuffix(named.Name), out shape))
        {
            return true;
        }

        return false;
    }

    private string EmitStatementExpression(Expression expression)
        => TryGetStatementExpression(expression, out string? emitted)
            ? emitted!
            : $"_ = {EmitExpression(expression)}";

    private bool TryGetStatementExpression(Expression expression, out string? emitted)
    {
        switch (expression)
        {
            case CallExpression:
            case NewExpression:
            case NewArrayExpression:
                emitted = EmitExpression(expression);
                return true;
            case AssignmentExpression assignmentExpression:
                emitted = EmitStatementAssignmentExpression(assignmentExpression);
                return true;
            case PrefixExpression prefix when !TryEmitKnownDataStructurePop(prefix.Operand, out _):
                emitted = EmitScalarPrefixStatementExpression(prefix);
                return true;
            case PrefixExpression prefix:
                emitted = EmitPrefixExpression(prefix);
                return true;
            case PostfixExpression postfix:
                emitted = EmitPostfixStatementExpression(postfix);
                return true;
            case IfExpression ifExpression:
                // `if c then a() else b()` in statement position is control flow, not a value; a C# conditional
                // expression would reject void branches and branches of unrelated types.
                emitted = EmitIfExpressionAsStatement(ifExpression);
                return true;
            default:
                emitted = null;
                return false;
        }
    }

    // Produces `if (c) a(); else b()` without the final semicolon, which the caller appends.
    private string EmitIfExpressionAsStatement(IfExpression ifExpression)
    {
        string thenBranch = EmitStatementExpression(ifExpression.ThenExpression);
        // A nested `if` or a conditional assignment (itself an `if`) would take the `else`.
        if (ifExpression.ThenExpression is IfExpression or AssignmentExpression { Operator: AssignmentOperator.MinAssign or AssignmentOperator.MaxAssign })
        {
            thenBranch = $"{{ {thenBranch}; }}";

        }
        else
        {
            thenBranch += ";";
        }

        return $"if ({EmitExpression(ifExpression.Condition)}) {thenBranch} else {EmitStatementExpression(ifExpression.ElseExpression)}";
    }

    private string EmitScalarPrefixStatementExpression(PrefixExpression prefix)
        => prefix.Operator == PostfixOperator.Increment
            ? $"++{EmitExpression(prefix.Operand)}"
            : $"--{EmitExpression(prefix.Operand)}";

    private bool TryEmitAmbiguousCallLikeDeclaration(DeclarationStatement declaration)
    {
        if (declaration.IsInputShorthand
            || declaration.Initializer is not null
            || declaration.Targets.Count != 1
            || declaration.Targets[0] is not NameTarget nameTarget
            || declaration.ExplicitType is not NamedTypeSyntax named
            || named.TypeArguments.Count != 0
            || named.Name.Contains('.', StringComparison.Ordinal)
            || PscpIntrinsicCatalog.BuiltinTypes.Contains(named.Name)
            || _declaredTypeNames.Contains(named.Name))
        {
            return false;
        }

        _writer.WriteLine($"{named.Name}({nameTarget.Name});");
        return true;
    }

    // Spec §28.2 and §9.6: an immutable field is `const` when its initializer is a compile-time constant,
    // `static readonly` or `readonly` otherwise, unless it is assigned outside a constructor. A known
    // auto-constructible field is created empty, and a sized array field is allocated.
    private void EmitFieldDeclaration(IReadOnlyList<string> modifiers, DeclarationStatement declaration)
    {
        if (!TryGetFieldEntries(declaration, out IReadOnlyList<(string Name, TypeSyntax Type, Expression? Initializer)>? entries))
        {
            _writer.WriteLine($"// unsupported field declaration");
            return;
        }

        string typeName = _currentTypeStack.Count > 0 ? _currentTypeStack.Peek().Name : string.Empty;
        bool isStatic = modifiers.Contains("static", StringComparer.Ordinal);
        foreach ((string fieldName, TypeSyntax fieldType, Expression? fieldInitializer) in entries!)
        {
            TypeSyntax emittedType = NormalizeSizedType(fieldType);
            string typeText = EmitType(emittedType);
            bool immutable = declaration.Mutability == MutabilityKind.Immutable
                && _semantic?.MutatedImmutableFields.Contains(typeName + "." + fieldName) != true
                && !modifiers.Contains("const", StringComparer.Ordinal)
                && !modifiers.Contains("readonly", StringComparer.Ordinal);

            string? initializer = fieldInitializer is null
                ? declaration.ExplicitType switch
                {
                    SizedArrayTypeSyntax sized => EmitSizedArrayCreationExpression(sized),
                    NamedTypeSyntax named when IsKnownAutoConstructType(named) => EmitAutoConstruction(named, targetTyped: true),
                    _ => null,
                }
                : null;

            if (immutable
                && fieldInitializer is not null
                && TryGetConstInitializer(fieldInitializer, out string? constText, out string? constType)
                && TryGetConstTypeText(emittedType) is string fieldConstType
                && IsConstInitializerCompatible(fieldConstType, constType!))
            {
                List<string> constModifiers = [.. modifiers.Where(modifier => modifier != "static")];
                _writer.WriteLine($"{FormatMemberModifiers(constModifiers)}const {typeText} {fieldName} = {constText};");
                continue;
            }

            List<string> fieldModifiers = [.. modifiers];
            if (immutable)
            {
                fieldModifiers.Add("readonly");
            }

            initializer ??= fieldInitializer is null ? null : EmitExpression(fieldInitializer, emittedType);
            _writer.WriteLine(initializer is null
                ? $"{FormatMemberModifiers(fieldModifiers)}{typeText} {fieldName};"
                : $"{FormatMemberModifiers(fieldModifiers)}{typeText} {fieldName} = {initializer};");
        }
    }

    // Spec §3.2: a name that is a C# keyword but not a PSCP keyword (`checked`, `event`, `object`) is written with
    // `@` in the generated C#. `@checked` and `checked` name the same identifier, so the user's name is kept.
    private static string EscapeName(string name)
        => name is not ("this" or "base") && PscpIntrinsicCatalog.CSharpReservedKeywords.Contains(name) ? "@" + name : name;

    // A member name, possibly qualified by an interface (`IFoo.Bar`, `IComparable<Job>.CompareTo`) or carrying
    // type parameters (`Map<U>`): only the simple name is escaped.
    private static string EscapeMemberName(string name)
    {
        int depth = 0;
        int simpleStart = 0;
        int simpleEnd = name.Length;
        for (int i = 0; i < name.Length; i++)
        {
            switch (name[i])
            {
                case '<':
                    if (depth == 0)
                    {
                        simpleEnd = i;
                    }

                    depth++;
                    break;
                case '>':
                    depth--;
                    break;
                case '.' when depth == 0:
                    simpleStart = i + 1;
                    simpleEnd = name.Length;
                    break;
            }
        }

        return name[..simpleStart] + EscapeName(name[simpleStart..simpleEnd]) + name[simpleEnd..];
    }

    // Spec §28.2: a member without an access modifier is `public`.
    private static string FormatMemberModifiers(IReadOnlyList<string> modifiers)
    {
        bool hasAccess = modifiers.Any(modifier => modifier is "public" or "private" or "protected" or "internal" or "file");
        IEnumerable<string> all = hasAccess ? modifiers : modifiers.Prepend("public");
        return string.Join(" ", all) + " ";
    }

    private bool TryGetFieldEntries(DeclarationStatement declaration, out IReadOnlyList<(string Name, TypeSyntax Type, Expression? Initializer)>? entries)
    {
        List<(string Name, TypeSyntax Type, Expression? Initializer)> result = [];
        entries = result;
        TypeSyntax? normalizedType = GetDeclarationEmissionType(declaration);
        if (normalizedType is null)
        {
            return false;
        }
        if (declaration.Targets.Count == 1)
        {
            if (declaration.Targets[0] is NameTarget nameTarget)
            {
                result.Add((EscapeName(nameTarget.Name), normalizedType, declaration.Initializer));
                return true;
            }

            if (declaration.Targets[0] is TupleTarget tupleTarget && normalizedType is TupleTypeSyntax tupleType)
            {
                for (int i = 0; i < tupleTarget.Elements.Count && i < tupleType.Elements.Count; i++)
                {
                    if (tupleTarget.Elements[i] is NameTarget elementName)
                    {
                        Expression? elementInitializer = declaration.Initializer is TupleExpression tupleInitializer && i < tupleInitializer.Elements.Count
                            ? tupleInitializer.Elements[i]
                            : null;
                        result.Add((EscapeName(elementName.Name), tupleType.Elements[i], elementInitializer));
                    }
                }

                return result.Count > 0;
            }

            return false;
        }

        if (declaration.Initializer is TupleExpression tupleExpression)
        {
            for (int i = 0; i < declaration.Targets.Count; i++)
            {
                if (declaration.Targets[i] is NameTarget nameTarget)
                {
                    TypeSyntax targetType = normalizedType is TupleTypeSyntax tupleType && i < tupleType.Elements.Count
                        ? tupleType.Elements[i]
                        : normalizedType;
                    Expression? initializer = i < tupleExpression.Elements.Count ? tupleExpression.Elements[i] : null;
                    result.Add((EscapeName(nameTarget.Name), targetType, initializer));
                }
            }

            return result.Count > 0;
        }

        foreach (BindingTarget target in declaration.Targets)
        {
            if (target is NameTarget nameTarget)
            {
                result.Add((EscapeName(nameTarget.Name), normalizedType, declaration.Initializer));
            }
        }

        return result.Count > 0;
    }

    private TypeSyntax? GetDeclarationEmissionType(DeclarationStatement declaration)
        => NormalizeSizedTypeOrNull(
            declaration.ExplicitType
            ?? (declaration.Initializer is null ? null : _semantic?.GetExpressionType(declaration.Initializer)));

    private string EmitImplicitInitializer(TypeSyntax? explicitType)
    {
        if (explicitType is NamedTypeSyntax named && IsKnownAutoConstructType(named))
        {
            return EmitAutoConstruction(named, targetTyped: true);
        }

        return "default!";
    }

    private bool TryEmitLoweredDeclarationInitializer(DeclarationStatement declaration, string name)
    {
        if (declaration.Initializer is null)
        {
            return false;
        }

        TypeSyntax? declaredType = NormalizeSizedTypeOrNull(declaration.ExplicitType ?? _semantic?.GetExpressionType(declaration.Initializer));
        if (declaredType is null)
        {
            return false;
        }

        string typeText = EmitType(declaredType);
        return declaration.Initializer switch
        {
            TargetTypedNewArrayExpression targetTypedNewArray => TryEmitLoweredTargetTypedNewArrayDeclaration(name, typeText, declaredType, targetTypedNewArray),
            CollectionExpression collection => TryEmitLoweredCollectionDeclaration(name, typeText, declaredType, collection),
            CallExpression call => TryEmitLoweredCallDeclaration(name, typeText, declaredType, call),
            AggregationExpression aggregation => TryEmitLoweredAggregationDeclaration(name, typeText, declaredType, aggregation),
            _ => false,
        };
    }

    private bool TryEmitLoweredHoistedDeclarationInitialization(DeclarationStatement declaration, string name)
    {
        TypeSyntax? declaredType = NormalizeSizedTypeOrNull(declaration.ExplicitType ?? _semantic?.GetExpressionType(declaration.Initializer!));
        if (declaredType is null)
        {
            return false;
        }

        if (declaration.Initializer is CollectionExpression collection
            && TryEmitLoweredCollectionAssignment(name, EmitType(declaredType), declaredType, collection))
        {
            return true;
        }

        if (declaration.Initializer is not TargetTypedNewArrayExpression targetTypedNewArray)
        {
            return false;
        }

        if (declaredType is not ArrayTypeSyntax arrayType
            || targetTypedNewArray.Dimensions.Count != 1
            || !targetTypedNewArray.AutoConstructElements
            || arrayType.ElementType is not NamedTypeSyntax namedElementType
            || !IsKnownAutoConstructType(namedElementType))
        {
            return false;
        }

        string lengthName = NextTemporary("length");
        string indexName = NextTemporary("i");
        string elementTypeText = EmitType(arrayType.ElementType);
        _writer.WriteLine($"int {lengthName} = {EmitExpression(targetTypedNewArray.Dimensions[0])};");
        _writer.WriteLine($"{name} = {NewArray(elementTypeText, lengthName)};");
        _writer.WriteLine($"for (int {indexName} = 0; {indexName} < {lengthName}; {indexName}++)");
        _writer.WriteLine("{");
        _writer.Indent();
        _writer.WriteLine($"{name}[{indexName}] = {EmitAutoConstruction(namedElementType, targetTyped: false)};");
        _writer.Unindent();
        _writer.WriteLine("}");
        return true;
    }

    private bool TryEmitLoweredCollectionAssignment(string name, string typeText, TypeSyntax declaredType, CollectionExpression collection)
    {
        TypeSyntax? elementType = GetCollectionElementType(declaredType);
        if (elementType is null)
        {
            return false;
        }

        if (declaredType is ArrayTypeSyntax && collection.Elements.Count > 0 && collection.Elements.All(element => element is ExpressionElement))
        {
            string values = string.Join(", ", collection.Elements.Cast<ExpressionElement>().Select(element => EmitExpression(element.Expression, elementType)));
            _writer.WriteLine($"{name} = new {EmitType(elementType)}[] {{ {values} }};");
            return true;
        }

        if (declaredType is not ArrayTypeSyntax || collection.Elements.Count != 1)
        {
            return false;
        }

        switch (collection.Elements[0])
        {
            case RangeElement rangeElement:
            {
                string itemName = NextTemporary("value");
                EmitRangeArrayInitialization(name, typeText, elementType, rangeElement.Range, itemName, null, itemName, declareVariable: false);
                return true;
            }
            case BuilderElement builderElement when builderElement.Source is RangeExpression range:
            {
                string itemName = ChooseBindingName(builderElement.ItemTarget, "item");
                string? indexName = builderElement.IndexTarget is null ? null : ChooseBindingName(builderElement.IndexTarget, "index");
                string valueExpression = EmitLambdaBodyExpression(builderElement.Body, builderElement.IndexTarget, indexName, builderElement.ItemTarget, itemName);
                EmitRangeArrayInitialization(name, typeText, elementType, range, itemName, indexName, valueExpression, declareVariable: false);
                return true;
            }
            default:
                return false;
        }
    }

    private bool TryEmitLoweredTargetTypedNewArrayDeclaration(string name, string typeText, TypeSyntax declaredType, TargetTypedNewArrayExpression targetTypedNewArray)
    {
        if (declaredType is not ArrayTypeSyntax arrayType
            || targetTypedNewArray.Dimensions.Count != 1
            || !targetTypedNewArray.AutoConstructElements
            || arrayType.ElementType is not NamedTypeSyntax namedElementType
            || !IsKnownAutoConstructType(namedElementType))
        {
            return false;
        }

        string lengthName = NextTemporary("length");
        string indexName = NextTemporary("i");
        string elementTypeText = EmitType(arrayType.ElementType);
        _writer.WriteLine($"int {lengthName} = {EmitExpression(targetTypedNewArray.Dimensions[0])};");
        _writer.WriteLine($"{typeText} {name} = {NewArray(elementTypeText, lengthName)};");
        _writer.WriteLine($"for (int {indexName} = 0; {indexName} < {lengthName}; {indexName}++)");
        _writer.WriteLine("{");
        _writer.Indent();
        _writer.WriteLine($"{name}[{indexName}] = {EmitAutoConstruction(namedElementType, targetTyped: false)};");
        _writer.Unindent();
        _writer.WriteLine("}");
        return true;
    }

    private bool TryEmitLoweredCollectionDeclaration(string name, string typeText, TypeSyntax declaredType, CollectionExpression collection)
    {
        TypeSyntax? elementType = GetCollectionElementType(declaredType);
        if (elementType is null)
        {
            return false;
        }

        // `int[] xs = [3, 1, 2]` is a plain array initializer; no intermediate List + ToArray().
        if (declaredType is ArrayTypeSyntax && collection.Elements.All(element => element is ExpressionElement))
        {
            string values = string.Join(", ", collection.Elements.Cast<ExpressionElement>().Select(element => EmitExpression(element.Expression, elementType)));
            _writer.WriteLine($"{typeText} {name} = new {EmitType(elementType)}[] {{ {values} }};");
            return true;
        }

        if (declaredType is ArrayTypeSyntax
            && collection.Elements.Count == 1)
        {
            switch (collection.Elements[0])
            {
                case RangeElement rangeElement:
                {
                    string itemName = NextTemporary("value");
                    EmitRangeArrayInitialization(name, typeText, elementType, rangeElement.Range, itemName, null, itemName);
                    return true;
                }
                case BuilderElement builderElement when builderElement.Source is RangeExpression range:
                {
                    string itemName = ChooseBindingName(builderElement.ItemTarget, "item");
                    string? indexName = builderElement.IndexTarget is null ? null : ChooseBindingName(builderElement.IndexTarget, "index");
                    string valueExpression = EmitLambdaBodyExpression(builderElement.Body, builderElement.IndexTarget, indexName, builderElement.ItemTarget, itemName);
                    EmitRangeArrayInitialization(name, typeText, elementType, range, itemName, indexName, valueExpression);
                    return true;
                }
            }
        }

        if (declaredType is NamedTypeSyntax sequenceTarget && IsSequenceConstructedTarget(sequenceTarget))
        {
            return false;
        }

        bool isList = declaredType is NamedTypeSyntax named && IsListType(named);
        bool isLinkedList = declaredType is NamedTypeSyntax linked && IsLinkedListType(linked);
        string tempCollection = isList || isLinkedList ? name : NextTemporary("items");
        string addCall(string value) => isLinkedList ? $"{tempCollection}.AddLast({value});" : $"{tempCollection}.Add({value});";

        _writer.WriteLine(isLinkedList
            ? $"{typeText} {tempCollection} = new();"
            : isList
                ? $"{typeText} {tempCollection} = new();"
                : $"List<{EmitType(elementType)}> {tempCollection} = new();");

        foreach (CollectionElement element in collection.Elements)
        {
            switch (element)
            {
                case ExpressionElement expressionElement:
                    _writer.WriteLine(addCall(EmitExpression(expressionElement.Expression, elementType)));
                    break;
                case SpreadElement spreadElement:
                {
                    string spreadName = NextTemporary("spread");
                    _writer.WriteLine($"foreach (var {spreadName} in {EmitExpression(spreadElement.Expression)})");
                    _writer.WriteLine("{");
                    _writer.Indent();
                    _writer.WriteLine(addCall(spreadName));
                    _writer.Unindent();
                    _writer.WriteLine("}");
                    break;
                }
                case RangeElement rangeElement:
                {
                    string itemName = NextTemporary("value");
                    _writer.WriteLine(EmitLoopOverSource(rangeElement.Range, itemName, addCall(itemName)));
                    break;
                }
                case BuilderElement builderElement:
                {
                    string itemName = ChooseBindingName(builderElement.ItemTarget, "item");
                    string? indexName = builderElement.IndexTarget is null ? null : ChooseBindingName(builderElement.IndexTarget, "index");
                    string valueExpression = EmitLambdaBodyExpression(builderElement.Body, builderElement.IndexTarget, indexName, builderElement.ItemTarget, itemName);
                    _writer.WriteLine(EmitLoopOverSource(builderElement.Source, itemName, UseValue(valueExpression, addCall), indexName));
                    break;
                }
            }
        }

        if (!isList && !isLinkedList)
        {
            _writer.WriteLine($"{typeText} {name} = {tempCollection}.ToArray();");
        }

        return true;
    }

    private void EmitRangeArrayInitialization(string name, string typeText, TypeSyntax elementType, RangeExpression range, string itemName, string? indexName, string valueExpression, bool declareVariable = true)
    {
        RangePlan plan = PlanRange(range, new ArrayTypeSyntax(elementType, 1));
        EmitRangeArrayFill(plan, name, typeText, EmitType(elementType), itemName, indexName, () => valueExpression, declareVariable);
    }

    private bool TryEmitLoweredCallDeclaration(string name, string typeText, TypeSyntax declaredType, CallExpression call)
    {
        string? intrinsicName = call.Callee switch
        {
            IdentifierExpression identifierExpression => identifierExpression.Name,
            MemberAccessExpression memberAccess when PscpIntrinsicCatalog.IntrinsicCallNames.Contains(PscpIntrinsicCatalog.StripGenericSuffix(memberAccess.MemberName)) => PscpIntrinsicCatalog.StripGenericSuffix(memberAccess.MemberName),
            _ => null,
        };
        Expression? receiver = call.Callee is MemberAccessExpression member ? member.Receiver : null;
        if (intrinsicName is null)
        {
            return false;
        }

        if (_semantic is not null && !_semantic.IsIntrinsicCall(call))
        {
            return false;
        }

        if (intrinsicName == "sum" && TryGetSourceOnlyCall(receiver, call.Arguments, out Expression? sumSource))
        {
            string itemName = sumSource is GeneratorExpression generator ? ChooseBindingName(generator.ItemTarget, "item") : NextTemporary("item");
            _writer.WriteLine($"{typeText} {name} = default;");
            if (sumSource is GeneratorExpression sumGenerator)
            {
                string? indexName = sumGenerator.IndexTarget is null ? null : ChooseBindingName(sumGenerator.IndexTarget, "index");
                string loopBody = TryEmitLambdaBodyValueStatement(
                    sumGenerator.Body,
                    sumGenerator.IndexTarget,
                    indexName,
                    sumGenerator.ItemTarget,
                    itemName,
                    valueExpression => AccumulateStatement(name, valueExpression, declaredType),
                    out string loweredLoopBody)
                    ? loweredLoopBody
                    : AccumulateStatement(name, EmitLambdaBodyExpression(sumGenerator.Body, sumGenerator.IndexTarget, indexName, sumGenerator.ItemTarget, itemName), declaredType);
                _writer.WriteLine(EmitLoopOverSource(sumGenerator.Source, itemName, loopBody, indexName));
            }
            else
            {
                _writer.WriteLine(EmitLoopOverSource(sumSource!, itemName, AccumulateStatement(name, itemName, declaredType)));
            }
            return true;
        }

        if ((intrinsicName == "min" || intrinsicName == "max") && TryGetSourceOnlyCall(receiver, call.Arguments, out Expression? minMaxSource))
        {
            string itemName = minMaxSource is GeneratorExpression generator ? ChooseBindingName(generator.ItemTarget, "item") : NextTemporary("item");
            string hasValueName = NextTemporary("hasValue");
            string valueName = NextTemporary("value");
            _writer.WriteLine($"bool {hasValueName} = false;");
            _writer.WriteLine($"{typeText} {name} = default!;");
            string ValueStatement(string valueExpression)
                => UseValue(valueExpression, value => $"var {valueName} = {value}; if (!{hasValueName} || {EmitPreferredComparison(valueName, name, declaredType, preferLower: intrinsicName == "min")}) {{ {name} = {valueName}; {hasValueName} = true; }}");

            if (minMaxSource is GeneratorExpression minMaxGenerator)
            {
                string? indexName = minMaxGenerator.IndexTarget is null ? null : ChooseBindingName(minMaxGenerator.IndexTarget, "index");
                string loopBody = TryEmitLambdaBodyValueStatement(
                    minMaxGenerator.Body,
                    minMaxGenerator.IndexTarget,
                    indexName,
                    minMaxGenerator.ItemTarget,
                    itemName,
                    ValueStatement,
                    out string loweredLoopBody)
                    ? loweredLoopBody
                    : ValueStatement(EmitLambdaBodyExpression(minMaxGenerator.Body, minMaxGenerator.IndexTarget, indexName, minMaxGenerator.ItemTarget, itemName));
                _writer.WriteLine(EmitLoopOverSource(minMaxGenerator.Source, itemName, loopBody, indexName));
            }
            else
            {
                _writer.WriteLine(EmitLoopOverSource(minMaxSource!, itemName, $"if (!{hasValueName} || {EmitPreferredComparison(itemName, name, declaredType, preferLower: intrinsicName == "min")}) {{ {name} = {itemName}; {hasValueName} = true; }}"));
            }

            EmitDebugEmptySequenceCheckStatement(hasValueName);
            return true;
        }

        if (intrinsicName == "sumBy" && TryGetSourceAndUnaryLambdaCall(receiver, call.Arguments, out Expression? sumBySource, out LambdaExpression? sumBySelector))
        {
            string itemName = ChooseBindingName(sumBySelector!.Parameters[0].Target, "item");
            string selectorExpression = EmitLambdaBodyExpression(sumBySelector.Body, null, null, sumBySelector.Parameters[0].Target, itemName);
            _writer.WriteLine($"{typeText} {name} = default;");
            _writer.WriteLine(EmitLoopOverSource(sumBySource!, itemName, AccumulateStatement(name, selectorExpression, declaredType)));
            return true;
        }

        if ((intrinsicName == "minBy" || intrinsicName == "maxBy") && TryGetSourceAndUnaryLambdaCall(receiver, call.Arguments, out Expression? minBySource, out LambdaExpression? minBySelector))
        {
            TypeSyntax? keyType = minBySelector!.Body switch
            {
                LambdaExpressionBody expressionBody => _semantic?.GetExpressionType(expressionBody.Expression),
                LambdaBlockBody blockBody => blockBody.Block.Statements.LastOrDefault() switch
                {
                    ExpressionStatement { HasSemicolon: false } tail => _semantic?.GetExpressionType(tail.Expression),
                    ReturnStatement { Expression: not null } tail => _semantic?.GetExpressionType(tail.Expression),
                    _ => null,
                },
                _ => null,
            };

            if (keyType is null)
            {
                return false;
            }

            string itemName = ChooseBindingName(minBySelector.Parameters[0].Target, "item");
            string selectorExpression = EmitLambdaBodyExpression(minBySelector.Body, null, null, minBySelector.Parameters[0].Target, itemName);
            string hasValueName = NextTemporary("hasValue");
            string bestKeyName = NextTemporary("bestKey");
            string keyName = NextTemporary("key");
            _writer.WriteLine($"bool {hasValueName} = false;");
            _writer.WriteLine($"{typeText} {name} = default!;");
            _writer.WriteLine($"{EmitType(keyType)} {bestKeyName} = default!;");
            _writer.WriteLine(EmitLoopOverSource(minBySource!, itemName, UseValue(selectorExpression, value => $"var {keyName} = {value}; if (!{hasValueName} || {EmitPreferredComparison(keyName, bestKeyName, keyType, preferLower: intrinsicName == "minBy")}) {{ {name} = {itemName}; {bestKeyName} = {keyName}; {hasValueName} = true; }}")));
            EmitDebugEmptySequenceCheckStatement(hasValueName);
            return true;
        }

        if (TryGetSourceWithOptionalUnaryLambdaCall(receiver, call.Arguments, out Expression? predicateSource, out LambdaExpression? predicate))
        {
            string itemName = predicate is null ? NextTemporary("item") : ChooseBindingName(predicate.Parameters[0].Target, "item");
            string predicateExpression = predicate is null ? "true" : EmitLambdaBodyExpression(predicate.Body, null, null, predicate.Parameters[0].Target, itemName);
            switch (intrinsicName)
            {
                case "count":
                    _writer.WriteLine($"{typeText} {name} = 0;");
                    _writer.WriteLine(EmitLoopOverSource(predicateSource!, itemName, UseValue(predicateExpression, value => $"if ({value}) {{ {name}++; }}")));
                    return true;
                case "any":
                    _writer.WriteLine($"{typeText} {name} = false;");
                    _writer.WriteLine(EmitLoopOverSource(predicateSource!, itemName, UseValue(predicateExpression, value => $"if ({value}) {{ {name} = true; break; }}")));
                    return true;
                case "all":
                    _writer.WriteLine($"{typeText} {name} = true;");
                    _writer.WriteLine(EmitLoopOverSource(predicateSource!, itemName, UseValue(predicateExpression, value => $"if (!({value})) {{ {name} = false; break; }}")));
                    return true;
                case "find":
                    _writer.WriteLine($"{typeText} {name} = default!;");
                    _writer.WriteLine(EmitLoopOverSource(predicateSource!, itemName, UseValue(predicateExpression, value => $"if ({value}) {{ {name} = {itemName}; break; }}")));
                    return true;
                case "findIndex":
                {
                    string indexName = NextTemporary("index");
                    _writer.WriteLine($"{typeText} {name} = -1;");
                    _writer.WriteLine(EmitLoopOverSource(predicateSource!, itemName, UseValue(predicateExpression, value => $"if ({value}) {{ {name} = {indexName}; break; }}"), indexName));
                    return true;
                }
                case "findLastIndex":
                {
                    string indexName = NextTemporary("index");
                    _writer.WriteLine($"{typeText} {name} = -1;");
                    _writer.WriteLine(EmitLoopOverSource(predicateSource!, itemName, UseValue(predicateExpression, value => $"if ({value}) {{ {name} = {indexName}; }}"), indexName));
                    return true;
                }
            }
        }

        // `sort` copies and sorts in place when an unstable sort cannot be observed: numbers other than `decimal`
        // (equal values print alike), `char`, `bool`, and strings in ordinal order. Other element types use the
        // stable runtime sort (spec §24). `Array.Sort` needs the declared variable to be an array itself: an
        // `IEnumerable<T>` or `List<T>` target takes the general lowering.
        if (intrinsicName == "sort"
            && declaredType is ArrayTypeSyntax
            && TryGetSourceOnlyCall(receiver, call.Arguments, out Expression? sortSource)
            && GetCollectionElementType(declaredType) is NamedTypeSyntax { TypeArguments.Count: 0 } sortElement
            && (sortElement.Name == "bool" || (sortElement.Name != "decimal" && GetOrderKind(sortElement) is OrderKind.Numeric or OrderKind.String)))
        {
            OrderKind sortKind = GetOrderKind(sortElement);
            EmitSortedArrayDeclaration(name, typeText, sortSource!);
            _writer.WriteLine(sortKind == OrderKind.String ? $"Array.Sort({name}, StringComparer.Ordinal);" : $"Array.Sort({name});");
            return true;
        }

        return false;
    }

    private void EmitSortedArrayDeclaration(string name, string typeText, Expression source)
    {
        TypeSyntax? sourceType = _semantic?.GetExpressionType(source);
        string sourceText = EmitExpression(source);
        if (sourceType is ArrayTypeSyntax)
        {
            _writer.WriteLine($"{typeText} {name} = ({typeText}){sourceText}.Clone();");
            return;
        }

        _writer.WriteLine($"{typeText} {name} = System.Linq.Enumerable.ToArray({sourceText});");
    }

    private bool TryEmitLoweredAggregationDeclaration(string name, string typeText, TypeSyntax declaredType, AggregationExpression aggregation)
    {
        string itemName = ChooseBindingName(aggregation.ItemTarget, "item");
        string? indexName = aggregation.IndexTarget is null ? null : ChooseBindingName(aggregation.IndexTarget, "index");

        // While the loop is emitted, the bindings resolve to their loop variables (`__pscp_itemN`), so a binding
        // that shares its name with an outer variable or with the declared target is never redeclared (CS0136).
        return EmitWithBindingAliases(aggregation.IndexTarget, indexName, aggregation.ItemTarget, itemName,
            () => EmitLoweredAggregationDeclarationBody(name, typeText, declaredType, aggregation, itemName, indexName));
    }

    private bool EmitLoweredAggregationDeclarationBody(string name, string typeText, TypeSyntax declaredType, AggregationExpression aggregation, string itemName, string? indexName)
    {
        string aliases = EmitBindingAliasStatements(aggregation.IndexTarget, indexName, aggregation.ItemTarget, itemName);
        string prefix = string.IsNullOrWhiteSpace(aliases) ? string.Empty : aliases + " ";
        string wherePrefix = aggregation.WhereExpression is null ? string.Empty : $"if (!({EmitExpression(aggregation.WhereExpression)})) continue; ";

        switch (aggregation.AggregatorName)
        {
            case "sum":
                _writer.WriteLine($"{typeText} {name} = default;");
                _writer.WriteLine(EmitLoopOverSource(
                    aggregation.Source,
                    itemName,
                    EmitAggregationBodyValueStatement(aggregation.Body, prefix, wherePrefix, valueExpression => AccumulateStatement(name, valueExpression, declaredType)),
                    indexName));
                return true;
            case "count":
                _writer.WriteLine($"{typeText} {name} = 0;");
                _writer.WriteLine(EmitLoopOverSource(
                    aggregation.Source,
                    itemName,
                    EmitAggregationBodyValueStatement(aggregation.Body, prefix, wherePrefix, valueExpression => UseValue(valueExpression, value => $"if ({value}) {{ {name}++; }}")),
                    indexName));
                return true;
            case "min":
            case "max":
            {
                string hasValueName = NextTemporary("hasValue");
                string valueName = NextTemporary("value");
                _writer.WriteLine($"bool {hasValueName} = false;");
                _writer.WriteLine($"{typeText} {name} = default!;");
                _writer.WriteLine(EmitLoopOverSource(
                    aggregation.Source,
                    itemName,
                    EmitAggregationBodyValueStatement(
                        aggregation.Body,
                        prefix,
                        wherePrefix,
                        valueExpression => UseValue(valueExpression, value => $"var {valueName} = {value}; if (!{hasValueName} || {EmitPreferredComparison(valueName, name, declaredType, preferLower: aggregation.AggregatorName == "min")}) {{ {name} = {valueName}; {hasValueName} = true; }}")),
                    indexName));
                EmitDebugEmptySequenceCheckStatement(hasValueName);
                return true;
            }
        }

        return false;
    }

    private void EmitDebugEmptySequenceCheckStatement(string hasValueName)
    {
        _writer.WriteLine("#if DEBUG");
        _writer.WriteLine($"if (!{hasValueName}) throw new InvalidOperationException(\"Sequence contains no elements.\");");
        _writer.WriteLine("#endif");
    }

    private string EmitAggregationBodyValueStatement(
        Expression body,
        string prefix,
        string wherePrefix,
        Func<string, string> emitValueStatement)
    {
        string bodyStatement = body is BlockExpression block && TryEmitBlockValueStatement(block.Block, emitValueStatement, out string loweredBlock)
            ? loweredBlock
            : emitValueStatement(EmitExpression(body));
        return string.Concat(prefix, wherePrefix, bodyStatement);
    }

    private bool TryEmitLoweredOutput(OutputStatement output)
    {
        TypeSyntax? outputType = _semantic?.GetExpressionType(output.Expression);
        if (outputType is null)
        {
            return false;
        }

        string tempName = NextTemporary("output");
        string typeText = EmitType(NormalizeSizedType(outputType));
        return output.Expression switch
        {
            CallExpression call => EmitLoweredOutputFromCall(output, tempName, typeText, call),
            AggregationExpression aggregation => EmitLoweredOutputFromAggregation(output, tempName, typeText, aggregation),
            _ => false,
        };
    }

    private bool EmitLoweredOutputFromCall(OutputStatement output, string tempName, string typeText, CallExpression call)
    {
        if (!TryEmitLoweredCallDeclaration(tempName, typeText, NormalizeSizedType(_semantic!.GetExpressionType(call)!), call))
        {
            return false;
        }

        _writer.WriteLine($"{PscpBinder.StdoutName}.{ChooseStdoutWrite(output.Kind == OutputKind.Write ? "write" : "writeln", _semantic.GetExpressionType(call))}({tempName});");
        return true;
    }

    private bool EmitLoweredOutputFromAggregation(OutputStatement output, string tempName, string typeText, AggregationExpression aggregation)
    {
        TypeSyntax? aggregationType = _semantic?.GetExpressionType(aggregation);
        if (aggregationType is null
            || !TryEmitLoweredAggregationDeclaration(tempName, typeText, NormalizeSizedType(aggregationType), aggregation))
        {
            return false;
        }

        _writer.WriteLine($"{PscpBinder.StdoutName}.{ChooseStdoutWrite(output.Kind == OutputKind.Write ? "write" : "writeln", aggregationType)}({tempName});");
        return true;
    }

    private void EmitMultiDeclaration(DeclarationStatement declaration)
    {
        IReadOnlyList<BindingTarget> targets = declaration.Targets;
        string initializer = declaration.Initializer is null ? "default!" : EmitExpression(declaration.Initializer, declaration.ExplicitType);
        if (declaration.ExplicitType is TupleTypeSyntax tupleType && tupleType.Elements.Count == targets.Count)
        {
            string left = $"({string.Join(", ", targets.Select((target, index) => EmitTypedBindingPattern(target, tupleType.Elements[index])) )})";
            _writer.WriteLine($"{left} = {initializer};");
            return;
        }

        string targetText = declaration.ExplicitType is null
            ? $"var ({string.Join(", ", targets.Select(EmitBindingPattern))})"
            : $"({string.Join(", ", targets.Select(target => $"{EmitType(NormalizeSizedType(declaration.ExplicitType!))} {EmitBindingPattern(target)}"))})";
        _writer.WriteLine($"{targetText} = {initializer};");
    }

    private void EmitAssignment(AssignmentStatement assignment)
        => _writer.WriteLine($"{EmitStatementAssignmentExpression(new AssignmentExpression(assignment.Target, assignment.Operator, assignment.Value, false))};");

    private string EmitOutputInvocation(OutputKind kind, Expression expression)
        => $"{PscpBinder.StdoutName}.{ChooseStdoutWrite(kind == OutputKind.Write ? "write" : "writeln", _semantic?.GetExpressionType(expression))}({EmitExpression(expression)});";

    // Stdout members the program uses, as pruning keys: `writeln(int)`, `writeValue`, `lines`, ... (spec §31).
    private readonly HashSet<string> _stdoutMembers = new(StringComparer.Ordinal) { "flush" };

    // `write`/`writeln` bind to the overload for the static type; other values use the run-time renderer.
    private string ChooseStdoutWrite(string method, TypeSyntax? type)
    {
        string? parameter = GetStdoutOverloadParameter(type);
        if (parameter is null)
        {
            _stdoutMembers.Add(method + "Value");
            return method + "Value";
        }

        _stdoutMembers.Add($"{method}({parameter})");
        return method;
    }

    private static string? GetStdoutOverloadParameter(TypeSyntax? type)
        => type switch
        {
            NamedTypeSyntax { TypeArguments.Count: 0, Name: "int" or "long" or "double" or "float" or "decimal" or "bool" or "char" } named => named.Name,
            NamedTypeSyntax { TypeArguments.Count: 0, Name: "string" } => "string?",
            NullableTypeSyntax { InnerType: NamedTypeSyntax { TypeArguments.Count: 0, Name: "string" } } => "string?",
            ArrayTypeSyntax { Depth: 1, ElementType: NamedTypeSyntax { TypeArguments.Count: 0, Name: "char" or "int" or "long" or "string" } element } => element.Name + "[]",
            _ => null,
        };

    // An explicit `stdout.member(...)` call: `write`/`writeln` with one value pick their overload like `=`/`+=`.
    private string? TryEmitExplicitStdoutCall(string memberName, IReadOnlyList<ArgumentSyntax> arguments)
    {
        if (memberName is "write" or "writeln"
            && arguments.Count == 1
            && arguments[0] is ExpressionArgumentSyntax { Modifier: ArgumentModifier.None, Name: null } value)
        {
            string chosen = ChooseStdoutWrite(memberName, _semantic?.GetExpressionType(value.Expression));
            return $"{PscpBinder.StdoutName}.{chosen}({EmitExpression(value.Expression)})";
        }

        _stdoutMembers.Add(memberName == "writeln" && arguments.Count == 0 ? "writeln()" : memberName);
        return null;
    }

    private void EmitExplainSourceHeader(string source)
    {
        _writer.WriteLine(
@"/*
PSCP introduce: https://github.com/614project/Pscp
PSCP source:"
        );
        foreach (string line in StripPscpComments(source).Split('\n'))
        {
            string normalized = line.TrimEnd('\r').Replace("*/", "* /", StringComparison.Ordinal);
            if (string.IsNullOrWhiteSpace(normalized)) continue;
            _writer.WriteLine(normalized.Length == 0 ? string.Empty : normalized);
        }
        _writer.WriteLine(
@"*/
// (This file was generated by the PSCP transpiler.)"
        );
    }

    private static string StripPscpComments(string source)
    {
        StringBuilder builder = new(source.Length);
        bool inBlockComment = false;
        bool inString = false;
        bool inVerbatimString = false;
        bool inChar = false;
        bool escaped = false;

        for (int i = 0; i < source.Length; i++)
        {
            char current = source[i];
            char next = i + 1 < source.Length ? source[i + 1] : '\0';

            if (inBlockComment)
            {
                if (current == '*' && next == '/')
                {
                    inBlockComment = false;
                    i++;
                }
                else if (current == '\r' || current == '\n')
                {
                    builder.Append(current);
                }

                continue;
            }

            if (inString)
            {
                builder.Append(current);
                if (inVerbatimString)
                {
                    if (current == '"' && next == '"')
                    {
                        builder.Append(next);
                        i++;
                    }
                    else if (current == '"')
                    {
                        inString = false;
                        inVerbatimString = false;
                    }
                }
                else if (escaped)
                {
                    escaped = false;
                }
                else if (current == '\\')
                {
                    escaped = true;
                }
                else if (current == '"')
                {
                    inString = false;
                }

                continue;
            }

            if (inChar)
            {
                builder.Append(current);
                if (escaped)
                {
                    escaped = false;
                }
                else if (current == '\\')
                {
                    escaped = true;
                }
                else if (current == '\'')
                {
                    inChar = false;
                }

                continue;
            }

            if (current == '/' && next == '*')
            {
                inBlockComment = true;
                i++;
                continue;
            }

            if (current == '/' && next == '/')
            {
                while (i < source.Length && source[i] is not '\r' and not '\n')
                {
                    i++;
                }

                if (i < source.Length)
                {
                    builder.Append(source[i]);
                }

                continue;
            }

            if (current == '"')
            {
                inString = true;
                inVerbatimString = i > 0 && (source[i - 1] == '@' || (i > 1 && source[i - 1] == '$' && source[i - 2] == '@'));
                escaped = false;
            }
            else if (current == '\'')
            {
                inChar = true;
                escaped = false;
            }

            builder.Append(current);
        }

        return builder.ToString();
    }

    // A type that reads input or writes output reaches `__pscp_stdin` / `__pscp_stdout` through `using static`.
    private static bool TypesUseRuntime(PscpProgram program)
    {
        RuntimeUsageWalker walker = new();
        foreach (TypeDeclaration type in program.Types)
        {
            walker.VisitTypeDeclaration(type);
        }

        return walker.NeedsStdin || walker.NeedsStdout;
    }

    private static (bool NeedsStdin, bool NeedsStdout) AnalyzeRuntimeUsage(PscpProgram program)
    {
        RuntimeUsageWalker walker = new();
        walker.VisitProgram(program);
        return (walker.NeedsStdin, walker.NeedsStdout);
    }

    // Whether the program reads input or writes output, so only the used runtime objects are generated.
    private sealed class RuntimeUsageWalker : SyntaxRewriter
    {
        public RuntimeUsageWalker()
            : base(SyntaxSpans.Empty)
        {
        }

        public bool NeedsStdin { get; private set; }

        public bool NeedsStdout { get; private set; }

        public override Statement VisitDeclarationStatement(DeclarationStatement declaration)
        {
            NeedsStdin |= declaration.IsInputShorthand;
            return base.VisitDeclarationStatement(declaration);
        }

        public override Statement VisitOutputStatement(OutputStatement statement)
        {
            NeedsStdout = true;
            return base.VisitOutputStatement(statement);
        }

        public override Statement VisitCStyleForStatement(CStyleForStatement statement)
        {
            NeedsStdin |= statement.HeaderText.Contains("stdin", StringComparison.Ordinal);
            NeedsStdout |= statement.HeaderText.Contains("stdout", StringComparison.Ordinal);
            return base.VisitCStyleForStatement(statement);
        }

        public override Expression VisitIdentifier(IdentifierExpression identifier)
        {
            NeedsStdin |= identifier.Name == PscpBinder.StdinName;
            NeedsStdout |= identifier.Name == PscpBinder.StdoutName;
            return identifier;
        }
    }

    private void EmitIfStatement(IfStatement ifStatement)
    {
        _writer.WriteLine($"if ({EmitExpression(ifStatement.Condition)})");
        EmitEmbeddedStatement(ifStatement.ThenBranch);
        if (ifStatement.ElseBranch is not null)
        {
            _writer.WriteLine("else");
            EmitEmbeddedStatement(ifStatement.ElseBranch);
        }
    }

    private void EmitForInStatement(ForInStatement forIn)
    {
        if (forIn.Source is RangeExpression range)
        {
            EmitRangeForStatement(forIn.Iterator, range, forIn.Body);
            return;
        }

        string iterator = EmitLoopBindingPattern(forIn.Iterator, "iter");
        _writer.WriteLine($"foreach (var {iterator} in {EmitEnumerable(forIn.Source)})");
        EmitWithBindingAliases(null, null, forIn.Iterator, iterator, () =>
        {
            EmitEmbeddedStatement(forIn.Body);
            return 0;
        });
    }

    private void EmitRangeForStatement(BindingTarget iteratorTarget, RangeExpression range, Statement body)
    {
        string iterator = EmitLoopBindingPattern(iteratorTarget, "iter");
        EmitRangeLoop(range, iterator, null, () => EmitWithBindingAliases(null, null, iteratorTarget, iterator, () =>
        {
            EmitEmbeddedStatement(body);
            return 0;
        }));
    }

    private void EmitFastForStatement(FastForStatement fastFor)
    {
        if (fastFor.Source is RangeExpression range)
        {
            EmitRangeFastForStatement(range, fastFor);
            return;
        }

        string fallbackItemName = EmitLoopBindingPattern(fastFor.ItemTarget, "item");
        if (fastFor.IndexTarget is null)
        {
            _writer.WriteLine($"foreach (var {fallbackItemName} in {EmitEnumerable(fastFor.Source)})");
            EmitWithBindingAliases(null, null, fastFor.ItemTarget, fallbackItemName, () =>
            {
                EmitEmbeddedStatement(fastFor.Body);
                return 0;
            });
            return;
        }

        string fallbackIndexName = EmitLoopBindingPattern(fastFor.IndexTarget, "index");
        _writer.WriteLine("{");
        _writer.Indent();
        // The index advances at the top of each iteration so that `continue` cannot skip it.
        _writer.WriteLine($"int {fallbackIndexName} = -1;");
        _writer.WriteLine($"foreach (var {fallbackItemName} in {EmitEnumerable(fastFor.Source)})");
        _writer.WriteLine("{");
        _writer.Indent();
        _writer.WriteLine($"{fallbackIndexName}++;");
        EmitWithBindingAliases(fastFor.IndexTarget, fallbackIndexName, fastFor.ItemTarget, fallbackItemName, () =>
        {
            EmitStatement(fastFor.Body);
            return 0;
        });
        _writer.Unindent();
        _writer.WriteLine("}");
        _writer.Unindent();
        _writer.WriteLine("}");
    }

    private void EmitRangeFastForStatement(RangeExpression range, FastForStatement fastFor)
    {
        string itemName = ChooseBindingName(fastFor.ItemTarget, "item");
        string? indexName = fastFor.IndexTarget is null ? null : ChooseBindingName(fastFor.IndexTarget, "index");
        EmitRangeLoop(range, itemName, indexName, () =>
        {
            _writer.WriteLine("{");
            _writer.Indent();
            EmitWithBindingAliases(fastFor.IndexTarget, indexName, fastFor.ItemTarget, itemName, () =>
            {
                string aliases = EmitBindingAliasStatements(fastFor.IndexTarget, indexName, fastFor.ItemTarget, itemName);
                if (!string.IsNullOrWhiteSpace(aliases))
                {
                    _writer.WriteLine(aliases);
                }

                EmitStatement(fastFor.Body);
                return 0;
            });
            _writer.Unindent();
            _writer.WriteLine("}");
        });
    }

    // `params` and default values are C# pass-through (spec §10.1).
    private string EmitParameter(ParameterSyntax parameter)
    {
        string modifier = EmitArgumentModifier(parameter.Modifier);
        string prefix = (parameter.IsParams ? "params " : string.Empty) + (string.IsNullOrEmpty(modifier) ? string.Empty : modifier + " ");
        string suffix = parameter.DefaultValue is null
            ? string.Empty
            : " = " + EmitExpression(parameter.DefaultValue, parameter.Type);
        return $"{prefix}{EmitType(parameter.Type)} {EmitBindingPattern(parameter.Target)}{suffix}";
    }

    private static string EmitArgumentModifier(ArgumentModifier modifier)
        => modifier switch
        {
            ArgumentModifier.Ref => "ref",
            ArgumentModifier.Out => "out",
            ArgumentModifier.In => "in",
            _ => string.Empty,
        };

    private static bool GetIsVoid(TypeSyntax type)
        => type is NamedTypeSyntax named && named.Name == "void";

    private static TypeSyntax NormalizeSizedType(TypeSyntax type)
        => type is SizedArrayTypeSyntax sized ? new ArrayTypeSyntax(sized.ElementType, sized.Dimensions.Count) : type;

    // Spec §10.5: a tail expression statement returns its value unless it is a plain assignment, compound
    // assignment or increment. Known data-structure rewrites (`set += x`, `--q`) are calls and do return.
    private bool IsTailReturnEligible(Expression expression)
        => _semantic?.IsReturnEligible(expression)
            ?? expression is not (AssignmentExpression { IsExplicitValueAssignment: false } or PrefixExpression or PostfixExpression);

    private Expression? GetImplicitReturnExpression(BlockStatement block)
        => block.Statements.LastOrDefault() is ExpressionStatement expressionStatement && IsTailReturnEligible(expressionStatement.Expression)
            ? expressionStatement.Expression
            : null;

    private static bool ContainsExplicitReturn(BlockStatement block)
        => block.Statements.Any(statement => statement is ReturnStatement);

    // Generated locals use the reserved `__pscp` prefix (spec §5.4).
    private string NextTemporary(string prefix)
        => $"__pscp_{prefix}{_temporaryId++}";

    private static string GetEmittedTypeHeader(TypeDeclaration declaration)
    {
        if (!declaration.Members.OfType<OrderingShorthandMember>().Any()
            || declaration.HeaderText.Contains("IComparable<", StringComparison.Ordinal))
        {
            return declaration.HeaderText;
        }

        return declaration.HeaderText.Contains(':', StringComparison.Ordinal)
            ? declaration.HeaderText + $", System.IComparable<{declaration.Name}>"
            : declaration.HeaderText + $" : System.IComparable<{declaration.Name}>";
    }

    private string GetCurrentDeclaringTypeName()
        => _currentTypeStack.Count == 0 ? "object" : _currentTypeStack.Peek().Name;

    partial void EmitRuntimeHelpers();
}
