namespace Pscp.Transpiler;

public enum PscpDeclarationKind
{
    Variable,
    Parameter,
    Function,
    PatternVariable,
}

// A user declaration as the semantic analyzer saw it: the span of its name, and the static type it gave it.
public sealed record PscpDeclaration(string Name, TextSpan Span, PscpDeclarationKind Kind, string? TypeDisplay, bool IsMutable);

// Name resolution results of the semantic analyzer, keyed by source span: which declaration each identifier
// refers to. The language server uses them so that rename, references and hover follow the same scoping rules as
// the transpiler (spec §5, guide §2) instead of guessing from tokens.
public sealed class PscpNameBindings
{
    private readonly Dictionary<TextSpan, PscpDeclaration> _declarations = [];
    private readonly Dictionary<int, TextSpan> _referenceTargets = [];

    public static PscpNameBindings Empty { get; } = new();

    public IReadOnlyCollection<PscpDeclaration> Declarations => _declarations.Values;

    public int ReferenceCount => _referenceTargets.Count;

    public bool TryGetDeclaration(TextSpan nameSpan, out PscpDeclaration? declaration)
        => _declarations.TryGetValue(nameSpan, out declaration);

    // The declaration an identifier starting at `referenceStart` resolved to.
    public bool TryGetReferenceTarget(int referenceStart, out TextSpan declarationSpan)
        => _referenceTargets.TryGetValue(referenceStart, out declarationSpan);

    internal void AddDeclaration(PscpDeclaration declaration)
        => _declarations[declaration.Span] = declaration;

    internal void AddReference(TextSpan reference, TextSpan declaration)
    {
        if (reference.Length > 0 && declaration.Length > 0)
        {
            _referenceTargets[reference.Start] = declaration;
        }
    }
}
