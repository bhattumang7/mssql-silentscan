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

        private readonly Knowledge _atBoundary = OptimizerEnvironment.From(catalog).LanguageAtLeast(LevelSemantics.BoundaryLevel);

        public List<LevelSemanticsFinding> Findings { get; } = [];

        public void OnEnterConvertCall(ConvertCall node, ModuleWalker walker)
        {
            InspectNullStyle(node, node.Style, node.DataType, node.Parameter, walker);
            InspectConversion(node, node.DataType, node.Parameter, walker);
        }

        public void OnEnterTryConvertCall(TryConvertCall node, ModuleWalker walker)
        {
            InspectNullStyle(node, node.Style, node.DataType, node.Parameter, walker);
            InspectConversion(node, node.DataType, node.Parameter, walker);
        }

        public void OnEnterCastCall(CastCall node, ModuleWalker walker) => InspectConversion(node, node.DataType, node.Parameter, walker);

        public void OnEnterTryCastCall(TryCastCall node, ModuleWalker walker) => InspectConversion(node, node.DataType, node.Parameter, walker);

        public void OnEnterFunctionCall(FunctionCall node, ModuleWalker walker)
        {
            var name = node.FunctionName?.Value;
            if (string.Equals(name, "DATEPART", StringComparison.OrdinalIgnoreCase) && node.Parameters.Count == 2)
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
        }

        public void OnEnterBinaryExpression(BinaryExpression node, ModuleWalker walker)
        {
            if (node.BinaryExpressionType != BinaryExpressionType.Multiply)
            {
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

        private void InspectConversion(ScalarExpression node, DataTypeReference dataType, ScalarExpression operand, ModuleWalker walker)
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
            else if (source.Category == SqlTypeCategory.DateTime && LevelSemantics.ExactNumericTargetDiffers(target) && HasDataInput(operand))
            {
                Emit(LevelSemanticsKind.DatetimeExactNumeric, node, detail, FindingConfidence.Low);
            }
            else if (source.Category == SqlTypeCategory.Time && LevelSemantics.TimeCarries(source, target) && HasDataInput(operand))
            {
                Emit(LevelSemanticsKind.TimeToDatetimeCarry, node, detail, FindingConfidence.Low);
            }
            else if (LevelSemantics.FloatDigitsDiffer(source, target) && HasDataInput(operand))
            {
                Emit(LevelSemanticsKind.FloatToDecimalDigits, node, detail, FindingConfidence.Medium);
            }
            else if (target.Category == SqlTypeCategory.Bit && LiteralText(operand) is { } text && LevelSemantics.StringToBitDiffers(text))
            {
                Emit(LevelSemanticsKind.StringBitSignOrSpace, node, $"'{text}' to bit", FindingConfidence.High);
            }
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
            if (HasDataInput(operand))
            {
                Emit(LevelSemanticsKind.DatetimeSubsecondPart, node, $"DATEPART({unit}) of datetime", FindingConfidence.Medium);
            }
            else if (DatetimeLiteral(operand) is { } value && LevelSemantics.TickResidue(value) is { } residue && (millisecond ? residue == 2 : residue != 0))
            {
                Emit(LevelSemanticsKind.DatetimeSubsecondPart, node, $"DATEPART({unit}) of datetime", FindingConfidence.High);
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
            if (TypeOf(node.Parameters[0], walker.CurrentScopeChain())?.Category == SqlTypeCategory.BigInt
                && IntegerLiteralValue(node.Parameters[1]) is { } length
                && length <= LongestBigintRoundLength)
            {
                Emit(LevelSemanticsKind.BigintRoundLength, node, $"ROUND of bigint to length {length.ToString(CultureInfo.InvariantCulture)}", FindingConfidence.High);
            }
        }

        private void Emit(LevelSemanticsKind kind, TSqlFragment node, string detail, FindingConfidence confidence)
        {
            if (_atBoundary == Knowledge.Unknown || (_atBoundary == Knowledge.Yes && kind != LevelSemanticsKind.ConvertNullStyle))
            {
                return;
            }

            var text = FragmentTextRenderer.SourceText(node, node.LastTokenIndex) ?? FragmentTextRenderer.Render(node);
            Findings.Add(new LevelSemanticsFinding(
                kind, text, detail, Catalog.CompatibilityLevel, Advisory: _atBoundary == Knowledge.No, sourcePath, node.StartLine, node.StartColumn, confidence));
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
    }
}
