namespace Pscp.Transpiler;

// Lexing, parsing, binding and semantic analysis of one source, without C# generation.
public sealed record PscpFrontEndResult(
    IReadOnlyList<Token> Tokens,
    PscpProgram Program,
    SyntaxSpans Spans,
    IReadOnlyList<Diagnostic> Diagnostics)
{
    public bool Success => Diagnostics.All(diagnostic => diagnostic.Severity != DiagnosticSeverity.Error);

    internal SemanticAnalysisResult? Semantic { get; init; }

    // Name bindings of the semantic pass. Unlike `Semantic`, they are kept when the file has syntax errors, since
    // the editor still wants rename and references for the parts that parsed.
    public PscpNameBindings Bindings { get; init; } = PscpNameBindings.Empty;

    private Dictionary<TextSpan, string>? _typeDisplays;

    // The static type the semantic analyzer gave the expression at exactly `span`, or null. The index is built on
    // first use, so the editor can ask for every expression it infers without scanning the tree each time.
    public string? GetExpressionTypeDisplay(TextSpan span)
    {
        if (Semantic is null)
        {
            return null;
        }

        _typeDisplays ??= BuildTypeDisplays();
        return _typeDisplays.TryGetValue(span, out string? display) ? display : null;
    }

    private Dictionary<TextSpan, string> BuildTypeDisplays()
    {
        Dictionary<TextSpan, string> displays = [];
        foreach ((Expression expression, TextSpan span) in Spans.AllExpressions())
        {
            TypeSyntax? type = Semantic!.GetExpressionType(expression);
            if (type is not null && !ContainsUnknown(type))
            {
                displays[span] = FormatTypeDisplay(type);
            }
        }

        return displays;
    }

    // `object`, `void` and an unknown delegate say nothing; a type that only has them inside is not shown either.
    private static bool ContainsUnknown(TypeSyntax type) => type switch
    {
        NamedTypeSyntax { Name: "void" or "object" or "Delegate" } => true,
        NamedTypeSyntax named => named.TypeArguments.Any(ContainsUnknown),
        TupleTypeSyntax tuple => tuple.Elements.Any(ContainsUnknown),
        ArrayTypeSyntax array => ContainsUnknown(array.ElementType),
        NullableTypeSyntax nullable => ContainsUnknown(nullable.InnerType),
        SizedArrayTypeSyntax sized => ContainsUnknown(sized.ElementType),
        _ => true,
    };

    internal static string FormatTypeDisplay(TypeSyntax type)
        => type switch
        {
            NamedTypeSyntax { TypeArguments.Count: 0 } named => named.Name,
            NamedTypeSyntax named => $"{named.Name}<{string.Join(", ", named.TypeArguments.Select(FormatTypeDisplay))}>",
            TupleTypeSyntax tuple => $"({string.Join(", ", tuple.Elements.Select(FormatTypeDisplay))})",
            ArrayTypeSyntax array => FormatTypeDisplay(array.ElementType) + string.Concat(Enumerable.Repeat("[]", array.Depth)),
            NullableTypeSyntax nullable => FormatTypeDisplay(nullable.InnerType) + "?",
            SizedArrayTypeSyntax sized => FormatTypeDisplay(sized.ElementType) + string.Concat(Enumerable.Repeat("[]", sized.Dimensions.Count)),
            _ => "object",
        };
}

