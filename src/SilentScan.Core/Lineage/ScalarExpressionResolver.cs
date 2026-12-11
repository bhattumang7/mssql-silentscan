using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Diagnostics;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;
using SilentScan.Core.Common;

namespace SilentScan.Core.Lineage;

public static class ScalarExpressionResolver
{
    internal readonly record struct ExpressionContext(
        IReadOnlyList<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)> ScopeChain,
        string SourcePath,
        SkipLedger? Ledger,
        IReadOnlyDictionary<string, SqlType>? TypeAliases,
        DatabaseCatalog? Catalog = null,
        IReadOnlyDictionary<string, SqlType?>? Variables = null,
        Func<ScalarSubquery, SqlType?>? ResolveSubquery = null);

    public static ColumnProvenance Resolve(
        ScalarExpression expression,
        IReadOnlyDictionary<string, ScopeEntry> scope,
        IReadOnlyList<ScopeEntry> orderedRelations,
        string sourcePath,
        SkipLedger? ledger = null,
        IReadOnlyDictionary<string, SqlType>? typeAliases = null,
        DatabaseCatalog? catalog = null) =>
        Resolve(expression, new ExpressionContext([(scope, orderedRelations)], sourcePath, ledger, typeAliases, catalog));

    internal static ColumnProvenance Resolve(
        ScalarExpression expression,
        IReadOnlyList<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)> scopeChain,
        string sourcePath,
        SkipLedger? ledger,
        IReadOnlyDictionary<string, SqlType>? typeAliases,
        DatabaseCatalog? catalog) =>
        Resolve(expression, new ExpressionContext(scopeChain, sourcePath, ledger, typeAliases, catalog));

    public readonly record struct ScalarTypeContext(
        SkipLedger? Ledger,
        IReadOnlyDictionary<string, SqlType>? TypeAliases,
        DatabaseCatalog? Catalog,
        IReadOnlyDictionary<string, SqlType?>? Variables = null,
        Func<ScalarSubquery, SqlType?>? ResolveSubquery = null);

    public static SqlType? ResolveScalarType(
        ScalarExpression expression,
        IReadOnlyList<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)> scopeChain,
        string sourcePath,
        ScalarTypeContext context) =>
        ColumnProvenanceAnalysis.TryGetScalarType(
            Resolve(
                expression,
                new ExpressionContext(
                    scopeChain, sourcePath, context.Ledger, context.TypeAliases, context.Catalog, context.Variables, context.ResolveSubquery)));

    private static ColumnProvenance Resolve(ScalarExpression expression, ExpressionContext context) => expression switch
    {
        ColumnReferenceExpression columnRef => ResolveColumnReference(columnRef, context.ScopeChain, context.SourcePath, context.Ledger, context.Catalog),
        VariableReference variableRef => ResolveVariableReference(variableRef, context),
        GlobalVariableExpression globalVariable => ResolveGlobalVariableExpression(globalVariable, context),
        ParameterlessCall parameterless when BuiltinFunctionTypeResolver.ResolveParameterlessCall(parameterless.ParameterlessCallType) is { } parameterlessType =>
            new ColumnProvenance.Expression(parameterlessType, Inputs: [], context.SourcePath, parameterless.StartLine),
        NextValueForExpression nextValue => ResolveNextValueFor(nextValue, context),
        ScalarSubquery scalarSubquery => ResolveScalarSubquery(scalarSubquery, context),
        CastCall castCall => ResolveCastOrConvert(castCall, castCall.DataType, castCall.Parameter, context),
        ConvertCall convertCall => ResolveCastOrConvert(convertCall, convertCall.DataType, convertCall.Parameter, context),
        Literal literal => new ColumnProvenance.Expression(LiteralTypeResolver.Resolve(literal), Inputs: []),

        ParenthesisExpression or UnaryExpression or BinaryExpression
            or CoalesceExpression or NullIfExpression or IIfCall
            or SearchedCaseExpression or SimpleCaseExpression
            or TryCastCall or TryConvertCall or ParseCall or TryParseCall
            or LeftFunctionCall or RightFunctionCall or AtTimeZoneCall
            or OdbcFunctionCall or PartitionFunctionCall or IdentityFunctionCall =>
            ResolveTypedExpression(expression, context),

        FunctionCall functionCall => ResolveFunctionCall(functionCall, context),

        _ => ResolveGenericExpression(expression, context),
    };

    private static ColumnProvenance ResolveVariableReference(VariableReference variableRef, ExpressionContext context) =>
        context.Variables?.GetValueOrDefault(variableRef.Name) is { } type
            ? new ColumnProvenance.Declared(type)
            : ResolveGenericExpression(variableRef, context);

    private static ColumnProvenance.Expression ResolveGlobalVariableExpression(GlobalVariableExpression globalVariable, ExpressionContext context)
    {
        var type = BuiltinFunctionTypeResolver.ResolveGlobalVariable(globalVariable.Name);
        return type is null
            ? ResolveGenericExpression(globalVariable, context)
            : new ColumnProvenance.Expression(type, Inputs: [], context.SourcePath, globalVariable.StartLine);
    }

    private static ColumnProvenance.Expression ResolveNextValueFor(NextValueForExpression nextValue, ExpressionContext context) =>
        context.Catalog is { } catalog && catalog.TryGetSequenceType(SchemaObjectNameHelper.Qualify(nextValue.SequenceName), out var sequenceType)
            ? new ColumnProvenance.Expression(sequenceType, Inputs: [], context.SourcePath, nextValue.StartLine)
            : ResolveGenericExpression(nextValue, context);

    private static ColumnProvenance.Expression ResolveScalarSubquery(ScalarSubquery scalarSubquery, ExpressionContext context)
    {
        var type = context.ResolveSubquery?.Invoke(scalarSubquery);
        return type is null
            ? ResolveGenericExpression(scalarSubquery, context)
            : new ColumnProvenance.Expression(type, Inputs: [], context.SourcePath, scalarSubquery.StartLine);
    }

    private static ColumnProvenance.Expression ResolveFunctionCall(FunctionCall functionCall, ExpressionContext context)
    {
        var inputs = CollectColumnInputs(functionCall, context);
        var name = functionCall.FunctionName.Value;

        if (TryResolveMethodTarget(functionCall.CallTarget, context) is { } methodTarget)
        {
            if (methodTarget.Provenance is { } targetProvenance)
            {
                inputs.Add(targetProvenance);
            }

            var methodType = MethodCallTypeResolver.Resolve(methodTarget.Type, name, functionCall.Parameters, context.TypeAliases);
            return new ColumnProvenance.Expression(methodType, inputs, context.SourcePath, functionCall.StartLine);
        }

        if (functionCall.ReturnType is [var returnTypeRef] && ExpressionTypeInferencer.IsJsonReturningFunction(name))
        {
            var returningType = SqlTypeReferenceResolver.Resolve(
                returnTypeRef, columnCollation: null, context.TypeAliases, unsizedStringOrBinaryDefaultLength: 30);
            if (returningType is { IsStringFamily: true, Collation: null } && context.Catalog?.DefaultCollation is { } defaultCollation)
            {
                returningType = returningType with { Collation = defaultCollation with { Source = CollationSource.CoercibleDefault } };
            }

            return new ColumnProvenance.Expression(returningType, inputs, context.SourcePath, functionCall.StartLine);
        }

        if (string.Equals(name, "STRING_AGG", StringComparison.OrdinalIgnoreCase) && functionCall.Parameters.Count == 2)
        {
            var valueType = ColumnProvenanceAnalysis.TryGetScalarType(Resolve(functionCall.Parameters[0], context));
            var separatorType = ColumnProvenanceAnalysis.TryGetScalarType(Resolve(functionCall.Parameters[1], context));
            var aggType = BuiltinFunctionTypeResolver.ResolveStringAggResult(valueType, separatorType);
            return new ColumnProvenance.Expression(aggType, inputs, context.SourcePath, functionCall.StartLine);
        }

        if (BuiltinFunctionTypeResolver.TryGetArgumentTypeIndex(name) is { } argumentIndex && functionCall.Parameters.Count > argumentIndex)
        {
            var argumentType = ColumnProvenanceAnalysis.TryGetScalarType(Resolve(functionCall.Parameters[argumentIndex], context));
            var adjustedType = BuiltinFunctionTypeResolver.AdjustArgumentTypeFunctionResult(name, argumentType);
            argumentType = BuiltinFunctionTypeResolver.PromoteForUnicodeOperand(
                name, functionCall.Parameters, DerivedResultFunctionTypes.NarrowToLiteralLength(name, functionCall.Parameters, argumentType, adjustedType),
                parameter => ColumnProvenanceAnalysis.TryGetScalarType(Resolve(parameter, context)));
            return new ColumnProvenance.Expression(argumentType, inputs, context.SourcePath, functionCall.StartLine);
        }

        if (BuiltinFunctionTypeResolver.TryGetMaxWidenedArgumentIndex(name) is { } maxWidenedIndex)
        {
            var decidingType = functionCall.Parameters.Count > maxWidenedIndex
                ? ColumnProvenanceAnalysis.TryGetScalarType(Resolve(functionCall.Parameters[maxWidenedIndex], context))
                : null;
            return new ColumnProvenance.Expression(BuiltinFunctionTypeResolver.ResolveMaxWidenedReturnType(decidingType), inputs, context.SourcePath, functionCall.StartLine);
        }

        var fixedType = SupplementaryCharacters.NcharResult(name, functionCall.Parameters, context.Catalog?.DefaultCollation)
            ?? BuiltinFunctionTypeResolver.ResolveFixedReturnType(name);
        if (fixedType is not null)
        {
            return new ColumnProvenance.Expression(fixedType, inputs, context.SourcePath, functionCall.StartLine);
        }

        if (context.Catalog is { } catalog)
        {
            var qualifiedName = SchemaObjectNameHelper.QualifyFunctionCall(functionCall);
            if (catalog.TryGetScalarFunctionReturnType(qualifiedName, out var udfType))
            {
                return new ColumnProvenance.Expression(udfType, inputs, context.SourcePath, functionCall.StartLine);
            }
        }

        var derivedType = ExpressionTypeInferencer.Resolve(
            functionCall,
            sub => ReferenceEquals(sub, functionCall) ? null : ColumnProvenanceAnalysis.TryGetScalarType(Resolve(sub, context)),
            context.TypeAliases);
        return new ColumnProvenance.Expression(derivedType, inputs, context.SourcePath, functionCall.StartLine);
    }

    public readonly record struct MethodCallType(SqlType? TargetType, SqlType? ResultType);

    public static MethodCallType? TryResolveMethodCall(
        FunctionCall functionCall,
        IReadOnlyList<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)> scopeChain,
        string sourcePath,
        ScalarTypeContext context)
    {
        var expressionContext = new ExpressionContext(
            scopeChain, sourcePath, context.Ledger, context.TypeAliases, context.Catalog, context.Variables, context.ResolveSubquery);
        return TryResolveMethodTarget(functionCall.CallTarget, expressionContext) is { } target
            ? new MethodCallType(target.Type, MethodCallTypeResolver.Resolve(target.Type, functionCall.FunctionName.Value, functionCall.Parameters, context.TypeAliases))
            : null;
    }

    private readonly record struct MethodTarget(SqlType? Type, ColumnProvenance? Provenance);

    private static MethodTarget? TryResolveMethodTarget(CallTarget? callTarget, ExpressionContext context)
    {
        switch (callTarget)
        {
            case ExpressionCallTarget expressionTarget:
                return new MethodTarget(ColumnProvenanceAnalysis.TryGetScalarType(Resolve(expressionTarget.Expression, context)), Provenance: null);

            case UserDefinedTypeCallTarget typeTarget:
                return new MethodTarget(MethodCallTypeResolver.ResolveTypeName(typeTarget.SchemaObjectName, context.TypeAliases), Provenance: null);

            case MultiPartIdentifierCallTarget multiPartTarget:
                var columnProvenance = ResolveColumnReference(
                    new ColumnReferenceExpression { ColumnType = ColumnType.Regular, MultiPartIdentifier = multiPartTarget.MultiPartIdentifier },
                    context.ScopeChain, context.SourcePath, ledger: null, context.Catalog);
                return columnProvenance is ColumnProvenance.Unknown
                    ? null
                    : new MethodTarget(ColumnProvenanceAnalysis.TryGetScalarType(columnProvenance), columnProvenance);

            default:
                return null;
        }
    }

    private static ColumnProvenance.Expression ResolveTypedExpression(ScalarExpression expression, ExpressionContext context)
    {
        var inputs = CollectColumnInputs(expression, context);
        var inferredType = ExpressionTypeInferencer.Resolve(
            expression, sub => ColumnProvenanceAnalysis.TryGetScalarType(Resolve(sub, context)), context.TypeAliases);
        return new ColumnProvenance.Expression(inferredType, inputs, context.SourcePath, expression.StartLine);
    }

    private static ColumnProvenance ResolveCastOrConvert(PrimaryExpression cast, DataTypeReference dataType, ScalarExpression parameter, ExpressionContext context)
    {
        var line = cast.StartLine;
        var resolved = SqlTypeReferenceResolver.Resolve(dataType, columnCollation: null, context.TypeAliases, unsizedStringOrBinaryDefaultLength: 30);
        if (resolved is not { } type)
        {
            context.Ledger?.Record(AnalysisPass.Lineage, context.SourcePath, line, dataType.StartColumn, "CAST/CONVERT", "target type could not be resolved");
            return new ColumnProvenance.Unknown("CAST/CONVERT target type could not be resolved");
        }

        var inner = Resolve(parameter, context);

        if (type.IsStringFamily && ColumnProvenanceAnalysis.TryGetScalarType(inner) is { IsStringFamily: true, Collation: { } innerCollation })
        {
            type = type with { Collation = innerCollation };
        }

        return new ColumnProvenance.Cast(type, inner, context.SourcePath, line, HasStyle: cast is ConvertCall { Style: not null }, ExplicitCollation: cast.Collation?.Value);
    }

    private static ColumnProvenance.Expression ResolveGenericExpression(ScalarExpression expression, ExpressionContext context) =>
        new(InferredType: null, CollectColumnInputs(expression, context), context.SourcePath, expression.StartLine);

    private static List<ColumnProvenance> CollectColumnInputs(ScalarExpression expression, ExpressionContext context)
    {
        var collector = new ColumnReferenceCollector();
        expression.Accept(collector);
        return collector.References.Select(columnRef => ResolveColumnReference(columnRef, context.ScopeChain, context.SourcePath, context.Ledger, context.Catalog)).ToList();
    }

    private sealed class ColumnReferenceCollector : TSqlFragmentVisitor
    {
        public List<ColumnReferenceExpression> References { get; } = [];

        public override void Visit(ColumnReferenceExpression node)
        {
            if (node.MultiPartIdentifier is { Identifiers.Count: > 0 })
            {
                References.Add(node);
            }
        }

        public override void ExplicitVisit(ScalarSubquery node)
        {
            _ = node;
        }
    }

    internal static ColumnProvenance ResolveColumnReference(
        ColumnReferenceExpression columnRef, IReadOnlyDictionary<string, ScopeEntry> scope, IReadOnlyList<ScopeEntry> orderedRelations, string sourcePath,
        SkipLedger? ledger, DatabaseCatalog? catalog = null) =>
        ResolveColumnReference(columnRef, [(scope, orderedRelations)], sourcePath, ledger, catalog);

    internal static ColumnProvenance ResolveColumnReference(
        ColumnReferenceExpression columnRef,
        IReadOnlyList<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)> scopeChain,
        string sourcePath,
        SkipLedger? ledger,
        DatabaseCatalog? catalog = null)
    {
        ColumnProvenance.Unknown Unresolved(string reason)
        {
            ledger?.Record(AnalysisPass.Lineage, sourcePath, columnRef.StartLine, columnRef.StartColumn, "column reference", reason);
            return new ColumnProvenance.Unknown(reason);
        }

        if (columnRef.MultiPartIdentifier is not { Identifiers.Count: > 0 })
        {
            return Unresolved($"'{columnRef.ColumnType}' pseudo-column is not resolved by name lookup");
        }

        var identifiers = columnRef.MultiPartIdentifier.Identifiers;
        var columnName = identifiers[^1].Value;
        var identifierComparer = catalog?.IdentifierComparer;

        if (identifiers.Count >= 2)
        {
            var qualifier = identifiers[^2].Value;
            foreach (var (byAlias, _) in scopeChain)
            {
                if (!byAlias.TryGetValue(qualifier, out var entry))
                {
                    continue;
                }

                var column = entry.Relation.FindColumn(columnName, identifierComparer);
                if (column is null && entry.Relation.Columns.Count == 0)
                {
                    return new ColumnProvenance.Unknown($"column '{columnName}' not found on '{qualifier}'{DescribeRelation(entry.Relation)}");
                }

                return column is null
                    ? Unresolved($"column '{columnName}' not found on '{qualifier}'{DescribeRelation(entry.Relation)}")
                    : ApplyExplicitCollate(columnRef, BumpDepthIfViewLayer(column.Provenance, entry.IsViewLayer), sourcePath);
            }

            if (identifiers.Count >= 3)
            {
                var prefixIdentifiers = new MultiPartIdentifier();
                for (var i = 0; i < identifiers.Count - 1; i++)
                {
                    prefixIdentifiers.Identifiers.Add(identifiers[i]);
                }

                var prefixProvenance = ResolveColumnReference(
                    new ColumnReferenceExpression { ColumnType = ColumnType.Regular, MultiPartIdentifier = prefixIdentifiers },
                    scopeChain, sourcePath, ledger: null, catalog);
                if (MethodCallTypeResolver.ResolveProperty(ColumnProvenanceAnalysis.TryGetScalarType(prefixProvenance), columnName) is { } propertyType)
                {
                    return new ColumnProvenance.Expression(propertyType, [prefixProvenance], sourcePath, columnRef.StartLine);
                }
            }

            return Unresolved($"unknown table alias '{qualifier}'");
        }

        foreach (var (_, ordered) in scopeChain)
        {
            var matches = ordered
                .Select(entry => (Entry: entry, Column: entry.Relation.FindColumn(columnName, identifierComparer)))
                .Where(m => m.Column is not null)
                .ToList();

            if (matches.Count == 1)
            {
                return ApplyExplicitCollate(columnRef, BumpDepthIfViewLayer(matches[0].Column!.Provenance, matches[0].Entry.IsViewLayer), sourcePath);
            }

            if (matches.Count > 1)
            {
                return Unresolved($"column '{columnName}' is ambiguous across the FROM scope");
            }

            if (matches.Count == 0 && HoldsRelationWithUnknownColumns(ordered))
            {
                break;
            }
        }

        if (scopeChain.Any(level => HoldsRelationWithUnknownColumns(level.Ordered)))
        {
            return new ColumnProvenance.Unknown($"column '{columnName}' not found in FROM scope, which holds a relation whose columns are unknown");
        }

        return Unresolved($"column '{columnName}' not found in FROM scope");
    }

    private static bool HoldsRelationWithUnknownColumns(IReadOnlyList<ScopeEntry> relations) =>
        relations.Any(entry => entry.Relation.Columns.Count == 0);

    private static string DescribeRelation(ResolvedRelation relation) =>
        relation.QualifiedName is { Length: > 0 } name
            ? $" (relation '{name}' exposes {relation.Columns.Count} columns)"
            : $" (derived relation exposes {relation.Columns.Count} columns)";

    internal static (string RelationQualifiedName, string ExposedColumnName)? TryResolveImmediateRelation(
        ColumnReferenceExpression columnRef,
        IReadOnlyList<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)> scopeChain,
        DatabaseCatalog? catalog = null)
    {
        if (columnRef.MultiPartIdentifier is not { Identifiers.Count: > 0 })
        {
            return null;
        }

        var identifiers = columnRef.MultiPartIdentifier.Identifiers;
        var columnName = identifiers[^1].Value;
        var identifierComparer = catalog?.IdentifierComparer;

        if (identifiers.Count >= 2)
        {
            var qualifier = identifiers[^2].Value;
            foreach (var (byAlias, _) in scopeChain)
            {
                if (!byAlias.TryGetValue(qualifier, out var entry))
                {
                    continue;
                }

                var column = entry.Relation.FindColumn(columnName, identifierComparer);
                return column is not null && entry.IsViewLayer && entry.Relation.QualifiedName is { } qualifiedName
                    ? (qualifiedName, column.Name)
                    : null;
            }

            return null;
        }

        foreach (var (_, ordered) in scopeChain)
        {
            var matches = ordered
                .Select(entry => (Entry: entry, Column: entry.Relation.FindColumn(columnName, identifierComparer)))
                .Where(m => m.Column is not null)
                .ToList();

            if (matches.Count == 0 && HoldsRelationWithUnknownColumns(ordered))
            {
                return null;
            }

            if (matches.Count == 1)
            {
                var (entry, column) = matches[0];
                return entry.IsViewLayer && entry.Relation.QualifiedName is { } qualifiedName
                    ? (qualifiedName, column!.Name)
                    : null;
            }

            if (matches.Count > 0)
            {
                return null;
            }
        }

        return null;
    }

    internal static bool IsDirectTableColumn(
        ColumnReferenceExpression columnRef,
        IReadOnlyList<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)> scopeChain,
        string tableQualifiedName,
        DatabaseCatalog catalog)
    {
        var identifiers = columnRef.MultiPartIdentifier.Identifiers;
        var columnName = identifiers[^1].Value;
        foreach (var (byAlias, ordered) in scopeChain)
        {
            var candidates = identifiers.Count >= 2
                ? EntriesForQualifier(byAlias, identifiers[^2].Value)
                : [.. ordered.Where(entry => entry.Relation.FindColumn(columnName, catalog.IdentifierComparer) is not null)];
            if (candidates.Count > 0)
            {
                return candidates is [{ IsViewLayer: false, Relation.QualifiedName: { } name }] && catalog.IdentifierComparer.Equals(name, tableQualifiedName);
            }
        }

        return false;
    }

    private static List<ScopeEntry> EntriesForQualifier(IReadOnlyDictionary<string, ScopeEntry> byAlias, string qualifier) =>
        byAlias.TryGetValue(qualifier, out var entry) ? [entry] : [];

    internal static ColumnProvenance BumpDepthIfViewLayer(ColumnProvenance provenance, bool isViewLayer)
    {
        if (!isViewLayer)
        {
            return provenance;
        }

        return provenance switch
        {
            ColumnProvenance.BaseColumn bc => bc with { Depth = bc.Depth + 1 },
            ColumnProvenance.Cast cast => cast with { Depth = cast.Depth + 1, Inner = BumpDepthIfViewLayer(cast.Inner, isViewLayer) },
            ColumnProvenance.Expression expr => expr with { Depth = expr.Depth + 1, Inputs = [.. expr.Inputs.Select(i => BumpDepthIfViewLayer(i, isViewLayer))] },
            ColumnProvenance.Declared declared => declared with { Depth = declared.Depth + 1 },

            ColumnProvenance.Union union => union with { Branches = [.. union.Branches.Select(b => BumpDepthIfViewLayer(b, isViewLayer))] },

            _ => provenance,
        };
    }

    private static ColumnProvenance ApplyExplicitCollate(ColumnReferenceExpression columnRef, ColumnProvenance provenance, string sourcePath)
    {
        if (columnRef.Collation is not { Value: { } explicitCollationName })
        {
            return provenance;
        }

        if (ColumnProvenanceAnalysis.TryGetScalarType(provenance) is not { IsStringFamily: true, Collation: { } realCollation } type
            || realCollation.EqualsForType(new Collation(explicitCollationName), type.IsUnicodeString))
        {
            return provenance;
        }

        var recollatedType = type with { Collation = new Collation(explicitCollationName) };
        return new ColumnProvenance.Cast(recollatedType, provenance, sourcePath, columnRef.StartLine);
    }
}
