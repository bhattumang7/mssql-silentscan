using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

internal static class ComputedColumnMatcher
{
    public enum RewriteOutcome
    {
        NoMatch,
        SeekRegained,
        SeekLost,
    }

    public static bool HasIndexedMatchingComputedColumn(
        DatabaseCatalog catalog, string tableQualifiedName, ScalarExpression predicateExpression)
    {
        foreach (var (_, definitionExpression) in IndexedComputedColumnDefinitions(catalog, tableQualifiedName))
        {
            if (StructurallyEqual(definitionExpression, predicateExpression, catalog.IdentifierComparer))
            {
                return true;
            }
        }

        return false;
    }

    public static RewriteOutcome Classify(DatabaseCatalog catalog, string tableQualifiedName, ScalarExpression predicateExpression)
    {
        if (catalog.Find(tableQualifiedName) is not { } table)
        {
            return RewriteOutcome.NoMatch;
        }

        var outcome = RewriteOutcome.NoMatch;
        foreach (var (columnName, definitionExpression) in ComputedColumnDefinitions(catalog, tableQualifiedName))
        {
            if (!StructurallyEqual(definitionExpression, predicateExpression, catalog.IdentifierComparer))
            {
                continue;
            }

            if (LeadsAnEnabledIndex(table, columnName, catalog.IdentifierComparer))
            {
                return RewriteOutcome.SeekRegained;
            }

            if (table.FindColumn(columnName, catalog.IdentifierComparer) is { IsDeterministic: true })
            {
                outcome = RewriteOutcome.SeekLost;
            }
        }

        return outcome;
    }

    private static bool LeadsAnEnabledIndex(CatalogTable table, string columnName, StringComparer identifierComparer) =>
        table.Indexes.Any(index => SeekPrefixWalker.Seeks(index, columnName, identifierComparer, admitFiltered: true));

    public static bool DefinitionMatches(
        DatabaseCatalog catalog, string tableQualifiedName, string computedColumnName, IEnumerable<ScalarExpression> expressions) =>
        IndexedComputedColumnDefinitions(catalog, tableQualifiedName)
            .Where(definition => catalog.IdentifierComparer.Equals(definition.ColumnName, computedColumnName))
            .Any(definition => expressions.Any(
                expression => StructurallyEqual(definition.Definition, expression, catalog.IdentifierComparer)));

    private const int LargestColumnBytesWithoutPrefixSeek = 900;

    public static bool HasIndexedPrefixOfLargeColumn(DatabaseCatalog catalog, string tableQualifiedName, string baseColumnName) =>
        catalog.Find(tableQualifiedName)?.FindColumn(baseColumnName, catalog.IdentifierComparer)?.Type is { Length: { } length } type
        && (type.IsUnicodeString ? length * 2 : length) > LargestColumnBytesWithoutPrefixSeek
        && IndexedComputedColumnDefinitions(catalog, tableQualifiedName).Any(definition =>
            Unwrap(definition.Definition) is FunctionCall { Parameters: [var source, var start, _] } call
            && call.FunctionName.Value.Equals("SUBSTRING", StringComparison.OrdinalIgnoreCase)
            && Unwrap(start) is IntegerLiteral { Value: "1" }
            && Unwrap(source) is ColumnReferenceExpression column
            && catalog.IdentifierComparer.Equals(LastIdentifier(column), baseColumnName));

