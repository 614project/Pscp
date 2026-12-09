using Pscp.Transpiler;

namespace Pscp.LanguageServer;

// Guide §2: the editor and the transpiler share one front end. The semantic analyzer resolves every identifier
// with the spec's scoping rules (§5.1 lexical scope, §7.3 program scope, §10.2 local functions), so its bindings
// are authoritative wherever it produced them. The token walk still supplies what the tree does not carry:
// classifications, hovers, member completion, and a fallback for code the front end could not analyze.
internal sealed partial class PscpAnalyzer
{
    private static void ApplyFrontEndBindings(AnalyzerState state)
    {
        PscpNameBindings? bindings = state.FrontEnd?.Bindings;
        if (bindings is null || (bindings.ReferenceCount == 0 && bindings.Declarations.Count == 0))
        {
            return;
        }

        Dictionary<int, int> identifierTokens = [];
        for (int i = 0; i < state.Tokens.Count; i++)
        {
            if (state.Tokens[i].Kind == TokenKind.Identifier)
            {
                identifierTokens[state.Tokens[i].Position] = i;
            }
        }

        Dictionary<int, PscpServerSymbol> symbolsByDeclaration = [];
        foreach (PscpServerSymbol symbol in state.AllSymbols)
        {
            if (!symbol.IsIntrinsic && symbol.SelectionSpan.Length > 0)
            {
                symbolsByDeclaration.TryAdd(symbol.SelectionSpan.Start, symbol);
            }
        }

        // Declarations the token walk did not see (pattern variables, names inside forms it skips) get a symbol.
        foreach (PscpDeclaration declaration in bindings.Declarations.OrderBy(declaration => declaration.Span.Start))
        {
            if (symbolsByDeclaration.TryGetValue(declaration.Span.Start, out PscpServerSymbol? existing))
            {
                if (existing.Name == declaration.Name)
                {
                    continue;
                }
            }

            if (!identifierTokens.TryGetValue(declaration.Span.Start, out int tokenIndex)
                || state.Tokens[tokenIndex].Text != declaration.Name)
            {
                continue;
            }

            PscpServerSymbol created = AddFrontEndDeclaration(state, declaration, tokenIndex);
            symbolsByDeclaration[declaration.Span.Start] = created;
        }

        foreach ((int position, int tokenIndex) in identifierTokens)
        {
            if (!bindings.TryGetReferenceTarget(position, out TextSpan target)
                || !symbolsByDeclaration.TryGetValue(target.Start, out PscpServerSymbol? symbol)
                || symbol.Name != state.Tokens[tokenIndex].Text)
            {
                continue;
            }

            if (state.TryGetSymbolAt(tokenIndex, out PscpServerSymbol? current) && current?.Id == symbol.Id)
            {
                continue;
            }

            state.RebindReference(symbol, tokenIndex, isDeclaration: false);
            state.ReplaceTokenClassification(tokenIndex, ClassificationOf(symbol), symbol.IsMutable ? ["mutable"] : []);
        }
    }

    private static PscpServerSymbol AddFrontEndDeclaration(AnalyzerState state, PscpDeclaration declaration, int tokenIndex)
    {
        Scope scope = state.InnermostScopeAt(declaration.Span.Start) ?? state.CreateScope(null, 0, state.Snapshot.Text.Length);
        (PscpServerSymbolKind kind, string description) = declaration.Kind switch
        {
            PscpDeclarationKind.Function => (PscpServerSymbolKind.Function, "Function."),
            PscpDeclarationKind.Parameter => (PscpServerSymbolKind.Parameter, "Parameter."),
            PscpDeclarationKind.PatternVariable => (PscpServerSymbolKind.Local, "Pattern variable: in scope for the rest of the enclosing block, as in C# (spec §5.1)."),
            _ => (PscpServerSymbolKind.Local, declaration.IsMutable ? "Mutable binding." : "Immutable binding."),
        };

        string shape = declaration.TypeDisplay is null ? declaration.Name : $"{declaration.Name}: {declaration.TypeDisplay}";
        PscpServerSymbol symbol = state.AddSymbol(
            scope,
            declaration.Name,
            kind,
            declaration.Span,
            declaration.Span,
            new ScopeSpan(declaration.Span.Start, scope.EndOffset),
            declaration.TypeDisplay,
            declaration.IsMutable,
            isIntrinsic: false,
            containerSymbolId: null,
            documentation: $"```pscp\n{shape}\n```\n\n{description}");
        state.RebindReference(symbol, tokenIndex, isDeclaration: true);
        string[] modifiers = declaration.IsMutable ? ["declaration", "mutable"] : ["declaration"];
        state.ReplaceTokenClassification(tokenIndex, ClassificationOf(symbol), modifiers);
        return symbol;
    }

    private static string ClassificationOf(PscpServerSymbol symbol) => symbol.Kind switch
    {
        PscpServerSymbolKind.Function => "function",
        PscpServerSymbolKind.Type => "type",
        PscpServerSymbolKind.Parameter => "parameter",
        PscpServerSymbolKind.Property => "property",
        PscpServerSymbolKind.Method => "method",
        _ => "variable",
    };
}
