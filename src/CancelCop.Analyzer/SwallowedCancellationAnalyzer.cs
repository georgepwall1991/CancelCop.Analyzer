using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace CancelCop.Analyzer;

/// <summary>
/// Analyzer that detects a broad <c>catch</c> which swallows
/// <c>OperationCanceledException</c> — turning cancellation into a normal, handled path.
/// </summary>
/// <remarks>
/// <para>
/// <b>Rule ID:</b> CC019
/// </para>
/// <para>
/// <b>Why this matters:</b>
/// <c>OperationCanceledException</c> is how cooperative cancellation unwinds. A catch-all or
/// <c>catch (Exception)</c> over awaited work that does not rethrow treats a cancelled operation as
/// a generic failure (or silently succeeds), so callers awaiting the cancellation never see it and
/// shutdown logic misbehaves. The fix is a <c>when</c> filter that excludes cancellation, or
/// rethrowing it. Reported as <b>Info</b> because broad boundary handlers are sometimes intended.
/// </para>
/// <para>
/// <b>What it detects:</b> a <c>catch</c> with no exception type, or one catching
/// <c>System.Exception</c>, that has no <c>when</c> filter, whose <c>try</c> block contains an
/// <c>await</c> in the current function scope (including <c>await foreach</c> and
/// <c>await using</c>), and whose body does not propagate cancellation. Awaits owned by a nested
/// local or anonymous function do not execute as part of the <c>try</c> itself. Direct type-pattern
/// rethrows account for positive/negated polarity and overlap with the cancellation hierarchy.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// try { await DoAsync(token); }
/// catch (Exception ex)            // CC019 - also swallows OperationCanceledException
/// {
///     Log(ex);
/// }
/// </code>
/// </example>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public class SwallowedCancellationAnalyzer : DiagnosticAnalyzer
{
    /// <summary>
    /// The diagnostic ID for this analyzer rule.
    /// </summary>
    public const string DiagnosticId = "CC019";

    private static readonly LocalizableString Title = "Broad catch swallows OperationCanceledException";
    private static readonly LocalizableString MessageFormat = "This catch swallows OperationCanceledException; add a 'when' filter that excludes cancellation or rethrow it";
    private static readonly LocalizableString Description = "A catch-all or catch (Exception) over awaited work that does not rethrow treats cancellation as a normal error.";
    private const string Category = "Usage";

    private static readonly DiagnosticDescriptor Rule = new(
        DiagnosticId,
        Title,
        MessageFormat,
        Category,
        DiagnosticSeverity.Info,
        isEnabledByDefault: true,
        description: Description,
        helpLinkUri: DiagnosticHelp.LinkUri);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterSyntaxNodeAction(AnalyzeCatch, SyntaxKind.CatchClause);
    }

    private void AnalyzeCatch(SyntaxNodeAnalysisContext context)
    {
        var catchClause = (CatchClauseSyntax)context.Node;

        // A 'when' filter may already exclude cancellation; stay quiet to avoid second-guessing it.
        if (catchClause.Filter != null)
            return;

        // Only broad catches accidentally swallow cancellation: a catch-all, or catch (Exception).
        if (!CatchesEverything(catchClause, context.SemanticModel, context.CancellationToken))
            return;

        if (catchClause.Parent is not TryStatementSyntax tryStatement)
            return;

        // An earlier catch in the same try that catches cancellation and rethrows it lets
        // OperationCanceledException propagate before this broad catch can swallow it.
        if (EarlierCatchRethrowsCancellation(tryStatement, catchClause, context.SemanticModel, context.CancellationToken))
            return;

        // Cancellation can only surface where awaited work runs.
        if (!ContainsAwaitInCurrentScope(tryStatement.Block))
            return;

        // A rethrow lets cancellation propagate, so the catch is not swallowing it.
        if (RethrowsOrThrows(
                catchClause.Block,
                catchClause,
                context.SemanticModel,
                context.CancellationToken))
            return;

        context.ReportDiagnostic(Diagnostic.Create(Rule, catchClause.CatchKeyword.GetLocation()));
    }

    private static bool EarlierCatchRethrowsCancellation(
        TryStatementSyntax tryStatement,
        CatchClauseSyntax catchClause,
        SemanticModel semanticModel,
        System.Threading.CancellationToken cancellationToken)
    {
        if (semanticModel.Compilation.GetTypeByMetadataName("System.OperationCanceledException")
            is not { } cancellationException)
        {
            return false;
        }

        foreach (var earlier in tryStatement.Catches)
        {
            if (earlier == catchClause)
                break;

            if (earlier.Declaration?.Type is not { } typeSyntax)
                continue;

            if (semanticModel.GetTypeInfo(typeSyntax, cancellationToken).Type is not INamedTypeSymbol caughtType)
                continue;

            if (!CanMatch(cancellationException, caughtType))
                continue;

            if (!FilterMayCatchCancellation(earlier, cancellationException, semanticModel, cancellationToken))
                continue;

            if (RethrowsOrThrows(earlier.Block, earlier, semanticModel, cancellationToken))
                return true;
        }

        return false;
    }

    private static bool FilterMayCatchCancellation(
        CatchClauseSyntax catchClause,
        INamedTypeSymbol cancellationException,
        SemanticModel semanticModel,
        System.Threading.CancellationToken cancellationToken)
    {
        var filter = catchClause.Filter?.FilterExpression;
        if (filter == null)
            return true;

        if (catchClause.Declaration is not { } declaration ||
            semanticModel.GetDeclaredSymbol(declaration, cancellationToken) is not { } caughtException)
        {
            return true;
        }

        var result = EvaluateCancellationFilter(filter, caughtException, cancellationException, semanticModel, cancellationToken);
        return result is CancellationFilterResult.Includes or CancellationFilterResult.Unknown;
    }

    private enum CancellationFilterResult
    {
        // The filter never matches a cancellation exception.
        Excludes,

        // The filter matches some cancellation exceptions but not every one.
        Partial,

        // Every cancellation exception matches the filter.
        Includes,

        // The filter is not reasoned about; treat it as possibly matching cancellation.
        Unknown,
    }

    private static CancellationFilterResult EvaluateCancellationFilter(
        ExpressionSyntax condition,
        ISymbol caughtException,
        INamedTypeSymbol cancellationException,
        SemanticModel semanticModel,
        System.Threading.CancellationToken cancellationToken)
    {
        while (condition is ParenthesizedExpressionSyntax parenthesized)
            condition = parenthesized.Expression;

        if (condition is PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalNotExpression } logicalNot)
        {
            var operand = EvaluateCancellationFilter(logicalNot.Operand, caughtException, cancellationException, semanticModel, cancellationToken);
            return operand switch
            {
                CancellationFilterResult.Excludes => CancellationFilterResult.Includes,
                CancellationFilterResult.Includes => CancellationFilterResult.Excludes,
                CancellationFilterResult.Partial => CancellationFilterResult.Partial,
                _ => CancellationFilterResult.Unknown,
            };
        }

        if (condition is BinaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalAndExpression } logicalAnd)
        {
            var left = EvaluateCancellationFilter(logicalAnd.Left, caughtException, cancellationException, semanticModel, cancellationToken);
            var right = EvaluateCancellationFilter(logicalAnd.Right, caughtException, cancellationException, semanticModel, cancellationToken);
            if (left == CancellationFilterResult.Excludes || right == CancellationFilterResult.Excludes)
                return CancellationFilterResult.Excludes;
            if (left == CancellationFilterResult.Includes && right == CancellationFilterResult.Includes)
                return CancellationFilterResult.Includes;
            if (left == CancellationFilterResult.Unknown && right == CancellationFilterResult.Unknown)
                return CancellationFilterResult.Unknown;
            return CancellationFilterResult.Partial;
        }

        if (condition is BinaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalOrExpression } logicalOr)
        {
            var left = EvaluateCancellationFilter(logicalOr.Left, caughtException, cancellationException, semanticModel, cancellationToken);
            var right = EvaluateCancellationFilter(logicalOr.Right, caughtException, cancellationException, semanticModel, cancellationToken);
            if (left == CancellationFilterResult.Includes || right == CancellationFilterResult.Includes)
                return CancellationFilterResult.Includes;
            if (left == CancellationFilterResult.Excludes && right == CancellationFilterResult.Excludes)
                return CancellationFilterResult.Excludes;
            if (left == CancellationFilterResult.Unknown || right == CancellationFilterResult.Unknown)
                return CancellationFilterResult.Unknown;
            return CancellationFilterResult.Partial;
        }

        if (condition is BinaryExpressionSyntax
            {
                RawKind: (int)SyntaxKind.EqualsExpression or (int)SyntaxKind.NotEqualsExpression,
                Left: IdentifierNameSyntax nullIdentifier,
                Right: LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression },
            } nullCheck &&
            SymbolEqualityComparer.Default.Equals(
                semanticModel.GetSymbolInfo(nullIdentifier, cancellationToken).Symbol,
                caughtException))
        {
            return nullCheck.IsKind(SyntaxKind.EqualsExpression)
                ? CancellationFilterResult.Excludes
                : CancellationFilterResult.Includes;
        }

        if (condition is IsPatternExpressionSyntax isPattern &&
            isPattern.Expression is IdentifierNameSyntax patternIdentifier &&
            SymbolEqualityComparer.Default.Equals(
                semanticModel.GetSymbolInfo(patternIdentifier, cancellationToken).Symbol,
                caughtException))
        {
            var patternResult = EvaluatePattern(isPattern.Pattern, cancellationException, semanticModel, cancellationToken);
            if (patternResult is { } result)
                return result;
        }

        if (!TryGetTypeTest(condition, out var identifier, out var typeSyntax, out var isNegated) ||
            !SymbolEqualityComparer.Default.Equals(
                semanticModel.GetSymbolInfo(identifier, cancellationToken).Symbol,
                caughtException) ||
            semanticModel.GetSymbolInfo(typeSyntax, cancellationToken).Symbol is not INamedTypeSymbol testedType)
        {
            return CancellationFilterResult.Unknown;
        }

        // A recursive pattern's subpatterns can reject values of the tested type, so when the type
        // can match cancellation the outcome depends on the subpatterns: stay Unknown, as before
        // the type was read from the pattern. An empty `{ }` adds no restriction.
        var narrowed = condition is IsPatternExpressionSyntax
        {
            Pattern: RecursivePatternSyntax recursiveCondition
        } && HasNarrowingSubpatterns(recursiveCondition);
        var positive = !CanOverlapCancellationHierarchy(cancellationException, testedType)
            ? CancellationFilterResult.Excludes
            : !CanMatch(cancellationException, testedType)
                // A subtype of the cancellation exception never covers a plain
                // OperationCanceledException, with or without a narrowing subpattern.
                ? CancellationFilterResult.Partial
                : narrowed
                    ? CancellationFilterResult.Unknown
                    : CancellationFilterResult.Includes;

        if (!isNegated)
            return positive;

        return positive switch
        {
            CancellationFilterResult.Excludes => CancellationFilterResult.Includes,
            CancellationFilterResult.Includes => CancellationFilterResult.Excludes,
            CancellationFilterResult.Partial => CancellationFilterResult.Partial,
            _ => CancellationFilterResult.Unknown,
        };
    }

    private static bool ContainsAwaitInCurrentScope(SyntaxNode block)
    {
        return block.DescendantNodes(descendIntoChildren: child =>
                child is not LocalFunctionStatementSyntax &&
                child is not AnonymousFunctionExpressionSyntax)
            .Any(IsAwaitedOperation);
    }

    private static bool IsAwaitedOperation(SyntaxNode node)
    {
        return node switch
        {
            AwaitExpressionSyntax => true,
            CommonForEachStatementSyntax forEach =>
                forEach.AwaitKeyword.IsKind(SyntaxKind.AwaitKeyword),
            LocalDeclarationStatementSyntax declaration =>
                declaration.AwaitKeyword.IsKind(SyntaxKind.AwaitKeyword),
            UsingStatementSyntax usingStatement =>
                usingStatement.AwaitKeyword.IsKind(SyntaxKind.AwaitKeyword),
            _ => false,
        };
    }

    private static bool CatchesEverything(
        CatchClauseSyntax catchClause, SemanticModel semanticModel, System.Threading.CancellationToken cancellationToken)
    {
        // No declaration => `catch { }`, which catches everything.
        if (catchClause.Declaration?.Type is not { } typeSyntax)
            return true;

        var type = semanticModel.GetTypeInfo(typeSyntax, cancellationToken).Type;
        return type?.Name == "Exception" &&
               type.ContainingNamespace?.ToDisplayString() == "System";
    }

    private static bool RethrowsOrThrows(
        SyntaxNode? block,
        CatchClauseSyntax catchClause,
        SemanticModel semanticModel,
        System.Threading.CancellationToken cancellationToken)
    {
        if (block == null)
            return false;

        // Descend, but not into nested functions whose throws belong to a different scope.
        foreach (var node in block.DescendantNodes(descendIntoChildren: child =>
                     child is not LocalFunctionStatementSyntax &&
                     child is not AnonymousFunctionExpressionSyntax))
        {
            if ((node is ThrowStatementSyntax or ThrowExpressionSyntax) &&
                !IsRestrictedToUnrelatedException(node, catchClause, semanticModel, cancellationToken))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsRestrictedToUnrelatedException(
        SyntaxNode throwNode,
        CatchClauseSyntax catchClause,
        SemanticModel semanticModel,
        System.Threading.CancellationToken cancellationToken)
    {
        if (catchClause.Declaration is not { } declaration ||
            semanticModel.GetDeclaredSymbol(declaration, cancellationToken) is not { } caughtException ||
            semanticModel.Compilation.GetTypeByMetadataName("System.OperationCanceledException")
                is not { } cancellationException)
        {
            return false;
        }

        foreach (var ifStatement in throwNode.Ancestors().OfType<IfStatementSyntax>())
        {
            if (!ifStatement.Statement.Span.Contains(throwNode.Span) ||
                !TryGetTypeTest(
                    ifStatement.Condition,
                    out var identifier,
                    out var typeSyntax,
                    out var isNegated) ||
                !SymbolEqualityComparer.Default.Equals(
                    semanticModel.GetSymbolInfo(identifier, cancellationToken).Symbol,
                    caughtException) ||
                semanticModel.GetSymbolInfo(typeSyntax, cancellationToken).Symbol is not INamedTypeSymbol testedType)
            {
                continue;
            }

            var restrictsCancellation = isNegated
                ? CanOverlapCancellationHierarchy(cancellationException, testedType)
                : !CanMatch(cancellationException, testedType);
            if (restrictsCancellation)
            {
                return true;
            }
        }

        return false;
    }

    private static CancellationFilterResult? EvaluatePattern(
        PatternSyntax pattern,
        INamedTypeSymbol cancellationException,
        SemanticModel semanticModel,
        System.Threading.CancellationToken cancellationToken)
    {
        if (pattern is ParenthesizedPatternSyntax parenthesizedPattern)
            return EvaluatePattern(parenthesizedPattern.Pattern, cancellationException, semanticModel, cancellationToken);

        if (pattern is UnaryPatternSyntax { RawKind: (int)SyntaxKind.NotPattern } notPattern)
        {
            var inner = EvaluatePattern(notPattern.Pattern, cancellationException, semanticModel, cancellationToken);
            if (inner is not { } innerResult)
                return null;
            return innerResult switch
            {
                CancellationFilterResult.Excludes => CancellationFilterResult.Includes,
                CancellationFilterResult.Includes => CancellationFilterResult.Excludes,
                CancellationFilterResult.Partial => CancellationFilterResult.Partial,
                _ => CancellationFilterResult.Unknown,
            };
        }

        if (pattern is BinaryPatternSyntax binaryPattern &&
            (binaryPattern.IsKind(SyntaxKind.OrPattern) || binaryPattern.IsKind(SyntaxKind.AndPattern)))
        {
            var left = EvaluatePattern(binaryPattern.Left, cancellationException, semanticModel, cancellationToken);
            var right = EvaluatePattern(binaryPattern.Right, cancellationException, semanticModel, cancellationToken);
            if (left is not { } leftResult || right is not { } rightResult)
            {
                // An unrecognized operand is Unknown, but a decisive Excludes in an `and`
                // conjunction still proves cancellation cannot satisfy the pattern, and a
                // decisive Includes in an `or` disjunction still proves it can.
                if (binaryPattern.IsKind(SyntaxKind.AndPattern) &&
                    (left == CancellationFilterResult.Excludes || right == CancellationFilterResult.Excludes))
                {
                    return CancellationFilterResult.Excludes;
                }
                if (binaryPattern.IsKind(SyntaxKind.OrPattern) &&
                    (left == CancellationFilterResult.Includes || right == CancellationFilterResult.Includes))
                {
                    return CancellationFilterResult.Includes;
                }

                return null;
            }

            if (binaryPattern.IsKind(SyntaxKind.OrPattern))
            {
                if (leftResult == CancellationFilterResult.Includes || rightResult == CancellationFilterResult.Includes)
                    return CancellationFilterResult.Includes;
                if (leftResult == CancellationFilterResult.Excludes && rightResult == CancellationFilterResult.Excludes)
                    return CancellationFilterResult.Excludes;
                if (leftResult == CancellationFilterResult.Unknown || rightResult == CancellationFilterResult.Unknown)
                    return CancellationFilterResult.Unknown;
                return CancellationFilterResult.Partial;
            }

            if (leftResult == CancellationFilterResult.Excludes || rightResult == CancellationFilterResult.Excludes)
                return CancellationFilterResult.Excludes;
            if (leftResult == CancellationFilterResult.Includes && rightResult == CancellationFilterResult.Includes)
                return CancellationFilterResult.Includes;
            return CancellationFilterResult.Partial;
        }

        SyntaxNode? typeSyntax;
        var isNegated = false;
        var narrowed = false;
        switch (pattern)
        {
            case TypePatternSyntax typePattern:
                typeSyntax = typePattern.Type;
                break;
            case DeclarationPatternSyntax declarationPattern:
                typeSyntax = declarationPattern.Type;
                break;
            case RecursivePatternSyntax { Type: { } recursivePatternType } recursive:
                typeSyntax = recursivePatternType;
                narrowed = HasNarrowingSubpatterns(recursive);
                break;
            case ConstantPatternSyntax constantPattern:
                // `ex is null` can never match the caught exception; classify the
                // constant before resolving a type symbol from the literal.
                if (constantPattern.Expression.IsKind(SyntaxKind.NullLiteralExpression))
                    return CancellationFilterResult.Excludes;
                typeSyntax = constantPattern.Expression;
                break;
            default:
                return null;
        }

        if (semanticModel.GetSymbolInfo(typeSyntax, cancellationToken).Symbol is not INamedTypeSymbol testedType)
            return null;

        var positive = !CanOverlapCancellationHierarchy(cancellationException, testedType)
            ? CancellationFilterResult.Excludes
            : !CanMatch(cancellationException, testedType)
                // A subtype of the cancellation exception never covers a plain
                // OperationCanceledException, with or without a narrowing subpattern.
                ? CancellationFilterResult.Partial
                : narrowed
                    ? CancellationFilterResult.Unknown
                    : CancellationFilterResult.Includes;
        if (!isNegated)
            return positive;
        return positive switch
        {
            CancellationFilterResult.Excludes => CancellationFilterResult.Includes,
            CancellationFilterResult.Includes => CancellationFilterResult.Excludes,
            CancellationFilterResult.Partial => CancellationFilterResult.Partial,
            _ => CancellationFilterResult.Unknown,
        };
    }

    private static bool HasNarrowingSubpatterns(RecursivePatternSyntax pattern)
    {
        return pattern.PositionalPatternClause is { Subpatterns.Count: > 0 } ||
               pattern.PropertyPatternClause is { Subpatterns.Count: > 0 };
    }

    private static bool TryGetTypeTest(
        ExpressionSyntax condition,
        out IdentifierNameSyntax identifier,
        out SyntaxNode typeSyntax,
        out bool isNegated)
    {
        if (condition is IsPatternExpressionSyntax
            {
                Expression: IdentifierNameSyntax patternIdentifier,
                Pattern: TypePatternSyntax typePattern,
            })
        {
            identifier = patternIdentifier;
            typeSyntax = typePattern.Type;
            isNegated = false;
            return true;
        }

        if (condition is IsPatternExpressionSyntax
            {
                Expression: IdentifierNameSyntax declarationPatternIdentifier,
                Pattern: DeclarationPatternSyntax declarationPattern,
            })
        {
            identifier = declarationPatternIdentifier;
            typeSyntax = declarationPattern.Type;
            isNegated = false;
            return true;
        }

        if (condition is IsPatternExpressionSyntax
            {
                Expression: IdentifierNameSyntax negatedPatternIdentifier,
                Pattern: UnaryPatternSyntax
                {
                    RawKind: (int)SyntaxKind.NotPattern,
                    Pattern: ConstantPatternSyntax negatedTypePattern,
                },
            })
        {
            identifier = negatedPatternIdentifier;
            typeSyntax = negatedTypePattern.Expression;
            isNegated = true;
            return true;
        }

        if (condition is IsPatternExpressionSyntax
            {
                Expression: IdentifierNameSyntax recursivePatternIdentifier,
                Pattern: RecursivePatternSyntax { Type: { } recursivePatternType },
            })
        {
            // `ex is IOException { HResult: 5 }`: the explicit type bounds what can match, while
            // the subpattern can only narrow it further (see EvaluateCancellationFilter).
            identifier = recursivePatternIdentifier;
            typeSyntax = recursivePatternType;
            isNegated = false;
            return true;
        }

        if (condition is BinaryExpressionSyntax
            {
                RawKind: (int)SyntaxKind.IsExpression,
                Left: IdentifierNameSyntax binaryIdentifier,
                Right: TypeSyntax binaryType,
            })
        {
            identifier = binaryIdentifier;
            typeSyntax = binaryType;
            isNegated = false;
            return true;
        }

        identifier = null!;
        typeSyntax = null!;
        isNegated = false;
        return false;
    }

    private static bool CanOverlapCancellationHierarchy(
        INamedTypeSymbol cancellationException,
        INamedTypeSymbol testedType)
    {
        return CanMatch(cancellationException, testedType) ||
               CanMatch(testedType, cancellationException) ||
               testedType.TypeKind == TypeKind.Interface && !cancellationException.IsSealed;
    }

    private static bool CanMatch(INamedTypeSymbol sourceType, INamedTypeSymbol testedType)
    {
        for (var current = sourceType; current != null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, testedType))
            {
                return true;
            }
        }

        return sourceType.AllInterfaces.Any(interfaceType =>
            SymbolEqualityComparer.Default.Equals(interfaceType, testedType));
    }
}