public static class PscpTranspiler
{
    public static TranspilationResult Transpile(string source, TranspilationOptions? options = null)
    {
        options ??= new TranspilationOptions();
        FrontEnd frontEnd = RunFrontEnd(source);
        string csharp;
        try
        {
            csharp = new CSharpEmitter(options, frontEnd.Semantic).Emit(frontEnd.Program);
        }
        catch (Exception) when (frontEnd.Diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
        {
            // A program with errors is not compiled; its C# is only informative.
            csharp = string.Empty;
        }

        return new TranspilationResult(source, frontEnd.Program, csharp, frontEnd.Diagnostics);
    }

    // Diagnostics without generating C#. Used by `pscp check`, `pscp test` and the language server, which
    // analyze on every edit and never need the emitted code.
    public static IReadOnlyList<Diagnostic> Check(string source)
        => RunFrontEnd(source).Diagnostics;

    public static PscpFrontEndResult Analyze(string source)
    {
        FrontEnd frontEnd = RunFrontEnd(source);
        return new PscpFrontEndResult(frontEnd.Tokens, frontEnd.Program, frontEnd.Spans, frontEnd.Diagnostics)
        {
            Semantic = frontEnd.Semantic,
            Bindings = frontEnd.Bindings,
        };
    }

    // C# for an analyzed source without analyzing it again (the language server's generated C# preview), or null
    // when the source has errors.
    public static string? Generate(PscpFrontEndResult frontEnd, TranspilationOptions? options = null)
        => frontEnd.Success
            ? new CSharpEmitter(options ?? new TranspilationOptions(), frontEnd.Semantic).Emit(frontEnd.Program)
            : null;

    private sealed record FrontEnd(
        IReadOnlyList<Token> Tokens,
        PscpProgram Program,
        SyntaxSpans Spans,
        SemanticAnalysisResult? Semantic,
        IReadOnlyList<Diagnostic> Diagnostics)
    {
        public PscpNameBindings Bindings { get; init; } = PscpNameBindings.Empty;
    }

    private static FrontEnd RunFrontEnd(string source)
    {
        Lexer lexer = new(source);
        IReadOnlyList<Token> tokens = lexer.Lex();
        Parser parser = new(tokens);
        PscpProgram program = parser.ParseProgram();

        // Diagnostics without a specific code take the code of the stage that reported them.
        List<Diagnostic> diagnostics =
        [
            .. lexer.Diagnostics.Select(diagnostic => diagnostic.Code is null ? diagnostic with { Code = DiagnosticCodes.Lexical } : diagnostic),
            .. parser.Diagnostics.Select(diagnostic => diagnostic.Code is null ? diagnostic with { Code = DiagnosticCodes.Syntax } : diagnostic),
        ];

        // Guide §6.4: a syntax error does not hide the semantic diagnostics of the rest of the file. Semantic
        // diagnostics on the lines of a syntax error are dropped, since they are usually its consequences.
        SemanticAnalysisResult? semantic = null;
        PscpNameBindings bindings = PscpNameBindings.Empty;
        Diagnostic[] syntaxErrors = diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();
        try
        {
            BindingResult binding = PscpBinder.Bind(program, parser.Spans);
            program = binding.Program;
            SemanticAnalysisResult analysis = PscpSemanticAnalyzer.Analyze(program, parser.Spans, binding.ConstantsUsedByTypes);
            bindings = analysis.Bindings;
            IEnumerable<Diagnostic> semanticDiagnostics = binding.Diagnostics.Concat(analysis.Diagnostics);
            if (syntaxErrors.Length > 0)
            {
                int[] lineStarts = GetLineStarts(source);
                HashSet<int> brokenLines = syntaxErrors.Select(error => LineOf(lineStarts, error.Span.Start)).ToHashSet();
                semanticDiagnostics = semanticDiagnostics.Where(diagnostic => !brokenLines.Contains(LineOf(lineStarts, diagnostic.Span.Start)));
            }
            else
            {
                semantic = analysis;
            }

            diagnostics.AddRange(semanticDiagnostics);
        }
        catch (Exception) when (syntaxErrors.Length > 0)
        {
            // A tree broken by syntax errors may not analyze; its syntax errors are still reported.
        }

        diagnostics.Sort((left, right) => left.Span.Start.CompareTo(right.Span.Start));
        return new FrontEnd(tokens, program, parser.Spans, semantic, Deduplicate(diagnostics)) { Bindings = bindings };
    }

    private static int[] GetLineStarts(string source)
    {
        List<int> starts = [0];
        for (int i = 0; i < source.Length; i++)
        {
            if (source[i] == '\n')
            {
                starts.Add(i + 1);
            }
        }

        return starts.ToArray();
    }

    private static int LineOf(int[] lineStarts, int offset)
    {
        int index = Array.BinarySearch(lineStarts, offset);
        return index >= 0 ? index : ~index - 1;
    }

    // The same message at the same place is reported once.
    private static IReadOnlyList<Diagnostic> Deduplicate(List<Diagnostic> diagnostics)
    {
        HashSet<(int, int, string, string?)> seen = [];
        List<Diagnostic> unique = [];
        foreach (Diagnostic diagnostic in diagnostics)
        {
            if (seen.Add((diagnostic.Span.Start, diagnostic.Span.Length, diagnostic.Message, diagnostic.Code)))
            {
                unique.Add(diagnostic);
            }
        }

        return unique;
    }
}