    public static bool HasIndexedMatchingCastComputedColumn(
        DatabaseCatalog catalog, string tableQualifiedName, string baseColumnName, SqlType explicitType)
    {
        foreach (var (_, definitionExpression) in IndexedComputedColumnDefinitions(catalog, tableQualifiedName))
        {
            var (parameter, dataType) = definitionExpression switch
            {
                CastCall cast => (cast.Parameter, cast.DataType),
                ConvertCall { Style: var style } convert when HasNoEffectiveStyle(style) => (convert.Parameter, convert.DataType),
                _ => (null, null),
            };

            if (parameter is not null && Unwrap(parameter) is ColumnReferenceExpression columnRef
                && catalog.IdentifierComparer.Equals(LastIdentifier(columnRef), baseColumnName)
                && dataType is not null
                && SqlTypeReferenceResolver.Resolve(dataType, columnCollation: null, unsizedStringOrBinaryDefaultLength: 30) is { } resolvedType
                && resolvedType with { Collation = explicitType.Collation } == explicitType)
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<(string ColumnName, ScalarExpression Definition)> IndexedComputedColumnDefinitions(
        DatabaseCatalog catalog, string tableQualifiedName) =>
        catalog.Find(tableQualifiedName) is { } table
            ? ComputedColumnDefinitions(catalog, tableQualifiedName).Where(definition => table.IsIndexedColumn(definition.ColumnName, catalog.IdentifierComparer))
            : [];

    private static IEnumerable<(string ColumnName, ScalarExpression Definition)> ComputedColumnDefinitions(
        DatabaseCatalog catalog, string tableQualifiedName)
    {
        foreach (var expression in catalog.SchemaExpressions)
        {
            if (expression.Kind != SchemaDependencyKind.ComputedColumn
                || expression.ColumnName is not { } computedColumnName
                || !catalog.IdentifierComparer.Equals(expression.TableQualifiedName, tableQualifiedName))
            {
                continue;
            }

            if (TryParseTopLevelExpression(expression.DefinitionText, catalog.CompatibilityLevel) is { } definitionExpression)
            {
                yield return (computedColumnName, definitionExpression);
            }
        }
    }

    private static ScalarExpression? TryParseTopLevelExpression(string definitionText, int? compatibilityLevel)
    {
        var result = SqlScriptParser.ParseText("schema-expression.sql", $"SELECT {definitionText};", initialQuotedIdentifiers: true, compatibilityLevel);
        if (result.HasErrors || result.Fragment is not TSqlScript { Batches: [{ Statements: [SelectStatement { QueryExpression: QuerySpecification { SelectElements: [SelectScalarExpression selectScalar] } } ] }] })
        {
            return null;
        }

        return Unwrap(selectScalar.Expression);
    }

    private static ScalarExpression Unwrap(ScalarExpression expression)
    {
        while (true)
        {
            switch (expression)
            {
                case ParenthesisExpression parenthesized:
                    expression = parenthesized.Expression;
                    break;
                case UnaryExpression { UnaryExpressionType: UnaryExpressionType.Positive } positive:
                    expression = positive.Expression;
                    break;
                default:
                    return expression;
            }
        }
    }

    private static bool StructurallyEqual(ScalarExpression? a, ScalarExpression? b, StringComparer identifierComparer)
    {
        if (!string.Equals(AppliedCollation(a), AppliedCollation(b), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        a = Canonical(a);
        b = Canonical(b);

        return (a, b) switch
        {
            (null, null) => true,
            (ColumnReferenceExpression ca, ColumnReferenceExpression cb) => identifierComparer.Equals(LastIdentifier(ca), LastIdentifier(cb)),
            _ => CallsEqual(a, b, identifierComparer) || OperatorsAndLiteralsEqual(a, b, identifierComparer),
        };
    }

    private static string? AppliedCollation(ScalarExpression? expression)
    {
        string? collation = null;
        while (expression is not null)
        {
            collation ??= (expression as PrimaryExpression)?.Collation?.Value;
            expression = (expression as ParenthesisExpression)?.Expression;
        }

        return collation;
    }

    private static ScalarExpression? Canonical(ScalarExpression? expression)
    {
        var unwrapped = expression is null ? null : Unwrap(expression);
        return TryAsCanonicalDatePart(unwrapped) ?? TryAsLeft(unwrapped) ?? unwrapped;
    }

    private static LeftFunctionCall? TryAsLeft(ScalarExpression? expression) =>
        expression is FunctionCall { CallTarget: null, Parameters: [var text, var start, var length] } call
        && string.Equals(call.FunctionName.Value, "SUBSTRING", StringComparison.OrdinalIgnoreCase)
        && Unwrap(start) is IntegerLiteral { Value: "1" }
            ? new LeftFunctionCall { Parameters = { text, length } }
            : null;

    private static bool CallsEqual(ScalarExpression? a, ScalarExpression? b, StringComparer identifierComparer)
    {
        return (a, b) switch
        {
            (FunctionCall fa, FunctionCall fb) => CallTargetsEqual(fa.CallTarget, fb.CallTarget, identifierComparer)
                && string.Equals(fa.FunctionName.Value, fb.FunctionName.Value, StringComparison.OrdinalIgnoreCase)
                && fa.Parameters.Count == fb.Parameters.Count
                && fa.Parameters.Zip(fb.Parameters, (x, y) => StructurallyEqual(x, y, identifierComparer)).All(equal => equal),

            (LeftFunctionCall la, LeftFunctionCall lb) => la.Parameters.Count == lb.Parameters.Count
                && la.Parameters.Zip(lb.Parameters, (x, y) => StructurallyEqual(x, y, identifierComparer)).All(equal => equal),
            (RightFunctionCall ra, RightFunctionCall rb) => ra.Parameters.Count == rb.Parameters.Count
                && ra.Parameters.Zip(rb.Parameters, (x, y) => StructurallyEqual(x, y, identifierComparer)).All(equal => equal),
            (CastCall casta, CastCall castb) => TypeEqual(casta.DataType, castb.DataType) && StructurallyEqual(casta.Parameter, castb.Parameter, identifierComparer),
            (ConvertCall converta, ConvertCall convertb) => TypeEqual(converta.DataType, convertb.DataType)
                && StructurallyEqual(converta.Parameter, convertb.Parameter, identifierComparer)
                && (HasNoEffectiveStyle(converta.Style) && HasNoEffectiveStyle(convertb.Style)
                    || StructurallyEqual(converta.Style, convertb.Style, identifierComparer)),
            (CastCall cast, ConvertCall convert) => CastEqualsConvert(cast, convert, identifierComparer),
            (ConvertCall convert, CastCall cast) => CastEqualsConvert(cast, convert, identifierComparer),
            (TryCastCall tryA, TryCastCall tryB) => TypeEqual(tryA.DataType, tryB.DataType) && StructurallyEqual(tryA.Parameter, tryB.Parameter, identifierComparer),
            (TryConvertCall tryA, TryConvertCall tryB) => TypeEqual(tryA.DataType, tryB.DataType)
                && StructurallyEqual(tryA.Parameter, tryB.Parameter, identifierComparer)
                && StructurallyEqual(tryA.Style, tryB.Style, identifierComparer),
            _ => false,
        };
    }

    private static bool OperatorsAndLiteralsEqual(ScalarExpression? a, ScalarExpression? b, StringComparer identifierComparer)
    {
        return (a, b) switch
        {
            (CoalesceExpression ca, CoalesceExpression cb) => ListsEqual(ca.Expressions, cb.Expressions, identifierComparer),
            (NullIfExpression na, NullIfExpression nb) => StructurallyEqual(na.FirstExpression, nb.FirstExpression, identifierComparer)
                && StructurallyEqual(na.SecondExpression, nb.SecondExpression, identifierComparer),
            (UnaryExpression ua, UnaryExpression ub) => ua.UnaryExpressionType == ub.UnaryExpressionType
                && StructurallyEqual(ua.Expression, ub.Expression, identifierComparer),
            (NumericLiteral numa, NumericLiteral numb) => string.Equals(numa.Value, numb.Value, StringComparison.Ordinal),
            (RealLiteral ra, RealLiteral rb) => string.Equals(ra.Value, rb.Value, StringComparison.OrdinalIgnoreCase),
            (MoneyLiteral ma, MoneyLiteral mb) => string.Equals(ma.Value, mb.Value, StringComparison.Ordinal),
            (BinaryLiteral ba, BinaryLiteral bb) => string.Equals(ba.Value, bb.Value, StringComparison.OrdinalIgnoreCase),
            (NullLiteral, NullLiteral) => true,
            (IIfCall or SearchedCaseExpression or SimpleCaseExpression, IIfCall or SearchedCaseExpression or SimpleCaseExpression) =>
                CaseShapesEqual(AsCaseShape(a!), AsCaseShape(b!), identifierComparer),
            (BinaryExpression ba, BinaryExpression bb) => ba.BinaryExpressionType == bb.BinaryExpressionType
                && StructurallyEqual(ba.FirstExpression, bb.FirstExpression, identifierComparer)
                && StructurallyEqual(ba.SecondExpression, bb.SecondExpression, identifierComparer),
            (StringLiteral sa, StringLiteral sb) => sa.IsNational == sb.IsNational && string.Equals(sa.Value, sb.Value, StringComparison.Ordinal),
            (IntegerLiteral ia, IntegerLiteral ib) => string.Equals(ia.Value, ib.Value, StringComparison.Ordinal),
            (IdentifierLiteral da, IdentifierLiteral db) => string.Equals(NormalizeDatePartUnit(da.Value), NormalizeDatePartUnit(db.Value), StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
    }

    private sealed record CaseShape(IReadOnlyList<(BooleanExpression Condition, ScalarExpression Result)> Branches, ScalarExpression? Otherwise);

    private static bool CastEqualsConvert(CastCall cast, ConvertCall convert, StringComparer identifierComparer) =>
        HasNoEffectiveStyle(convert.Style)
        && TypeEqual(cast.DataType, convert.DataType)
        && StructurallyEqual(cast.Parameter, convert.Parameter, identifierComparer);

    private static bool HasNoEffectiveStyle(ScalarExpression? style) =>
        style is null || Unwrap(style) is IntegerLiteral { Value: "0" };

    private static bool ListsEqual(IList<ScalarExpression> a, IList<ScalarExpression> b, StringComparer identifierComparer) =>
        a.Count == b.Count && a.Zip(b, (x, y) => StructurallyEqual(x, y, identifierComparer)).All(equal => equal);

    private static CaseShape? AsCaseShape(ScalarExpression expression) => expression switch
    {
        IIfCall iif => new CaseShape([(iif.Predicate, iif.ThenExpression)], WithoutNullElse(iif.ElseExpression)),
        SearchedCaseExpression searched => new CaseShape(
            [.. searched.WhenClauses.Select(when => (when.WhenExpression, when.ThenExpression))], WithoutNullElse(searched.ElseExpression)),
        SimpleCaseExpression simple => new CaseShape(
            [.. simple.WhenClauses.Select(when => ((BooleanExpression)new BooleanComparisonExpression
            {
                ComparisonType = BooleanComparisonType.Equals,
                FirstExpression = simple.InputExpression,
                SecondExpression = when.WhenExpression,
            }, when.ThenExpression))],
            WithoutNullElse(simple.ElseExpression)),
        _ => null,
    };

    private static ScalarExpression? WithoutNullElse(ScalarExpression? otherwise) =>
        otherwise is not null && Unwrap(otherwise) is NullLiteral ? null : otherwise;

    private static bool CaseShapesEqual(CaseShape? a, CaseShape? b, StringComparer identifierComparer) =>
        a is not null && b is not null
        && a.Branches.Count == b.Branches.Count
        && a.Branches.Zip(b.Branches, (x, y) =>
            BooleansEqual(x.Condition, y.Condition, identifierComparer) && StructurallyEqual(x.Result, y.Result, identifierComparer)).All(equal => equal)
        && (a.Otherwise is null && b.Otherwise is null
            || a.Otherwise is not null && b.Otherwise is not null && StructurallyEqual(a.Otherwise, b.Otherwise, identifierComparer));

    private static bool BooleansEqual(BooleanExpression a, BooleanExpression b, StringComparer identifierComparer) =>
        NormalizedPredicate.Equivalent(
            NormalizedPredicate.From(a),
            NormalizedPredicate.From(b),
            (x, y) => StructurallyEqual(x, y, identifierComparer));

    private static readonly HashSet<string> DatePartSugarFunctions = new(StringComparer.OrdinalIgnoreCase) { "YEAR", "MONTH", "DAY" };

    private static readonly string[][] DatePartUnitSynonymGroups =
    [
        ["year", "yy", "yyyy"],
        ["quarter", "qq", "q"],
        ["month", "mm", "m"],
        ["dayofyear", "dy", "y"],
        ["day", "dd", "d"],
        ["week", "wk", "ww"],
        ["iso_week", "isowk", "isoww"],
        ["weekday", "dw", "w"],
        ["hour", "hh"],
        ["minute", "mi", "n"],
        ["second", "ss", "s"],
        ["millisecond", "ms"],
        ["microsecond", "mcs"],
        ["nanosecond", "ns"],
        ["tzoffset", "tz"],
    ];

    private static readonly Dictionary<string, string> DatePartUnitSynonyms = DatePartUnitSynonymGroups
        .SelectMany(group => group.Select(synonym => (synonym, canonical: group[0])))
        .ToDictionary(pair => pair.synonym, pair => pair.canonical, StringComparer.OrdinalIgnoreCase);

    private static string NormalizeDatePartUnit(string value) =>
        DatePartUnitSynonyms.TryGetValue(value, out var canonical) ? canonical : value;

    private static FunctionCall? TryAsCanonicalDatePart(ScalarExpression? expression) =>
        expression is FunctionCall { Parameters.Count: 1 } call && DatePartSugarFunctions.Contains(call.FunctionName.Value)
            ? new FunctionCall
            {
                FunctionName = new Identifier { Value = "DATEPART" },
                Parameters = { new IdentifierLiteral { Value = call.FunctionName.Value }, call.Parameters[0] },
            }
            : null;

    private static bool TypeEqual(DataTypeReference a, DataTypeReference b) =>
        SqlTypeReferenceResolver.Resolve(a, columnCollation: null, unsizedStringOrBinaryDefaultLength: 30) is { } resolvedA
        && SqlTypeReferenceResolver.Resolve(b, columnCollation: null, unsizedStringOrBinaryDefaultLength: 30) is { } resolvedB
        && resolvedA == resolvedB;

    private static bool CallTargetsEqual(CallTarget? a, CallTarget? b, StringComparer identifierComparer) => (a, b) switch
    {
        (null, null) => true,
        (MultiPartIdentifierCallTarget ma, MultiPartIdentifierCallTarget mb) =>
            ma.MultiPartIdentifier.Identifiers.Count == mb.MultiPartIdentifier.Identifiers.Count
            && ma.MultiPartIdentifier.Identifiers.Zip(mb.MultiPartIdentifier.Identifiers, (x, y) => identifierComparer.Equals(x.Value, y.Value)).All(equal => equal),
        (ExpressionCallTarget ea, ExpressionCallTarget eb) => StructurallyEqual(ea.Expression, eb.Expression, identifierComparer),
        _ => false,
    };

    private static string? LastIdentifier(ColumnReferenceExpression columnRef) =>
        columnRef.MultiPartIdentifier?.Identifiers is { Count: > 0 } identifiers ? identifiers[^1].Value : null;
}
