using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Zoon.Lsp.Completion;
using Zoon.Lsp.Protocol;
using Zoon.Sdk.Models;

namespace Zoon.Lsp.CSharp;

/// <summary>
/// Встроенный C# 14 / .NET 10 языковой сервер уровня Visual Studio на базе Roslyn (SemanticModel + SyntaxTree):
/// - Автоматические Implicit Usings (.NET 10 BCL + LINQ методы расширения .Where/.Select/.ToList);
/// - Поддержка соседних .cs файлов проекта в единой компиляции;
/// - Fuzzy / CamelCase фильтрация (например, "cwl" / "WL" -> WriteLine) + MRU-приоритет;
/// - Контекстные сниппеты Visual Studio (cw, prop, for, foreach, try, if, class, record) с позиционированием каретки $0;
/// - Parameter Info / Signature Help со всеми перегрузками методов и конструкторов;
/// - Hover-документация, Go-to-Definition (F12), живая диагностика и Quick Fix (Alt+Enter).
/// </summary>
public sealed partial class RoslynLanguageService : ILanguageIntelligenceProvider
{
    private static readonly Lazy<IReadOnlyList<MetadataReference>> PlatformReferences = new(LoadReferences);

    private static readonly CSharpParseOptions ParseOptions =
        CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);

    private static readonly SyntaxTree ImplicitUsingsTree = CSharpSyntaxTree.ParseText(
        """
        global using global::System;
        global using global::System.Collections.Generic;
        global using global::System.IO;
        global using global::System.Linq;
        global using global::System.Net.Http;
        global using global::System.Text;
        global using global::System.Threading;
        global using global::System.Threading.Tasks;
        """,
        ParseOptions,
        path: "__ZoonImplicitUsings.g.cs");

    private static readonly string[] CSharpKeywords =
    [
        "public", "private", "protected", "internal", "static", "readonly", "sealed", "abstract", "virtual", "override",
        "partial", "class", "struct", "record", "interface", "enum", "namespace", "using", "async", "await",
        "return", "var", "string", "int", "long", "double", "float", "decimal", "bool", "char", "byte", "object", "void",
        "if", "else", "for", "foreach", "while", "do", "switch", "case", "break", "continue", "try", "catch", "finally",
        "throw", "new", "null", "true", "false", "this", "base", "is", "as", "in", "out", "ref", "params", "nameof", "typeof"
    ];

    private static readonly (string Prefix, string InsertTemplate, string Summary)[] CSharpSnippets =
    [
        ("cw", "Console.WriteLine($0);", "Вывод строки в консоль: Console.WriteLine(...);"),
        ("for", "for (var i = 0; i < $0; i++)\n{\n  \n}", "Цикл for со счётчиком"),
        ("foreach", "foreach (var item in $0)\n{\n  \n}", "Цикл foreach по коллекции"),
        ("prop", "public string $0 { get; set; } = string.Empty;", "Авто-свойство C#"),
        ("try", "try\n{\n  $0\n}\ncatch (Exception ex)\n{\n  \n}", "Блок обработки исключений try / catch"),
        ("if", "if ($0)\n{\n  \n}", "Условный блок if"),
        ("class", "public sealed class $0\n{\n  \n}", "Объявление класса C#"),
        ("record", "public sealed record $0();", "Объявление неизменяемой записи record")
    ];

    public IReadOnlyList<LanguageId> SupportedLanguages { get; } = [LanguageId.CSharp];
    public string EngineName => "Embedded Roslyn C# 14";

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex CollapseWhitespaceRegex();

    public Task<IReadOnlyList<DiagnosticItem>> AnalyzeAsync(
        string filePath,
        string content,
        LanguageId language,
        CancellationToken cancellationToken = default)
    {
        var (compilation, tree) = CreateCompilation(filePath, content, includeImplicitUsings: HasNoExplicitSystemUsing(content), cancellationToken);
        var model = compilation.GetSemanticModel(tree);

        var items = model.GetDiagnostics(cancellationToken: cancellationToken)
            .Where(d => d.Severity is Microsoft.CodeAnalysis.DiagnosticSeverity.Error or Microsoft.CodeAnalysis.DiagnosticSeverity.Warning)
            .Where(d => d.Id is not ("CS5001" or "CS8019"))
            .Select(d =>
            {
                var span = d.Location.GetLineSpan();
                var sev = d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error
                    ? Zoon.Sdk.Models.DiagnosticSeverity.Error
                    : Zoon.Sdk.Models.DiagnosticSeverity.Warning;
                return new DiagnosticItem(
                    filePath,
                    Math.Max(1, span.StartLinePosition.Line + 1),
                    Math.Max(1, span.StartLinePosition.Character + 1),
                    sev,
                    d.Id,
                    d.GetMessage(),
                    "Roslyn");
            })
            .Take(60)
            .ToList();

        return Task.FromResult<IReadOnlyList<DiagnosticItem>>(items);
    }

    public Task<IReadOnlyList<CompletionSuggestion>> GetCompletionsAsync(
        string filePath,
        string content,
        int caretOffset,
        LanguageId language,
        CancellationToken cancellationToken = default)
    {
        caretOffset = Math.Clamp(caretOffset, 0, content.Length);
        var (prefix, tokenStart, dotPos) = ExtractPrefixAndDot(content, caretOffset);
        var replaceLen = caretOffset - tokenStart;

        var (compilation, tree) = CreateCompilation(filePath, content, includeImplicitUsings: true, cancellationToken);
        var model = compilation.GetSemanticModel(tree);
        var root = tree.GetRoot(cancellationToken);

        var candidates = new Dictionary<string, CompletionSuggestion>(StringComparer.Ordinal);

        // 1. Member & Extension Method access after '.' (Console., list.Where, str.Trim, etc.)
        if (dotPos >= 0)
        {
            var receiverExpr = FindReceiverExpressionBeforeDot(root, dotPos);
            if (receiverExpr is not null)
            {
                var typeInfo = model.GetTypeInfo(receiverExpr, cancellationToken);
                var symInfo = model.GetSymbolInfo(receiverExpr, cancellationToken);
                var receiverSymbol = symInfo.Symbol ?? symInfo.CandidateSymbols.FirstOrDefault();

                INamespaceOrTypeSymbol? container = null;
                var isStaticOrNamespace = false;

                if (receiverSymbol is INamespaceSymbol nsSym)
                {
                    container = nsSym;
                    isStaticOrNamespace = true;
                }
                else if (receiverSymbol is INamedTypeSymbol namedTypeSym && IsStaticTypeReference(receiverExpr, namedTypeSym))
                {
                    container = namedTypeSym;
                    isStaticOrNamespace = true;
                }
                else if (typeInfo.Type is not null && typeInfo.Type.TypeKind != TypeKind.Error)
                {
                    container = typeInfo.Type;
                    isStaticOrNamespace = false;
                }
                else if (typeInfo.ConvertedType is not null && typeInfo.ConvertedType.TypeKind != TypeKind.Error)
                {
                    container = typeInfo.ConvertedType;
                    isStaticOrNamespace = false;
                }

                if (container is not null)
                {
                    var symbols = isStaticOrNamespace
                        ? model.LookupStaticMembers(dotPos + 1, container)
                        : model.LookupSymbols(dotPos + 1, container: container, includeReducedExtensionMethods: true);

                    AddSymbolGroupSuggestions(
                        symbols,
                        model,
                        dotPos + 1,
                        tokenStart,
                        replaceLen,
                        candidates);
                }
            }
        }
        else if (IsAfterNewKeyword(content, tokenStart, out var targetNewOffset))
        {
            // 2. Smart 'new ' type & target-typed completion
            var expectedType = TryInferTargetTypeForNew(root, model, targetNewOffset, cancellationToken);
            if (expectedType is INamedTypeSymbol namedExpected && namedExpected.TypeKind is TypeKind.Class or TypeKind.Struct)
            {
                var display = namedExpected.ToMinimalDisplayString(model, tokenStart);
                candidates[display] = new CompletionSuggestion(
                    display,
                    $"{display}($0)",
                    CompletionKind.Class,
                    $"Конструктор {namedExpected.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}",
                    "Целевой тип, выведенный Roslyn из контекста присваивания.",
                    ShortType: "target new",
                    BasePriority: 140,
                    ReplaceStartOffset: tokenStart,
                    ReplaceLength: replaceLen);
            }

            var typeSymbols = model.LookupNamespacesAndTypes(tokenStart);
            AddSymbolGroupSuggestions(typeSymbols, model, tokenStart, tokenStart, replaceLen, candidates);
        }
        else if (IsUsingDirectiveLine(content, tokenStart))
        {
            // 3. 'using System...' namespace completion
            var nsSymbols = model.LookupNamespacesAndTypes(tokenStart).OfType<INamespaceSymbol>();
            AddSymbolGroupSuggestions(nsSymbols, model, tokenStart, tokenStart, replaceLen, candidates);
        }
        else
        {
            // 4. Local scope symbols (locals, parameters, fields, methods, classes, BCL types)
            var scopeSymbols = model.LookupSymbols(tokenStart);
            AddSymbolGroupSuggestions(scopeSymbols, model, tokenStart, tokenStart, replaceLen, candidates);

            // 5. C# Snippets (cw, for, foreach, prop, try...)
            foreach (var (snipPrefix, template, summary) in CSharpSnippets)
            {
                var key = $"snippet:{snipPrefix}";
                candidates[key] = new CompletionSuggestion(
                    snipPrefix,
                    template,
                    CompletionKind.Snippet,
                    summary,
                    $"Сниппет кода C#:\n{template.Replace("$0", "|", StringComparison.Ordinal)}",
                    ShortType: "snippet",
                    BasePriority: 38,
                    ReplaceStartOffset: tokenStart,
                    ReplaceLength: replaceLen);
            }

            // 6. C# Keywords
            foreach (var kw in CSharpKeywords)
            {
                if (candidates.ContainsKey(kw))
                {
                    continue;
                }

                candidates[kw] = new CompletionSuggestion(
                    kw,
                    kw,
                    CompletionKind.Keyword,
                    $"Ключевое слово C# '{kw}'",
                    null,
                    ShortType: "keyword",
                    BasePriority: 12,
                    ReplaceStartOffset: tokenStart,
                    ReplaceLength: replaceLen);
            }
        }

        var ranked = CompletionMatcher.FilterAndRank(candidates.Values, prefix, maxItems: 120)
            .Select(r => r.Suggestion)
            .ToList();

        return Task.FromResult<IReadOnlyList<CompletionSuggestion>>(ranked);
    }

    public Task<SignatureHelpResult?> GetSignatureHelpAsync(
        string filePath,
        string content,
        int caretOffset,
        LanguageId language,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return Task.FromResult<SignatureHelpResult?>(null);
        }

        caretOffset = Math.Clamp(caretOffset, 0, content.Length);
        if (!TryFindEnclosingCallSite(content, caretOffset, out var openParenOffset, out var activeParamIndex))
        {
            return Task.FromResult<SignatureHelpResult?>(null);
        }

        var (compilation, tree) = CreateCompilation(filePath, content, includeImplicitUsings: true, cancellationToken);
        var model = compilation.GetSemanticModel(tree);
        var root = tree.GetRoot(cancellationToken);

        var methods = ResolveCallableOverloadsAtParen(root, model, content, openParenOffset, cancellationToken);
        if (methods.Count == 0)
        {
            return Task.FromResult<SignatureHelpResult?>(null);
        }

        var signatures = new List<SignatureInformation>(methods.Count);
        var bestSigIndex = 0;
        var bestParamDiff = int.MaxValue;

        for (var i = 0; i < methods.Count; i++)
        {
            var m = methods[i];
            var parameters = m.Parameters.Select(p =>
            {
                var pType = p.Type.ToMinimalDisplayString(model, openParenOffset);
                var defSuffix = p.HasExplicitDefaultValue ? $" = {FormatDefaultValue(p.ExplicitDefaultValue)}" : string.Empty;
                var refPrefix = p.RefKind switch
                {
                    RefKind.Ref => "ref ",
                    RefKind.Out => "out ",
                    RefKind.In => "in ",
                    _ => p.IsParams ? "params " : string.Empty
                };
                return new SignatureParameterInfo($"{refPrefix}{pType} {p.Name}{defSuffix}");
            }).ToList();

            var ret = m.MethodKind == MethodKind.Constructor
                ? m.ContainingType.ToMinimalDisplayString(model, openParenOffset)
                : $"{m.ReturnType.ToMinimalDisplayString(model, openParenOffset)} {m.ContainingType?.Name}.{m.Name}".TrimStart('.');

            var sigLabel = $"{ret}({string.Join(", ", parameters.Select(p => p.Label))})";
            var doc = ExtractXmlSummary(m.GetDocumentationCommentXml(cancellationToken: cancellationToken));
            signatures.Add(new SignatureInformation(sigLabel, parameters, doc));

            var acceptsCount = m.Parameters.Length >= activeParamIndex + 1 || (m.Parameters.Length > 0 && m.Parameters[^1].IsParams);
            if (acceptsCount)
            {
                var diff = Math.Abs(m.Parameters.Length - (activeParamIndex + 1));
                if (diff < bestParamDiff)
                {
                    bestParamDiff = diff;
                    bestSigIndex = i;
                }
            }
        }

        return Task.FromResult<SignatureHelpResult?>(new SignatureHelpResult(signatures, bestSigIndex, activeParamIndex));
    }

    public Task<HoverResult?> GetHoverAsync(
        string filePath,
        string content,
        int caretOffset,
        LanguageId language,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(content)) return Task.FromResult<HoverResult?>(null);

        caretOffset = Math.Clamp(caretOffset, 0, Math.Max(0, content.Length - 1));
        var (compilation, tree) = CreateCompilation(filePath, content, includeImplicitUsings: true, cancellationToken);
        var model = compilation.GetSemanticModel(tree);
        var root = tree.GetRoot(cancellationToken);

        var token = root.FindToken(caretOffset);
        var node = token.Parent;
        if (node is null) return Task.FromResult<HoverResult?>(null);

        var symbol = model.GetDeclaredSymbol(node, cancellationToken)
            ?? model.GetSymbolInfo(node, cancellationToken).Symbol
            ?? model.GetSymbolInfo(node, cancellationToken).CandidateSymbols.FirstOrDefault();

        if (symbol is null) return Task.FromResult<HoverResult?>(null);

        var signature = symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        var xmlDoc = ExtractXmlSummary(symbol.GetDocumentationCommentXml(cancellationToken: cancellationToken));
        var ns = symbol.ContainingNamespace is { IsGlobalNamespace: false }
            ? $"Namespace: {symbol.ContainingNamespace.ToDisplayString()}"
            : $"Kind: {symbol.Kind}";
        var fullDoc = string.IsNullOrWhiteSpace(xmlDoc) ? ns : $"{xmlDoc}\n{ns}";

        return Task.FromResult<HoverResult?>(new HoverResult(signature, fullDoc, EngineName));
    }

    public Task<DefinitionLocation?> GetDefinitionAsync(
        string filePath,
        string content,
        int caretOffset,
        LanguageId language,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(content)) return Task.FromResult<DefinitionLocation?>(null);

        caretOffset = Math.Clamp(caretOffset, 0, Math.Max(0, content.Length - 1));
        var (compilation, tree) = CreateCompilation(filePath, content, includeImplicitUsings: true, cancellationToken);
        var model = compilation.GetSemanticModel(tree);
        var root = tree.GetRoot(cancellationToken);

        var token = root.FindToken(caretOffset);
        var node = token.Parent;
        if (node is null) return Task.FromResult<DefinitionLocation?>(null);

        var symbol = model.GetSymbolInfo(node, cancellationToken).Symbol
            ?? model.GetDeclaredSymbol(node, cancellationToken);

        var sourceLoc = symbol?.Locations.FirstOrDefault(l => l.IsInSource && l.SourceTree != ImplicitUsingsTree);
        if (sourceLoc is null) return Task.FromResult<DefinitionLocation?>(null);

        var span = sourceLoc.GetLineSpan();
        return Task.FromResult<DefinitionLocation?>(new DefinitionLocation(
            string.IsNullOrWhiteSpace(span.Path) ? filePath : span.Path,
            span.StartLinePosition.Line + 1,
            span.StartLinePosition.Character + 1,
            symbol!.Name));
    }

    public Task<IReadOnlyList<QuickFixAction>> GetQuickFixesAsync(
        string filePath,
        string content,
        int caretOffset,
        IReadOnlyList<DiagnosticItem> diagnostics,
        LanguageId language,
        CancellationToken cancellationToken = default)
    {
        var fixes = new List<QuickFixAction>();

        foreach (var d in diagnostics)
        {
            if (d.Code == "CS1002")
            {
                var lineEnd = GetLineEndOffset(content, d.Line);
                fixes.Add(new QuickFixAction(
                    $"Добавить ';' в конце строки {d.Line}",
                    d.Code,
                    new TextEditPatch(lineEnd, 0, ";")));
            }
            else if (d.Code is "CS0103" or "CS0246")
            {
                if (d.Message.Contains("Console", StringComparison.Ordinal) && !content.Contains("using System;", StringComparison.Ordinal))
                {
                    fixes.Add(new QuickFixAction("Добавить 'using System;'", d.Code, new TextEditPatch(0, 0, "using System;\n")));
                }
                else if (d.Message.Contains("List", StringComparison.Ordinal) && !content.Contains("using System.Collections.Generic;", StringComparison.Ordinal))
                {
                    fixes.Add(new QuickFixAction("Добавить 'using System.Collections.Generic;'", d.Code, new TextEditPatch(0, 0, "using System.Collections.Generic;\n")));
                }
                else if (d.Message.Contains("Task", StringComparison.Ordinal) && !content.Contains("using System.Threading.Tasks;", StringComparison.Ordinal))
                {
                    fixes.Add(new QuickFixAction("Добавить 'using System.Threading.Tasks;'", d.Code, new TextEditPatch(0, 0, "using System.Threading.Tasks;\n")));
                }
            }
        }

        if (fixes.Count == 0 && !content.Contains("using System;", StringComparison.Ordinal))
        {
            fixes.Add(new QuickFixAction(
                "Добавить 'using System;' в начало файла",
                "ZOON001",
                new TextEditPatch(0, 0, "using System;\n")));
        }

        return Task.FromResult<IReadOnlyList<QuickFixAction>>(fixes);
    }

    private static void AddSymbolGroupSuggestions(
        IEnumerable<ISymbol> symbols,
        SemanticModel model,
        int displayPos,
        int replaceStart,
        int replaceLen,
        Dictionary<string, CompletionSuggestion> target)
    {
        foreach (var group in symbols
                     .Where(s => !s.IsImplicitlyDeclared && !s.Name.StartsWith('<'))
                     .Where(s => s is not IMethodSymbol { MethodKind: not (MethodKind.Ordinary or MethodKind.ReducedExtension) })
                     .GroupBy(s => s.Name, StringComparer.Ordinal))
        {
            var primary = group.First();
            if (target.ContainsKey(primary.Name))
            {
                continue;
            }

            var overloadCount = group.OfType<IMethodSymbol>().Count();
            var kind = MapSymbolKind(primary);
            var shortType = GetShortSymbolType(primary, model, displayPos);
            var detail = FormatSymbolDetail(primary, model, displayPos, overloadCount);
            var xmlSummary = ExtractXmlSummary(primary.GetDocumentationCommentXml());
            var priority = primary.Kind switch
            {
                SymbolKind.Local or SymbolKind.Parameter => 95,
                SymbolKind.Field or SymbolKind.Property => 75,
                SymbolKind.Method => 70,
                SymbolKind.NamedType => 50,
                SymbolKind.Namespace => 25,
                _ => 30
            };

            target[primary.Name] = new CompletionSuggestion(
                primary.Name,
                primary.Name,
                kind,
                detail,
                xmlSummary,
                ShortType: shortType,
                BasePriority: priority,
                ReplaceStartOffset: replaceStart,
                ReplaceLength: replaceLen);
        }
    }

    private static string GetShortSymbolType(ISymbol symbol, SemanticModel model, int pos) => symbol switch
    {
        IMethodSymbol m => m.ReturnType.ToMinimalDisplayString(model, pos),
        IPropertySymbol p => p.Type.ToMinimalDisplayString(model, pos),
        IFieldSymbol f => f.Type.ToMinimalDisplayString(model, pos),
        ILocalSymbol l => l.Type.ToMinimalDisplayString(model, pos),
        IParameterSymbol prm => prm.Type.ToMinimalDisplayString(model, pos),
        IEventSymbol ev => ev.Type.ToMinimalDisplayString(model, pos),
        INamedTypeSymbol nt => nt.TypeKind.ToString().ToLowerInvariant(),
        INamespaceSymbol => "namespace",
        _ => string.Empty
    };

    private static string FormatSymbolDetail(ISymbol symbol, SemanticModel model, int pos, int overloadCount)
    {
        var sig = symbol.ToMinimalDisplayString(model, pos);
        if (overloadCount > 1)
        {
            sig += $"  (+{overloadCount - 1} перегр.)";
        }
        return sig;
    }

    private static ExpressionSyntax? FindReceiverExpressionBeforeDot(SyntaxNode root, int dotOffset)
    {
        if (dotOffset <= 0) return null;
        var token = root.FindToken(dotOffset - 1);
        if (token.RawKind == 0) return null;

        ExpressionSyntax? best = null;
        foreach (var expr in token.Parent?.AncestorsAndSelf().OfType<ExpressionSyntax>() ?? [])
        {
            if (expr is MemberAccessExpressionSyntax ma && ma.OperatorToken.SpanStart == dotOffset)
            {
                return ma.Expression;
            }

            if (expr.Span.End <= dotOffset)
            {
                best = expr;
            }
        }

        return best;
    }

    private static bool IsStaticTypeReference(ExpressionSyntax expr, INamedTypeSymbol typeSym)
    {
        return expr switch
        {
            IdentifierNameSyntax id => string.Equals(id.Identifier.ValueText, typeSym.Name, StringComparison.Ordinal),
            PredefinedTypeSyntax => true,
            GenericNameSyntax gn => string.Equals(gn.Identifier.ValueText, typeSym.Name, StringComparison.Ordinal),
            MemberAccessExpressionSyntax ma => string.Equals(ma.Name.Identifier.ValueText, typeSym.Name, StringComparison.Ordinal),
            _ => false
        };
    }

    private static bool IsAfterNewKeyword(string content, int tokenStart, out int newOffset)
    {
        newOffset = -1;
        var idx = tokenStart - 1;
        while (idx >= 0 && (content[idx] == ' ' || content[idx] == '\t'))
        {
            idx--;
        }

        if (idx >= 2 && content[(idx - 2)..(idx + 1)] == "new" &&
            (idx - 3 < 0 || !char.IsLetterOrDigit(content[idx - 3])))
        {
            newOffset = idx - 2;
            return true;
        }

        return false;
    }

    private static ITypeSymbol? TryInferTargetTypeForNew(SyntaxNode root, SemanticModel model, int newKeywordOffset, CancellationToken ct)
    {
        var token = root.FindToken(newKeywordOffset);
        foreach (var node in token.Parent?.AncestorsAndSelf() ?? [])
        {
            if (node is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax varDecl } && !varDecl.Type.IsVar)
            {
                return model.GetTypeInfo(varDecl.Type, ct).Type;
            }
            if (node is EqualsValueClauseSyntax { Parent: PropertyDeclarationSyntax propDecl })
            {
                return model.GetTypeInfo(propDecl.Type, ct).Type;
            }
            if (node is AssignmentExpressionSyntax assign)
            {
                return model.GetTypeInfo(assign.Left, ct).Type;
            }
        }
        return null;
    }

    private static bool IsUsingDirectiveLine(string content, int tokenStart)
    {
        var lineStart = content.LastIndexOf('\n', Math.Max(0, tokenStart - 1)) + 1;
        var prefix = content[lineStart..tokenStart].TrimStart();
        return prefix.StartsWith("using ", StringComparison.Ordinal) && !prefix.Contains('(');
    }

    private static List<IMethodSymbol> ResolveCallableOverloadsAtParen(
        SyntaxNode root,
        SemanticModel model,
        string content,
        int openParenOffset,
        CancellationToken ct)
    {
        if (openParenOffset <= 0) return [];

        var tokenBefore = root.FindToken(Math.Max(0, openParenOffset - 1));
        var node = tokenBefore.Parent;
        if (node is null) return [];

        // Check 'new TypeName(' constructor call
        var objCreate = node.AncestorsAndSelf().OfType<BaseObjectCreationExpressionSyntax>().FirstOrDefault(o => o.ArgumentList?.OpenParenToken.SpanStart == openParenOffset);
        if (objCreate is not null)
        {
            var type = model.GetTypeInfo(objCreate, ct).Type as INamedTypeSymbol;
            if (type is not null)
            {
                return type.InstanceConstructors
                    .Where(c => c.DeclaredAccessibility == Accessibility.Public)
                    .OrderBy(c => c.Parameters.Length)
                    .ToList();
            }
        }

        var invocation = node.AncestorsAndSelf().OfType<InvocationExpressionSyntax>().FirstOrDefault(inv => inv.ArgumentList.OpenParenToken.SpanStart == openParenOffset);
        var targetExpr = invocation?.Expression ?? node.AncestorsAndSelf().OfType<ExpressionSyntax>().FirstOrDefault(e => e.Span.End <= openParenOffset);
        if (targetExpr is null) return [];

        var memberGroup = model.GetMemberGroup(targetExpr, ct).OfType<IMethodSymbol>().ToList();
        if (memberGroup.Count > 0)
        {
            return memberGroup.OrderBy(m => m.Parameters.Length).ToList();
        }

        var symInfo = model.GetSymbolInfo(targetExpr, ct);
        if (symInfo.Symbol is IMethodSymbol singleMethod)
        {
            return [singleMethod];
        }

        return symInfo.CandidateSymbols.OfType<IMethodSymbol>().OrderBy(m => m.Parameters.Length).ToList();
    }

    public static bool TryFindEnclosingCallSite(string text, int caretOffset, out int openParenOffset, out int activeParameterIndex)
    {
        openParenOffset = -1;
        activeParameterIndex = 0;

        var parenDepth = 0;
        var bracketDepth = 0;
        var braceDepth = 0;
        var commas = 0;

        for (var i = caretOffset - 1; i >= 0; i--)
        {
            var c = text[i];

            // Skip simple string/char literals backwards
            if (c is '"' or '\'')
            {
                var quote = c;
                i--;
                while (i >= 0 && (text[i] != quote || (i > 0 && text[i - 1] == '\\')))
                {
                    i--;
                }
                continue;
            }

            if (c == ')') parenDepth++;
            else if (c == ']') bracketDepth++;
            else if (c == '}') braceDepth++;
            else if (c == '[') { if (bracketDepth > 0) bracketDepth--; }
            else if (c == '{')
            {
                if (braceDepth > 0) braceDepth--;
                else return false; // Hit start of code block before any open '('
            }
            else if (c == ';' && parenDepth == 0 && bracketDepth == 0 && braceDepth == 0)
            {
                return false;
            }
            else if (c == ',' && parenDepth == 0 && bracketDepth == 0 && braceDepth == 0)
            {
                commas++;
            }
            else if (c == '(')
            {
                if (parenDepth > 0)
                {
                    parenDepth--;
                }
                else
                {
                    // Ensure '(' is preceded by an identifier or '>' (method/constructor call, not 'if (' or 'while (')
                    var prev = i - 1;
                    while (prev >= 0 && char.IsWhiteSpace(text[prev])) prev--;
                    if (prev < 0) return false;

                    var wordEnd = prev + 1;
                    var wordStart = prev;
                    if (text[prev] == '>')
                    {
                        openParenOffset = i;
                        activeParameterIndex = commas;
                        return true;
                    }

                    while (wordStart >= 0 && (char.IsLetterOrDigit(text[wordStart]) || text[wordStart] == '_'))
                    {
                        wordStart--;
                    }
                    var callee = text[(wordStart + 1)..wordEnd];
                    if (string.IsNullOrEmpty(callee) || callee is "if" or "for" or "foreach" or "while" or "switch" or "catch" or "using" or "lock" or "sizeof" or "typeof" or "nameof")
                    {
                        return false;
                    }

                    openParenOffset = i;
                    activeParameterIndex = commas;
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasNoExplicitSystemUsing(string content) =>
        !content.Contains("using System;", StringComparison.Ordinal);

    private static (CSharpCompilation Compilation, SyntaxTree Tree) CreateCompilation(
        string filePath,
        string content,
        bool includeImplicitUsings,
        CancellationToken ct)
    {
        var activeTree = CSharpSyntaxTree.ParseText(content, ParseOptions, path: filePath, cancellationToken: ct);
        var trees = new List<SyntaxTree>(8) { activeTree };

        if (includeImplicitUsings)
        {
            trees.Add(ImplicitUsingsTree);
        }

        // Include sibling .cs files from project folder for cross-file IntelliSense & Go-to-Definition
        if (!string.IsNullOrWhiteSpace(filePath) &&
            !filePath.StartsWith("virtual://", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(filePath))
        {
            try
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                {
                    var opts = new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        IgnoreInaccessible = true,
                        MaxRecursionDepth = 2,
                        AttributesToSkip = FileAttributes.ReparsePoint
                    };

                    var fullActive = Path.GetFullPath(filePath);
                    var count = 0;
                    foreach (var sibling in Directory.EnumerateFiles(dir, "*.cs", opts))
                    {
                        if (string.Equals(sibling, fullActive, StringComparison.OrdinalIgnoreCase) ||
                            sibling.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                            sibling.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var info = new FileInfo(sibling);
                        if (info.Length > 128 * 1024) continue;

                        trees.Add(CSharpSyntaxTree.ParseText(File.ReadAllText(sibling), ParseOptions, path: sibling, cancellationToken: ct));
                        if (++count >= 20) break;
                    }
                }
            }
            catch
            {
                // Ignore sibling read errors
            }
        }

        var compOpts = new CSharpCompilationOptions(
            OutputKind.ConsoleApplication,
            nullableContextOptions: NullableContextOptions.Enable);

        var comp = CSharpCompilation.Create("ZoonIntellisense", trees, PlatformReferences.Value, compOpts);
        return (comp, activeTree);
    }

    private static (string Prefix, int TokenStart, int DotPos) ExtractPrefixAndDot(string content, int caretOffset)
    {
        var start = caretOffset;
        while (start > 0 && (char.IsLetterOrDigit(content[start - 1]) || content[start - 1] is '_' or '@'))
        {
            start--;
        }

        var prefix = content[start..caretOffset];
        var back = start - 1;
        while (back >= 0 && (content[back] == ' ' || content[back] == '\t'))
        {
            back--;
        }
        var dotPos = back >= 0 && content[back] == '.' ? back : -1;
        return (prefix, start, dotPos);
    }

    private static string? ExtractXmlSummary(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
        {
            return null;
        }

        try
        {
            var doc = XDocument.Parse(xml);
            var summaryEl = doc.Descendants("summary").FirstOrDefault();
            if (summaryEl is null) return null;
            var raw = CollapseWhitespaceRegex().Replace(summaryEl.Value, " ").Trim();
            return string.IsNullOrWhiteSpace(raw) ? null : raw;
        }
        catch
        {
            return null;
        }
    }

    private static string FormatDefaultValue(object? val) => val switch
    {
        null => "null",
        string s => $"\"{s}\"",
        bool b => b ? "true" : "false",
        _ => val.ToString() ?? "default"
    };

    private static int GetLineEndOffset(string text, int line1Based)
    {
        var curLine = 1;
        for (var i = 0; i < text.Length; i++)
        {
            if (curLine == line1Based && text[i] is '\r' or '\n')
            {
                return i;
            }
            if (text[i] == '\n') curLine++;
        }
        return text.Length;
    }

    private static CompletionKind MapSymbolKind(ISymbol symbol) => symbol switch
    {
        IMethodSymbol => CompletionKind.Method,
        IPropertySymbol or IEventSymbol => CompletionKind.Property,
        IFieldSymbol f => f.ContainingType?.TypeKind == TypeKind.Enum ? CompletionKind.Enum : CompletionKind.Field,
        INamedTypeSymbol nt => nt.TypeKind == TypeKind.Enum ? CompletionKind.Enum : CompletionKind.Class,
        INamespaceSymbol => CompletionKind.Namespace,
        _ => CompletionKind.Variable
    };

    private static IReadOnlyList<MetadataReference> LoadReferences()
    {
        var refs = new List<MetadataReference>();
        var tpa = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
        if (!string.IsNullOrWhiteSpace(tpa))
        {
            foreach (var path in tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var name = Path.GetFileName(path);
                if (name.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("System.dll", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("mscorlib.dll", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("netstandard.dll", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Microsoft.CSharp.dll", StringComparison.OrdinalIgnoreCase))
                {
                    if (File.Exists(path)) refs.Add(MetadataReference.CreateFromFile(path));
                }
            }
        }
        return refs;
    }
}
