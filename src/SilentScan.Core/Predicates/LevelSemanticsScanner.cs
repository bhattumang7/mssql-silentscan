using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static class LevelSemanticsScanner
{
    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    public static IReadOnlyList<LevelSemanticsFinding> Scan(SqlParseResult parseResult, DatabaseCatalog catalog)
    {
        var rule = CreateRule(parseResult.SourcePath, catalog);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return Harvest(rule);
    }

    internal static Rule CreateRule(string sourcePath, DatabaseCatalog catalog) => new(sourcePath, catalog);

    internal static IReadOnlyList<LevelSemanticsFinding> Harvest(Rule rule) =>
        [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column)
                .ThenBy(f => f.Kind),
        ];

    internal sealed class Rule(string sourcePath, DatabaseCatalog catalog) : VariableTrackingModuleRule(catalog), IModuleRule
    {
        private const long LongestBigintRoundLength = -20;

        private const decimal SmallmoneyUnit = 10_000m;

        private readonly OptimizerEnvironment _environment = OptimizerEnvironment.From(catalog);

        public List<LevelSemanticsFinding> Findings { get; } = [];

        public void OnEnterConvertCall(ConvertCall node, ModuleWalker walker)
        {
            InspectNullStyle(node, node.Style, node.DataType, node.Parameter, walker);
            InspectConversion(node, node.DataType, node.Parameter, node.Style, walker);
        }

        public void OnEnterTryConvertCall(TryConvertCall node, ModuleWalker walker)
        {
            InspectNullStyle(node, node.Style, node.DataType, node.Parameter, walker);
            InspectConversion(node, node.DataType, node.Parameter, node.Style, walker);
        }

        public void OnEnterCastCall(CastCall node, ModuleWalker walker) => InspectConversion(node, node.DataType, node.Parameter, null, walker);

        public void OnEnterTryCastCall(TryCastCall node, ModuleWalker walker) => InspectConversion(node, node.DataType, node.Parameter, null, walker);

        public void OnBooleanComparisonExpression(BooleanComparisonExpression node, ModuleWalker walker)
        {
            if (node.ComparisonType is not (BooleanComparisonType.Equals or BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation))
            {
                return;
            }

            var expectedValue = node.ComparisonType == BooleanComparisonType.Equals ? 0L : 1L;
            InspectXmlExistComparison(node, node.FirstExpression, node.SecondExpression, expectedValue, walker);
            InspectXmlExistComparison(node, node.SecondExpression, node.FirstExpression, expectedValue, walker);
        }

        public void OnEnterFromClause(FromClause node, ModuleWalker walker)
        {
            foreach (var tableReference in node.TableReferences)
            {
                InspectOpenXmlReferences(tableReference);
            }
        }

        public void OnEnterOutputClause(OutputClause node, ModuleWalker walker)
        {
            if (Catalog.CatalogCollation is not { } catalogCollation
                || Catalog.DefaultCollation is not { } dataCollation
                || string.Equals(catalogCollation.Name, dataCollation.Name, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var probe = new MergeActionProbe();
            node.Accept(probe);
            if (probe.Found)
            {
                Emit(LevelSemanticsKind.MergeActionCollation, node, $"$action ({catalogCollation.Name} vs {dataCollation.Name})", FindingConfidence.High);
            }
        }

        public void OnEnterFunctionCall(FunctionCall node, ModuleWalker walker)
        {
            var name = node.FunctionName?.Value;
            if ((string.Equals(name, "DATEPART", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "DATENAME", StringComparison.OrdinalIgnoreCase))
                && node.Parameters.Count == 2)
            {
                InspectDatePart(node, walker);
            }
            else if ((string.Equals(name, "DATEDIFF", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "DATEDIFF_BIG", StringComparison.OrdinalIgnoreCase))
                && node.Parameters.Count == 3)
            {
                InspectDateDiff(node, walker);
            }
            else if (string.Equals(name, "ROUND", StringComparison.OrdinalIgnoreCase) && node.Parameters.Count >= 2)
            {
                InspectRound(node, walker);
            }
            else if (string.Equals(name, "SUBSTRING", StringComparison.OrdinalIgnoreCase) && node.Parameters.Count == 3)
            {
                InspectDbcsSubstring(node, walker);
            }
            else if (string.Equals(name, "SOUNDEX", StringComparison.OrdinalIgnoreCase) && node.Parameters.Count == 1)
            {
                InspectSoundex(node);
            }
        }

        public void OnEnterBinaryExpression(BinaryExpression node, ModuleWalker walker)
        {
            if (node.BinaryExpressionType != BinaryExpressionType.Multiply)
            {
                InspectNumericDatetimeArithmetic(node, walker);
                return;
            }

            var chain = walker.CurrentScopeChain();
            if (TypeOf(node.FirstExpression, chain)?.Category != SqlTypeCategory.SmallMoney
                || TypeOf(node.SecondExpression, chain)?.Category != SqlTypeCategory.SmallMoney)
            {
                return;
            }

            if (HasDataInput(node.FirstExpression) || HasDataInput(node.SecondExpression))
            {
                Emit(LevelSemanticsKind.SmallmoneyProductSign, node, "smallmoney * smallmoney", FindingConfidence.Low);
            }
            else if (SmallmoneyRaw(node.FirstExpression) is { } first && SmallmoneyRaw(node.SecondExpression) is { } second
                && LevelSemantics.SmallmoneyProductFlips(first, second))
            {
                Emit(LevelSemanticsKind.SmallmoneyProductSign, node, "smallmoney * smallmoney", FindingConfidence.High);
            }
        }

        private void InspectNullStyle(ScalarExpression node, ScalarExpression? style, DataTypeReference dataType, ScalarExpression operand, ModuleWalker walker)
        {
            if (style is null || operand is NullLiteral)
            {
                return;
            }

            var chain = walker.CurrentScopeChain();
            var confidence = NullStyleConfidence(style, chain, walker);
            if (confidence is null
                || SqlTypeReferenceResolver.Resolve(dataType, null, Catalog.TypeAliases) is not { } target
                || TypeOf(operand, chain) is not { } source
                || !LevelSemantics.NullStyleGated(source, target))
            {
                return;
            }

            Emit(LevelSemanticsKind.ConvertNullStyle, node, $"{source} to {target}", confidence.Value);
        }

        private FindingConfidence? NullStyleConfidence(ScalarExpression style, ScopeChain chain, ModuleWalker walker) => style switch
        {
            NullLiteral => FindingConfidence.High,
            VariableReference variable when IsOwnParameter(variable.Name, walker) => FindingConfidence.Medium,
            ColumnReferenceExpression column when walker.ResolveColumnFacts(column, chain).IsNotNull == false => FindingConfidence.Medium,
            _ => null,
        };

        private bool IsOwnParameter(string name, ModuleWalker walker) =>
            walker.CurrentProcScope is { } scope
            && Catalog.TryGetProcedureParameters(scope, out var parameters)
            && parameters.Any(parameter => string.Equals(parameter.Name, name, StringComparison.OrdinalIgnoreCase));

        private void InspectConversion(ScalarExpression node, DataTypeReference dataType, ScalarExpression operand, ScalarExpression? style, ModuleWalker walker)
        {
            var chain = walker.CurrentScopeChain();
            if (SqlTypeReferenceResolver.Resolve(dataType, null, Catalog.TypeAliases) is not { } target
                || TypeOf(operand, chain) is not { } source)
            {
                return;
            }

            var detail = $"{source} to {target}";
            if (source.Category == SqlTypeCategory.DateTime && LevelSemantics.IsIntegerTarget(target))
            {
                InspectIntegerNoon(node, operand, detail);
            }
            else if (source.Category is SqlTypeCategory.DateTime or SqlTypeCategory.SmallDateTime
                && LevelSemantics.ExactNumericTargetDiffers(target)
                && HasDataInput(operand))
            {
                Emit(LevelSemanticsKind.DatetimeExactNumeric, node, detail, FindingConfidence.Low);
            }
            else if (source.Category == SqlTypeCategory.Time && LevelSemantics.TimeCarries(source, target) && HasDataInput(operand))
            {
                Emit(LevelSemanticsKind.TimeToDatetimeCarry, node, detail, FindingConfidence.Low);
            }
            else if (NumericDatetimeConversion.IsFractionalSource(source) && target.Category is SqlTypeCategory.DateTime or SqlTypeCategory.SmallDateTime)
            {
                InspectNumericToDatetime(node, operand, source, target);
            }
            else if (LevelSemantics.FloatDigitsDiffer(source, target) && HasDataInput(operand))
            {
                Emit(LevelSemanticsKind.FloatToDecimalDigits, node, detail, FindingConfidence.Medium);
            }
            else if (target.Category == SqlTypeCategory.Bit && LiteralText(operand) is { } text && LevelSemantics.StringToBitDiffers(text))
            {
                Emit(LevelSemanticsKind.StringBitSignOrSpace, node, $"'{text}' to bit", FindingConfidence.High);
            }
            else if (source.Category == SqlTypeCategory.Date
                && target.IsStringFamily
                && style is not null
                && IntegerLiteralValue(style) is { } styleNumber
                && LevelSemantics.IsMonthNameDateStyle(styleNumber))
            {
                Emit(LevelSemanticsKind.DateToStringLanguage, node, $"{detail} (style {styleNumber.ToString(CultureInfo.InvariantCulture)})", FindingConfidence.Medium);
            }
        }

        private void InspectXmlExistComparison(
            BooleanComparisonExpression comparison,
            ScalarExpression functionSide,
            ScalarExpression constantSide,
            long expectedValue,
            ModuleWalker walker)
        {
            if (functionSide is not FunctionCall { FunctionName.Value: var fn, CallTarget: MultiPartIdentifierCallTarget target }
                || !string.Equals(fn, "exist", StringComparison.OrdinalIgnoreCase)
                || IntegerLiteralValue(constantSide) != expectedValue)
            {
                return;
            }

            var columnRef = new ColumnReferenceExpression { MultiPartIdentifier = target.MultiPartIdentifier };
            var chain = walker.CurrentScopeChain();
            if (TypeOf(columnRef, chain)?.Category != SqlTypeCategory.Xml
                || walker.ResolveColumnFacts(columnRef, chain).IsNotNull != false)
            {
                return;
            }

            Emit(LevelSemanticsKind.XmlExistNullPolarity, comparison, $"{UnitOf(columnRef)}.exist()", FindingConfidence.High);
        }

        private void InspectOpenXmlReferences(TableReference tableReference)
        {
            switch (tableReference)
            {
                case JoinTableReference join:
                    InspectOpenXmlReferences(join.FirstTableReference);
                    InspectOpenXmlReferences(join.SecondTableReference);
                    break;
                case JoinParenthesisTableReference parenthesis:
                    InspectOpenXmlReferences(parenthesis.Join);
                    break;
                case OpenXmlTableReference openXml:
                    foreach (var item in openXml.SchemaDeclarationItems)
                    {
                        if (item.ColumnDefinition?.DataType is UserDataTypeReference userType)
                        {
                            var aliasName = SchemaObjectNameHelper.Qualify(userType.Name);
                            if (Catalog.TypeAliases.TryGetValue(aliasName, out var aliasedType)
                                && aliasedType.Category == SqlTypeCategory.Decimal
                                && ((aliasedType.Scale ?? 0) > 0 || (aliasedType.Precision ?? 0) > 18))
                            {
                                var columnName = item.ColumnDefinition.ColumnIdentifier?.Value ?? aliasName;
                                Emit(LevelSemanticsKind.OpenXmlAliasDecimalScale, item, $"{columnName} ({aliasName} -> {aliasedType})", FindingConfidence.High);
                            }
                        }
                    }

                    break;
            }
        }

        private void InspectDbcsSubstring(FunctionCall node, ModuleWalker walker)
        {
            var type = TypeOf(node.Parameters[0], walker.CurrentScopeChain());
            if (type?.Category is not (SqlTypeCategory.VarChar or SqlTypeCategory.Char))
            {
                return;
            }

            var collationName = type.Collation?.Name ?? Catalog.DefaultCollation?.Name;
            if (LevelSemantics.IsDbcsCodePage(CollationCodePageCatalog.TryGetCodePage(collationName)))
            {
                Emit(LevelSemanticsKind.DbcsSubstringEmptyVsNull, node, $"SUBSTRING on DBCS varchar ({collationName})", FindingConfidence.Medium);
            }
        }

        private void InspectSoundex(FunctionCall node)
        {
            if (LiteralText(node.Parameters[0]) is { } text && LevelSemantics.SoundexDiffers(text, out var legacy, out var modern))
            {
                Emit(LevelSemanticsKind.SoundexAlgorithmChange, node, $"'{text}' ({legacy} -> {modern})", FindingConfidence.High);
            }
        }

        private void InspectNumericToDatetime(TSqlFragment node, ScalarExpression operand, SqlType source, SqlType target)
        {
            if (NumericDatetimeConversion.Evaluate(operand, Catalog.TypeAliases) is { } constant)
            {
                if (NumericDatetimeConversion.Differs(constant, target.Category == SqlTypeCategory.SmallDateTime, out var legacy, out var current))
                {
                    Emit(LevelSemanticsKind.NumericToDatetimeFraction, node, $"{legacy} -> {current}", FindingConfidence.High);
                }
            }
            else if (target.Category == SqlTypeCategory.DateTime && HasDataInput(operand))
            {
                Emit(LevelSemanticsKind.NumericToDatetimeFraction, node, $"{source} to {target}", FindingConfidence.Low);
            }
        }

        private void InspectNumericDatetimeArithmetic(BinaryExpression node, ModuleWalker walker)
        {
            var chain = walker.CurrentScopeChain();
            var first = TypeOf(node.FirstExpression, chain);
            var second = TypeOf(node.SecondExpression, chain);
            var (numeric, numericType) = (first?.Category, second?.Category, node.BinaryExpressionType) switch
            {
                (SqlTypeCategory.DateTime or SqlTypeCategory.SmallDateTime, _, BinaryExpressionType.Add or BinaryExpressionType.Subtract) => (node.SecondExpression, second),
                (_, SqlTypeCategory.DateTime or SqlTypeCategory.SmallDateTime, BinaryExpressionType.Add) => (node.FirstExpression, first),
                _ => (null, null),
            };
            var datetimeType = ReferenceEquals(numeric, node.SecondExpression) ? first : second;
            if (numeric is null || numericType is null || datetimeType is null || !NumericDatetimeConversion.IsFractionalSource(numericType))
            {
                return;
            }

            InspectNumericToDatetime(node, numeric, numericType, datetimeType);
        }

        private void InspectIntegerNoon(ScalarExpression node, ScalarExpression operand, string detail)
        {
            if (HasDataInput(operand))
            {
                Emit(LevelSemanticsKind.DatetimeIntegerNoon, node, detail, FindingConfidence.Low);
            }
            else if (DatetimeLiteral(operand) is { } value && LevelSemantics.IsNoonRoundingWindow(value))
            {
                Emit(LevelSemanticsKind.DatetimeIntegerNoon, node, detail, FindingConfidence.High);
            }
        }

        private void InspectDatePart(FunctionCall node, ModuleWalker walker)
        {
            var unit = UnitOf(node.Parameters[0]);
            if (!LevelSemantics.SubsecondPartUnit(unit, out var millisecond)
                || TypeOf(node.Parameters[1], walker.CurrentScopeChain())?.Category != SqlTypeCategory.DateTime)
            {
                return;
            }

            var operand = node.Parameters[1];
            var functionName = node.FunctionName.Value.ToUpperInvariant();
            if (HasDataInput(operand))
            {
                Emit(LevelSemanticsKind.DatetimeSubsecondPart, node, $"{functionName}({unit}) of datetime", FindingConfidence.Medium);
            }
            else if (DatetimeLiteral(operand) is { } value && LevelSemantics.TickResidue(value) is { } residue && (millisecond ? residue == 2 : residue != 0))
            {
                Emit(LevelSemanticsKind.DatetimeSubsecondPart, node, $"{functionName}({unit}) of datetime", FindingConfidence.High);
            }
        }

        private void InspectDateDiff(FunctionCall node, ModuleWalker walker)
        {
            var unit = UnitOf(node.Parameters[0]);
            if (!LevelSemantics.SubsecondPartUnit(unit, out _))
            {
                return;
            }

            var chain = walker.CurrentScopeChain();
            if (TypeOf(node.Parameters[1], chain)?.Category == SqlTypeCategory.DateTime
                && TypeOf(node.Parameters[2], chain)?.Category == SqlTypeCategory.DateTime
                && (HasDataInput(node.Parameters[1]) || HasDataInput(node.Parameters[2])))
            {
                Emit(LevelSemanticsKind.DatetimeSubsecondPart, node, $"{node.FunctionName.Value}({unit}) between two datetime values", FindingConfidence.Medium);
            }
        }

        private static string UnitOf(ScalarExpression expression) =>
            FragmentTextRenderer.SourceText(expression, expression.LastTokenIndex) ?? FragmentTextRenderer.Render(expression);

        private void InspectRound(FunctionCall node, ModuleWalker walker)
        {
            var sourceCategory = TypeOf(node.Parameters[0], walker.CurrentScopeChain())?.Category;
            if (sourceCategory == SqlTypeCategory.BigInt
                && IntegerLiteralValue(node.Parameters[1]) is { } length
                && length <= LongestBigintRoundLength)
            {
                Emit(LevelSemanticsKind.BigintRoundLength, node, $"ROUND of bigint to length {length.ToString(CultureInfo.InvariantCulture)}", FindingConfidence.High);
            }
            else if (sourceCategory is SqlTypeCategory.Money or SqlTypeCategory.SmallMoney
                && IntegerLiteralValue(node.Parameters[1]) is { } moneyLength
                && moneyLength <= -16)
            {
                Emit(LevelSemanticsKind.BigintRoundLength, node, $"ROUND of money/smallmoney to length {moneyLength.ToString(CultureInfo.InvariantCulture)}", FindingConfidence.High);
            }
            else if (sourceCategory is SqlTypeCategory.Float or SqlTypeCategory.Real
                && IntegerLiteralValue(node.Parameters[1]) is >= 0)
            {
                Emit(LevelSemanticsKind.BigintRoundLength, node, "ROUND of float/real differs below compatibility level 130", FindingConfidence.Medium);
            }
        }

        private void Emit(LevelSemanticsKind kind, TSqlFragment node, string detail, FindingConfidence confidence)
        {
            var atBoundary = _environment.LanguageAtLeast(LevelSemantics.BoundaryLevelOf(kind));
            if (atBoundary == Knowledge.Unknown || (atBoundary == Knowledge.Yes && kind != LevelSemanticsKind.ConvertNullStyle))
            {
                return;
            }

            var text = FragmentTextRenderer.SourceText(node, node.LastTokenIndex) ?? FragmentTextRenderer.Render(node);
            Findings.Add(new LevelSemanticsFinding(
                kind, text, detail, Catalog.CompatibilityLevel, Advisory: atBoundary == Knowledge.No, sourcePath, node.StartLine, node.StartColumn, confidence));
        }

        private SqlType? TypeOf(ScalarExpression expression, ScopeChain chain) =>
            ScalarExpressionResolver.ResolveScalarType(
                expression, chain, sourcePath, new ScalarExpressionResolver.ScalarTypeContext(Ledger: null, Catalog.TypeAliases, Catalog, VariableTypes));

        private static bool HasDataInput(ScalarExpression expression)
        {
            var probe = new DataInputProbe();
            expression.Accept(probe);
            return probe.Found;
        }

        private static string? LiteralText(ScalarExpression expression) => expression switch
        {
            StringLiteral literal => literal.Value,
            ParenthesisExpression { Expression: var inner } => LiteralText(inner),
            _ => null,
        };

        private static DateTime? DatetimeLiteral(ScalarExpression expression) => expression switch
        {
            CastCall { Parameter: var inner } => LiteralText(inner) is { } text && LevelSemantics.TryParseDateTimeLiteral(text, out var value) ? value : null,
            ConvertCall { Parameter: var inner } => LiteralText(inner) is { } text && LevelSemantics.TryParseDateTimeLiteral(text, out var value) ? value : null,
            ParenthesisExpression { Expression: var inner } => DatetimeLiteral(inner),
            _ => null,
        };

        private static long? IntegerLiteralValue(ScalarExpression expression) => expression switch
        {
            IntegerLiteral literal when long.TryParse(literal.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value) => value,
            UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative, Expression: var inner } => -IntegerLiteralValue(inner),
            ParenthesisExpression { Expression: var inner } => IntegerLiteralValue(inner),
            _ => null,
        };

        private static long? SmallmoneyRaw(ScalarExpression expression)
        {
            var operand = expression switch
            {
                CastCall cast => cast.Parameter,
                ConvertCall convert => convert.Parameter,
                _ => null,
            };
            return operand switch
            {
                Literal { Value: var text } and not StringLiteral when decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) =>
                    (long)Math.Round(value * SmallmoneyUnit, MidpointRounding.AwayFromZero),
                _ => null,
            };
        }

        private sealed class DataInputProbe : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }

            public override void ExplicitVisit(ColumnReferenceExpression node) => Found = true;

            public override void ExplicitVisit(VariableReference node) => Found = true;

            public override void ExplicitVisit(ScalarSubquery node) => Found = true;

            public override void ExplicitVisit(GlobalVariableExpression node) => Found = true;
        }

        private sealed class MergeActionProbe : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }

            public override void ExplicitVisit(ColumnReferenceExpression node)
            {
                if (node.ColumnType == ColumnType.PseudoColumnAction)
                {
                    Found = true;
                }
            }
        }
    }

    public static IReadOnlyList<LevelSemanticsFinding> ScanSchemaExpressions(DatabaseCatalog catalog)
    {
        var findings = new List<LevelSemanticsFinding>();
        foreach (var (sourcePath, line, wrappedSql) in EnumerateSchemaQueries(catalog))
        {
            var parsed = SqlScriptParser.ParseText(sourcePath, wrappedSql, initialQuotedIdentifiers: true, catalog.CompatibilityLevel);
            if (parsed.HasErrors)
            {
                continue;
            }

            foreach (var finding in Scan(parsed, catalog))
            {
                findings.Add(finding with { SourcePath = sourcePath, Line = line, Column = 0 });
            }
        }

        return findings;
    }

    internal static IEnumerable<(string SourcePath, int Line, string WrappedSql)> EnumerateSchemaQueries(DatabaseCatalog catalog)
    {
        foreach (var reference in catalog.SchemaExpressions)
        {
            if (reference.Kind == SchemaDependencyKind.ComputedColumn)
            {
                if (reference.ColumnName is not null
                    && catalog.Find(reference.TableQualifiedName)?.FindColumn(reference.ColumnName, catalog.IdentifierComparer)?.IsPersisted is true)
                {
                    yield return (reference.SourcePath, reference.Line, $"SELECT {reference.DefinitionText} FROM {reference.TableQualifiedName};");
                }
            }
            else if (reference.Kind == SchemaDependencyKind.CheckConstraint)
            {
                yield return (reference.SourcePath, reference.Line, $"SELECT 1 FROM {reference.TableQualifiedName} WHERE {reference.DefinitionText};");
            }
        }

        foreach (var table in catalog.Tables)
        {
            foreach (var index in table.Indexes.Where(i => !string.IsNullOrWhiteSpace(i.FilterDefinition)))
            {
                yield return (table.SourcePath, table.SourceLine, $"SELECT 1 FROM {table.QualifiedName} WHERE {index.FilterDefinition};");
            }
        }
    }
}
