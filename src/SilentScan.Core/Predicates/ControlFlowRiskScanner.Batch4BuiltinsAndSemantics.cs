using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static partial class ControlFlowRiskScanner
{
    internal sealed partial class Rule
    {
        private bool _languagePinned;
        private readonly HashSet<TSqlFragment> _forXmlContextSubqueries = [];

        private static readonly HashSet<string> LanguageDependentDateNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "month", "mm", "m", "weekday", "dw", "w",
        };

        private static readonly HashSet<string> DateBucketUtcUnits = new(StringComparer.OrdinalIgnoreCase)
        {
            "year", "yy", "yyyy", "quarter", "qq", "q", "month", "mm", "m", "dayofyear", "dy", "y", "day", "dd", "d", "week", "wk", "ww",
        };

        private static readonly HashSet<string> FuzzyMatchFunctions = new(StringComparer.OrdinalIgnoreCase)
        {
            "EDIT_DISTANCE", "EDIT_DISTANCE_SIMILARITY", "JARO_WINKLER_DISTANCE", "JARO_WINKLER_SIMILARITY",
        };

        [GeneratedRegex(@"^ *(?:[+-])?\d{1,3}(?:,\d{3})+(?:\.\d*)?(?:[eE][+-]?\d+)? *$", RegexOptions.None, matchTimeoutMilliseconds: 100)]
        private static partial Regex ThousandsGroupedNumberRegex();

        [GeneratedRegex(@"(?:Z|[+-](?:0\d|1[0-4]):[0-5]\d)\s*$", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 100)]
        private static partial Regex ExplicitOffsetSuffixRegex();

        [GeneratedRegex(@"^[cCdDeEfFgGnNpPrRxX]\d{3,}$", RegexOptions.None, matchTimeoutMilliseconds: 100)]
        private static partial Regex ExcessivePrecisionFormatRegex();

        private void OnBatch4EnterScope(TSqlFragment root, ModuleWalker walker)
        {
            _languagePinned = false;
            _forXmlContextSubqueries.Clear();
            var collector = new Batch4PreScanVisitor(this, walker);
            root.Accept(collector);
        }

        public void OnEnterSetCommandStatement(SetCommandStatement node, ModuleWalker walker)
        {
            if (node.Commands.OfType<GeneralSetCommand>().Any(c => c.CommandType == GeneralSetCommandType.Language))
            {
                _languagePinned = true;
            }
        }

        public void OnEnterGlobalFunctionTableReference(GlobalFunctionTableReference node, ModuleWalker walker)
        {
            if (string.Equals(node.Name.Value, "GENERATE_SERIES", StringComparison.OrdinalIgnoreCase))
            {
                InspectGenerateSeries(node, node.Parameters, walker);
            }
        }

        public void OnEnterFromClause(FromClause node, ModuleWalker walker)
        {
            foreach (var tableRef in node.TableReferences)
            {
                InspectTableReferenceBatch4(tableRef, walker);
            }
        }

        private void InspectTableReferenceBatch4(TableReference tableRef, ModuleWalker walker)
        {
            switch (tableRef)
            {
                case JoinTableReference join:
                    InspectTableReferenceBatch4(join.FirstTableReference, walker);
                    InspectTableReferenceBatch4(join.SecondTableReference, walker);
                    break;
                case JoinParenthesisTableReference paren:
                    InspectTableReferenceBatch4(paren.Join, walker);
                    break;
                case UnpivotedTableReference unpivot:
                    InspectUnpivotNullability(unpivot, walker);
                    break;
                case SchemaObjectFunctionTableReference func
                    when string.Equals(func.SchemaObject.BaseIdentifier.Value, "GENERATE_SERIES", StringComparison.OrdinalIgnoreCase):
                    InspectGenerateSeries(func, func.Parameters, walker);
                    break;
            }
        }

        private void InspectUnpivotNullability(UnpivotedTableReference node, ModuleWalker walker)
        {
            var chain = walker.CurrentScopeChain();
            var sourceTable = node.TableReference is NamedTableReference named
                ? catalog.Find(SchemaObjectNameHelper.Qualify(named.SchemaObject))
                : null;
            var anyNullable = node.InColumns.Any(col =>
            {
                var name = col.MultiPartIdentifier.Identifiers[^1].Value;
                if (sourceTable?.FindColumn(name, catalog.IdentifierComparer) is { } colMeta)
                {
                    return colMeta.IsNullable;
                }

                return walker.ResolveColumnFacts(col, chain).IsNotNull != true;
            });
            if (!anyNullable)
            {
                return;
            }

            EmitBatch4(
                ControlFlowRiskFindingKind.UnpivotDropsNullRows,
                node,
                "UNPIVOT unconditionally filters out NULL values, silently dropping rows where any unpivoted column is NULL.",
                FindingConfidence.Medium,
                walker);
        }

        private void InspectForXmlWithoutType(QuerySpecification node, ModuleWalker walker)
        {
            if (node.ForClause is not XmlForClause xmlFor
                || xmlFor.Options.Any(o => o.OptionKind == XmlForClauseOptions.Type)
                || !_forXmlContextSubqueries.Contains(node))
            {
                return;
            }

            EmitBatch4(
                ControlFlowRiskFindingKind.ForXmlMissingType,
                xmlFor,
                "FOR XML without TYPE returns NVARCHAR(MAX) instead of XML, silently entity-encoding characters in string concatenation or nested FOR XML queries.",
                FindingConfidence.High,
                walker);
        }

        private void InspectGenerateSeries(TSqlFragment node, IList<ScalarExpression> parameters, ModuleWalker walker)
        {
            if (parameters.Count < 2)
            {
                return;
            }

            var startExpr = parameters[0];
            var stopExpr = parameters[1];
            var stepExpr = parameters.Count >= 3 ? parameters[2] : null;

            if (startExpr is NullLiteral || stopExpr is NullLiteral || stepExpr is NullLiteral)
            {
                EmitBatch4(
                    ControlFlowRiskFindingKind.GenerateSeriesEmptyRange,
                    node,
                    "GENERATE_SERIES with a NULL bound or step silently returns 0 rows.",
                    FindingConfidence.High,
                    walker);
                return;
            }

            var chain = walker.CurrentScopeChain();
            var startVal = TryFoldNumericWithCasts(startExpr);
            var stopVal = TryFoldNumericWithCasts(stopExpr);
            var stepVal = stepExpr is not null ? TryFoldNumericWithCasts(stepExpr) : null;
            var startIsTinyInt = TypeOf(startExpr, chain, walker)?.Category == SqlTypeCategory.TinyInt;
            var stopIsTinyInt = TypeOf(stopExpr, chain, walker)?.Category == SqlTypeCategory.TinyInt;

            if (startVal is { } s && stopVal is { } e)
            {
                if (stepExpr is null && s > e && (startIsTinyInt || stopIsTinyInt))
                {
                    EmitBatch4(
                        ControlFlowRiskFindingKind.GenerateSeriesEmptyRange,
                        node,
                        "GENERATE_SERIES on descending TINYINT bounds without an explicit step defaults step to +1 and silently returns 0 rows.",
                        FindingConfidence.High,
                        walker);
                    return;
                }

                if (stepVal is { } st && st != 0m && ((st > 0m && s > e) || (st < 0m && s < e) || ((startIsTinyInt || stopIsTinyInt) && st < 0m)))
                {
                    EmitBatch4(
                        ControlFlowRiskFindingKind.GenerateSeriesEmptyRange,
                        node,
                        "GENERATE_SERIES bounds and step sign cannot reach any value, silently returning 0 rows.",
                        FindingConfidence.High,
                        walker);
                    return;
                }
            }

            if (catalog.CompatibilityLevel is < 170
                && parameters.Any(p => p is VariableReference))
            {
                EmitBatch4(
                    ControlFlowRiskFindingKind.GenerateSeriesFixedEstimateBelow170,
                    node,
                    "Below compatibility level 170, GENERATE_SERIES with parameter/variable bounds uses a fixed 50-row cardinality estimate.",
                    FindingConfidence.Medium,
                    walker);
            }
        }

        private void InspectBatch4FunctionCall(FunctionCall node, ModuleWalker walker)
        {
            if (node.CallTarget is not null)
            {
                InspectSpatialMethodCall(node, walker);
                return;
            }

            var fn = node.FunctionName.Value.ToUpperInvariant();
            switch (fn)
            {
                case "PRODUCT" when node.Parameters.Count == 1:
                    InspectProductDecimalScale(node, walker);
                    break;
                case "VECTORPROPERTY" when node.Parameters.Count == 2:
                    InspectVectorProperty(node, walker);
                    break;
                case "DATE_BUCKET" when node.Parameters.Count is 3 or 4:
                    InspectDateBucket(node, walker);
                    break;
                case "JSON_OBJECTAGG" when node.JsonParameters.Count >= 1:
                    InspectJsonObjectAgg(node, walker);
                    break;
                case "DIFFERENCE" when node.Parameters.Count == 2:
                    InspectDifferenceSoundex(node, walker);
                    break;
                case "DATETIMEFROMPARTS" when node.Parameters.Count == 7:
                    InspectDateTimeFromParts(node, walker);
                    break;
                case "DATENAME" when node.Parameters.Count == 2:
                    InspectDateNameLanguage(node, walker);
                    break;
                case "REVERSE" when node.Parameters.Count == 1:
                    InspectReverseSurrogates(node, walker);
                    break;
                case "FORMAT" when node.Parameters.Count is 2 or 3:
                    InspectFormatPitfalls(node, walker);
                    break;
                case "COMPRESS" when node.Parameters.Count == 1:
                    InspectCompressEmpty(node, walker);
                    break;
                default:
                    if (FuzzyMatchFunctions.Contains(fn))
                    {
                        InspectFuzzyMatchCollation(node, walker);
                    }

                    break;
            }
        }

        private void InspectProductDecimalScale(FunctionCall node, ModuleWalker walker)
        {
            var chain = walker.CurrentScopeChain();
            if (TypeOf(node.Parameters[0], chain, walker) is { Category: SqlTypeCategory.Decimal, Scale: > 6 } type)
            {
                EmitBatch4(
                    ControlFlowRiskFindingKind.ProductDecimalScaleNarrowed,
                    node,
                    $"PRODUCT() converts {type} inputs and the output to scale 6 before multiplying, silently rounding fractional digits past scale 6.",
                    FindingConfidence.High,
                    walker);
            }
        }

        private void InspectVectorProperty(FunctionCall node, ModuleWalker walker)
        {
            if (node.Parameters[1] is not StringLiteral literal)
            {
                return;
            }

            var trimmed = literal.Value.TrimEnd(' ').ToLowerInvariant();
            if (trimmed is not ("basetype" or "dimensions") || literal.Value.Length == 0 || literal.Value.Length > 256)
            {
                EmitBatch4(
                    ControlFlowRiskFindingKind.VectorPropertyUnknownName,
                    node,
                    $"VECTORPROPERTY property '{literal.Value}' is unrecognized and silently returns NULL (only 'BaseType' and 'Dimensions' are valid).",
                    FindingConfidence.High,
                    walker);
            }
        }

        private void InspectDateBucket(FunctionCall node, ModuleWalker walker)
        {
            if (node.Parameters.Count == 4 && node.Parameters[3] is NullLiteral)
            {
                EmitBatch4(
                    ControlFlowRiskFindingKind.DateBucketUtcOrNullOrigin,
                    node,
                    "DATE_BUCKET with a NULL 4th origin argument silently falls back to the default origin 1900-01-01 +00:00 instead of returning NULL.",
                    FindingConfidence.High,
                    walker);
                return;
            }

            var unit = FragmentTextRenderer.SourceText(node.Parameters[0], node.Parameters[0].LastTokenIndex)
                ?? FragmentTextRenderer.Render(node.Parameters[0]);
            if (!DateBucketUtcUnits.Contains(unit))
            {
                return;
            }

            var chain = walker.CurrentScopeChain();
            if (TypeOf(node.Parameters[2], chain, walker)?.Category == SqlTypeCategory.DateTimeOffset
                && DateTimeOffsetLiteralHasNonZeroOffset(node.Parameters[2]))
            {
                EmitBatch4(
                    ControlFlowRiskFindingKind.DateBucketUtcOrNullOrigin,
                    node,
                    $"DATE_BUCKET({unit}, ...) on DATETIMEOFFSET computes bucket boundaries in UTC rather than the value's local clock.",
                    FindingConfidence.High,
                    walker);
            }
        }

        private static bool DateTimeOffsetLiteralHasNonZeroOffset(ScalarExpression expr) => expr switch
        {
            CastCall cast => DateTimeOffsetLiteralHasNonZeroOffset(cast.Parameter),
            ConvertCall convert => DateTimeOffsetLiteralHasNonZeroOffset(convert.Parameter),
            StringLiteral str => ExplicitOffsetSuffixRegex().IsMatch(str.Value) && !str.Value.TrimEnd().EndsWith("+00:00", StringComparison.Ordinal) && !str.Value.TrimEnd().EndsWith("-00:00", StringComparison.Ordinal) && !str.Value.TrimEnd().EndsWith("Z", StringComparison.OrdinalIgnoreCase),
            FunctionCall { FunctionName.Value: var fn } when string.Equals(fn, "SWITCHOFFSET", StringComparison.OrdinalIgnoreCase) => true,
            _ => false,
        };

        private void InspectJsonObjectAgg(FunctionCall node, ModuleWalker walker)
        {
            if (node.JsonParameters.Any(kv => kv.JsonKeyName is Literal))
            {
                EmitBatch4(
                    ControlFlowRiskFindingKind.JsonObjectAggDuplicateKey,
                    node,
                    "JSON_OBJECTAGG with a constant key expression produces duplicate keys when more than one row is aggregated.",
                    FindingConfidence.High,
                    walker);
            }
        }

        private void InspectDifferenceSoundex(FunctionCall node, ModuleWalker walker)
        {
            if (catalog.CompatibilityLevel is < 110)
            {
                return;
            }

            foreach (var param in node.Parameters)
            {
                if (param is StringLiteral lit && LevelSemantics.SoundexDiffers(lit.Value, out var legacy, out var modern))
                {
                    EmitBatch4(
                        ControlFlowRiskFindingKind.DifferenceUsesLegacySoundex,
                        node,
                        $"DIFFERENCE() always uses pre-110 SOUNDEX ('{lit.Value}' -> {legacy} instead of {modern}) even at compatibility level 110+.",
                        FindingConfidence.High,
                        walker);
                    return;
                }
            }
        }

        private void InspectDateTimeFromParts(FunctionCall node, ModuleWalker walker)
        {
            if (LiteralComparisonFolder.TryFoldToNumeric(node.Parameters[6]) is not { } ms
                || decimal.Truncate(ms) != ms
                || ms < 0m
                || ms > 999m)
            {
                return;
            }

            var mod = (int)ms % 10;
            if (mod is not (0 or 3 or 7))
            {
                EmitBatch4(
                    ControlFlowRiskFindingKind.DateTimeFromPartsMsRounding,
                    node,
                    $"DATETIMEFROMPARTS rounds millisecond {(int)ms} to 1/300-second DATETIME ticks (and 23:59:59.999 rolls over to the next day).",
                    FindingConfidence.High,
                    walker);
            }
        }

        private void InspectDateNameLanguage(FunctionCall node, ModuleWalker walker)
        {
            if (_languagePinned)
            {
                return;
            }

            var unit = FragmentTextRenderer.SourceText(node.Parameters[0], node.Parameters[0].LastTokenIndex)
                ?? FragmentTextRenderer.Render(node.Parameters[0]);
            if (!LanguageDependentDateNames.Contains(unit))
            {
                return;
            }

            EmitBatch4(
                ControlFlowRiskFindingKind.DateNameLanguageDependent,
                node,
                $"DATENAME({unit}, ...) depends on the session's SET LANGUAGE setting.",
                FindingConfidence.Medium,
                walker);
        }

        private void InspectReverseSurrogates(FunctionCall node, ModuleWalker walker)
        {
            if (node.Parameters[0] is not StringLiteral { IsNational: true } lit)
            {
                return;
            }

            var hasSurrogatePair = false;
            for (var i = 0; i + 1 < lit.Value.Length; i++)
            {
                if (char.IsSurrogatePair(lit.Value[i], lit.Value[i + 1]))
                {
                    hasSurrogatePair = true;
                    break;
                }
            }

            if (!hasSurrogatePair)
            {
                return;
            }

            var collation = lit.Collation?.Value is { } explicitName ? new Collation(explicitName) : catalog.DefaultCollation;
            if (collation is null || !SupplementaryCharacters.HoldsSupplementaryCharacters(collation))
            {
                EmitBatch4(
                    ControlFlowRiskFindingKind.ReverseSplitsSurrogates,
                    node,
                    "REVERSE() on NVARCHAR without an _SC collation reverses UTF-16 code units individually, splitting surrogate pairs.",
                    FindingConfidence.High,
                    walker);
            }
        }

        private void InspectFuzzyMatchCollation(FunctionCall node, ModuleWalker walker)
        {
            if (node.Parameters.Count < 2)
            {
                return;
            }

            var chain = walker.CurrentScopeChain();
            foreach (var param in node.Parameters.Take(2))
            {
                var col = TypeOf(param, chain, walker)?.Collation ?? catalog.DefaultCollation;
                if (col is { IsCaseSensitive: false } || (col is not null && col.Name.Contains("_AI", StringComparison.OrdinalIgnoreCase)))
                {
                    EmitBatch4(
                        ControlFlowRiskFindingKind.FuzzyMatchCollationBlind,
                        node,
                        $"{node.FunctionName.Value}() compares raw code units ignoring collation '{col.Name}' (case/accent differences reduce similarity).",
                        FindingConfidence.Medium,
                        walker);
                    return;
                }
            }
        }

        private void InspectFormatPitfalls(FunctionCall node, ModuleWalker walker)
        {
            if (LiteralComparisonFolder.TryFoldToString(node.Parameters[1]) is not { } fmt)
            {
                return;
            }

            if (fmt.Length > 4000)
            {
                EmitBatch4(
                    ControlFlowRiskFindingKind.TryParseAndFormatPitfalls,
                    node,
                    "FORMAT() silently truncates formatted output at 4000 UTF-16 characters.",
                    FindingConfidence.High,
                    walker);
                return;
            }

            var chain = walker.CurrentScopeChain();
            if (ExcessivePrecisionFormatRegex().IsMatch(fmt) && TypeOf(node.Parameters[0], chain, walker)?.IsNumericFamily == true)
            {
                EmitBatch4(
                    ControlFlowRiskFindingKind.TryParseAndFormatPitfalls,
                    node,
                    $"FORMAT() treats precision specifier '{fmt}' (>= 100) as a custom format string rather than a standard numeric format.",
                    FindingConfidence.High,
                    walker);
            }
        }

        private void InspectCompressEmpty(FunctionCall node, ModuleWalker walker)
        {
            var isEmpty = node.Parameters[0] is StringLiteral { Value.Length: 0 }
                || node.Parameters[0] is BinaryLiteral { Value: "0x" or "0X" };
            if (isEmpty)
            {
                EmitBatch4(
                    ControlFlowRiskFindingKind.TryParseAndFormatPitfalls,
                    node,
                    "COMPRESS() on an empty string or empty binary returns 0x (0 bytes) rather than a valid gzip stream.",
                    FindingConfidence.Low,
                    walker);
            }
        }

        private void InspectSpatialMethodCall(FunctionCall node, ModuleWalker walker)
        {
            var method = node.FunctionName.Value;
            var isEnvelope = string.Equals(method, "STEnvelope", StringComparison.OrdinalIgnoreCase);
            var isBuffer = string.Equals(method, "STBuffer", StringComparison.OrdinalIgnoreCase)
                || string.Equals(method, "BufferWithTolerance", StringComparison.OrdinalIgnoreCase)
                || string.Equals(method, "BufferWithCurves", StringComparison.OrdinalIgnoreCase);
            if (!isEnvelope && !isBuffer)
            {
                return;
            }

            var targetText = FragmentTextRenderer.Render(node.CallTarget);
            if (isEnvelope && targetText.Contains("geometry::Point", StringComparison.OrdinalIgnoreCase))
            {
                EmitBatch4(
                    ControlFlowRiskFindingKind.SpatialPrecisionAndNoOp,
                    node,
                    "geometry.STEnvelope() silently expands degenerate point/line bounds by 1e-8 (or 1e-6 for curves).",
                    FindingConfidence.Medium,
                    walker);
                return;
            }

            if (isBuffer && node.Parameters.Count >= 1 && TryFoldDouble(node.Parameters[0]) is { } dist && dist != 0d)
            {
                var isGeography = targetText.Contains("geography::", StringComparison.OrdinalIgnoreCase)
                    || TypeOfCallTarget(node.CallTarget, walker)?.Category == SqlTypeCategory.Geography;
                if (!isGeography)
                {
                    InspectPlanarGeometryBuffer(node, method, dist, walker);
                    return;
                }

                if (Math.Abs(dist) <= 0.006356752314245179d)
                {
                    EmitBatch4(
                        ControlFlowRiskFindingKind.SpatialPrecisionAndNoOp,
                        node,
                        $"{method}({dist.ToString(CultureInfo.InvariantCulture)}) on geography is below semiMinorAxis * 1e-9 (~6.36 mm on WGS84) and silently returns the unbuffered input.",
                        FindingConfidence.High,
                        walker);
                    return;
                }

                if (string.Equals(method, "BufferWithTolerance", StringComparison.OrdinalIgnoreCase)
                    && node.Parameters.Count >= 3
                    && TryFoldDouble(node.Parameters[1]) is { } tol && tol > 0d
                    && LiteralComparisonFolder.TryFoldToNumeric(node.Parameters[2]) is { } rel)
                {
                    var minTol = rel == 1m ? 0.001d : 0.001d * Math.Abs(dist);
                    if (tol < minTol)
                    {
                        EmitBatch4(
                            ControlFlowRiskFindingKind.SpatialPrecisionAndNoOp,
                            node,
                            $"geography.BufferWithTolerance() silently floors tolerance {tol.ToString(CultureInfo.InvariantCulture)} to 0.001 * |distance|.",
                            FindingConfidence.High,
                            walker);
                    }
                }
            }
        }

        private SqlType? TypeOfCallTarget(CallTarget callTarget, ModuleWalker walker)
        {
            if (callTarget is MultiPartIdentifierCallTarget multi && multi.MultiPartIdentifier.Identifiers.Count == 1)
            {
                var colRef = new ColumnReferenceExpression { MultiPartIdentifier = multi.MultiPartIdentifier };
                return TypeOf(colRef, walker.CurrentScopeChain(), walker);
            }

            return null;
        }

        private static decimal? TryFoldNumericWithCasts(ScalarExpression expr) => AstUnwrap.Scalar(expr) switch
        {
            CastCall cast => TryFoldNumericWithCasts(cast.Parameter),
            ConvertCall convert => TryFoldNumericWithCasts(convert.Parameter),
            var other => LiteralComparisonFolder.TryFoldToNumeric(other),
        };

        private static double? TryFoldDouble(ScalarExpression expr)
        {
            if (LiteralComparisonFolder.TryFoldToNumeric(expr) is { } dec)
            {
                return (double)dec;
            }

            return AstUnwrap.Scalar(expr) switch
            {
                RealLiteral real when double.TryParse(real.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
                UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative, Expression: var inner }
                    when TryFoldDouble(inner) is { } d => -d,
                _ => null,
            };
        }

        private SqlType? TypeOf(ScalarExpression expr, ScopeChain chain, ModuleWalker walker) =>
            ScalarExpressionResolver.ResolveScalarType(
                expr, chain, sourcePath, new ScalarExpressionResolver.ScalarTypeContext(null, catalog.TypeAliases, catalog, _declaredVariableTypes));

        private SqlType? ResolveDataType(DataTypeReference dataType) =>
            SqlTypeReferenceResolver.Resolve(dataType, null, catalog.TypeAliases);

        private void EmitBatch4(ControlFlowRiskFindingKind kind, TSqlFragment node, string detail, FindingConfidence confidence, ModuleWalker walker) =>
            Findings.Add(new ControlFlowRiskFinding(
                kind,
                CurrentModule(walker),
                sourcePath,
                node.StartLine,
                node.StartColumn,
                detail,
                confidence));

        private sealed partial class Batch4PreScanVisitor(Rule owner, ModuleWalker walker) : TSqlFragmentVisitor
        {
            public override void ExplicitVisit(RealLiteral node)
            {
                if ((node.Value.Contains('e') || node.Value.Contains('E'))
                    && double.TryParse(node.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                    && d != 0d && Math.Abs(d) < 2.2250738585072011e-308d)
                {
                    owner.EmitBatch4(
                        ControlFlowRiskFindingKind.FloatLiteralUnderflow,
                        node,
                        $"Floating-point literal '{node.Value}' is below DBL_MIN (~2.225e-308) and is silently flushed to 0.0.",
                        FindingConfidence.High,
                        walker);
                }
                else if (node.Value.Contains('e') || node.Value.Contains('E'))
                {
                    if (double.TryParse(node.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var zeroCheck) && zeroCheck == 0d
                        && node.Value.Any(c => c is >= '1' and <= '9'))
                    {
                        owner.EmitBatch4(
                            ControlFlowRiskFindingKind.FloatLiteralUnderflow,
                            node,
                            $"Floating-point literal '{node.Value}' underflows DBL_MIN (~2.225e-308) and is silently flushed to 0.0.",
                            FindingConfidence.High,
                            walker);
                    }
                }
            }

            public override void ExplicitVisit(TryParseCall node)
            {
                InspectParseLike(node, node.StringValue, node.DataType, isTryParse: true);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(ParseCall node)
            {
                InspectParseLike(node, node.StringValue, node.DataType, isTryParse: false);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(BinaryExpression node)
            {
                if (node.BinaryExpressionType == BinaryExpressionType.Add)
                {
                    MarkForXmlSubquery(node.FirstExpression);
                    MarkForXmlSubquery(node.SecondExpression);
                }

                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(FunctionCall node)
            {
                foreach (var param in node.Parameters)
                {
                    MarkForXmlSubquery(param);
                }

                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(SetVariableStatement node)
            {
                MarkForXmlSubquery(node.Expression);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(SelectScalarExpression node)
            {
                if (node.Expression is ScalarSubquery sub && sub.QueryExpression is QuerySpecification spec)
                {
                    owner._forXmlContextSubqueries.Add(spec);
                }

                base.ExplicitVisit(node);
            }

            private void MarkForXmlSubquery(ScalarExpression? expr)
            {
                if (AstUnwrap.Scalar(expr) is ScalarSubquery { QueryExpression: QuerySpecification spec })
                {
                    owner._forXmlContextSubqueries.Add(spec);
                }
            }

            private void InspectParseLike(TSqlFragment node, ScalarExpression stringValue, DataTypeReference dataType, bool isTryParse)
            {
                if (stringValue is not StringLiteral lit
                    || owner.ResolveDataType(dataType) is not { } target)
                {
                    return;
                }

                if (isTryParse && target.Category is SqlTypeCategory.Float or SqlTypeCategory.Real && ThousandsGroupedNumberRegex().IsMatch(lit.Value))
                {
                    owner.EmitBatch4(
                        ControlFlowRiskFindingKind.TryParseAndFormatPitfalls,
                        node,
                        $"TRY_PARSE('{lit.Value}' AS {target}) uses NumberStyles.Float without AllowThousands and silently returns NULL.",
                        FindingConfidence.High,
                        walker);
                    return;
                }

                if (isTryParse && target.Category == SqlTypeCategory.Decimal)
                {
                    var digitsCount = lit.Value.TrimStart(' ', '+', '-', '0').Count(char.IsAsciiDigit);
                    if (digitsCount > 38)
                    {
                        owner.EmitBatch4(
                            ControlFlowRiskFindingKind.TryParseAndFormatPitfalls,
                            node,
                            $"TRY_PARSE('{lit.Value}' AS {target}) counts trailing zeros toward the 38-digit precision limit and silently returns NULL.",
                            FindingConfidence.High,
                            walker);
                        return;
                    }
                }

                if (target.Category is SqlTypeCategory.Date or SqlTypeCategory.Time or SqlTypeCategory.SmallDateTime or SqlTypeCategory.DateTime or SqlTypeCategory.DateTime2
                    && ExplicitOffsetSuffixRegex().IsMatch(lit.Value))
                {
                    owner.EmitBatch4(
                        ControlFlowRiskFindingKind.TryParseAndFormatPitfalls,
                        node,
                        $"{(isTryParse ? "TRY_PARSE" : "PARSE")}('{lit.Value}' AS {target}) converts the explicit timezone offset to the host OS timezone and drops the offset.",
                        FindingConfidence.High,
                        walker);
                    return;
                }

                if (target.Category is SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt)
                {
                    var trimmed = lit.Value.Trim();
                    if (ZeroFractionNumberRegex().IsMatch(trimmed))
                    {
                        owner.EmitBatch4(
                            ControlFlowRiskFindingKind.TryParseAndFormatPitfalls,
                            node,
                            $"{(isTryParse ? "TRY_PARSE" : "PARSE")}('{lit.Value}' AS {target}) uses NumberStyles.Number and accepts zero-fraction decimals unlike CAST/CONVERT.",
                            FindingConfidence.High,
                            walker);
                        return;
                    }

                    if (isTryParse && (ParenthesizedOrCurrencyNumberRegex().IsMatch(trimmed)))
                    {
                        owner.EmitBatch4(
                            ControlFlowRiskFindingKind.TryParseAndFormatPitfalls,
                            node,
                            $"TRY_PARSE('{lit.Value}' AS {target}) uses NumberStyles.Number without AllowParentheses/AllowCurrencySymbol and silently returns NULL.",
                            FindingConfidence.High,
                            walker);
                        return;
                    }
                }

                if (isTryParse && target.Category == SqlTypeCategory.Decimal && ParenthesizedOrCurrencyNumberRegex().IsMatch(lit.Value.Trim()))
                {
                    owner.EmitBatch4(
                        ControlFlowRiskFindingKind.TryParseAndFormatPitfalls,
                        node,
                        $"TRY_PARSE('{lit.Value}' AS {target}) uses NumberStyles.Number without AllowParentheses/AllowCurrencySymbol and silently returns NULL.",
                        FindingConfidence.High,
                        walker);
                    return;
                }

                if (target.Category is SqlTypeCategory.Date or SqlTypeCategory.Time or SqlTypeCategory.SmallDateTime
                    or SqlTypeCategory.DateTime or SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset
                    && (TimeOnlyLiteralRegex().IsMatch(lit.Value) || MonthDayOnlyLiteralRegex().IsMatch(lit.Value)))
                {
                    owner.EmitBatch4(
                        ControlFlowRiskFindingKind.TryParseAndFormatPitfalls,
                        node,
                        $"{(isTryParse ? "TRY_PARSE" : "PARSE")}('{lit.Value}' AS {target}) omits DateTimeStyles.NoCurrentDateDefault and silently fills today's server OS date.",
                        FindingConfidence.High,
                        walker);
                }
            }

            [System.Text.RegularExpressions.GeneratedRegex(@"^[+-]?\d+\.0+$")]
            private static partial System.Text.RegularExpressions.Regex ZeroFractionNumberRegex();

            [System.Text.RegularExpressions.GeneratedRegex(@"^(\(.*\)|\$)")]
            private static partial System.Text.RegularExpressions.Regex ParenthesizedOrCurrencyNumberRegex();

            [System.Text.RegularExpressions.GeneratedRegex(@"^\s*\d{1,2}:\d{2}(:\d{2}(\.\d+)?)?\s*(AM|PM)?\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
            private static partial System.Text.RegularExpressions.Regex TimeOnlyLiteralRegex();

            [System.Text.RegularExpressions.GeneratedRegex(@"^\s*\d{1,2}[/-]\d{1,2}\s*$")]
            private static partial System.Text.RegularExpressions.Regex MonthDayOnlyLiteralRegex();
        }

        private void InspectPlanarGeometryBuffer(FunctionCall node, string method, double dist, ModuleWalker walker)
        {
            if (node.CallTarget is not ExpressionCallTarget { Expression: FunctionCall { FunctionName.Value: var ctorName, Parameters: [StringLiteral wktLit, ..] } }
                || (!ctorName.Equals("STGeomFromText", StringComparison.OrdinalIgnoreCase) && !ctorName.Equals("Parse", StringComparison.OrdinalIgnoreCase))
                || TryComputeWktDiagonal(wktLit.Value) is not { } diag
                || diag <= 0d)
            {
                return;
            }

            if (Math.Abs(dist) <= diag * 1e-12d)
            {
                EmitBatch4(
                    ControlFlowRiskFindingKind.SpatialPrecisionAndNoOp,
                    node,
                    $"geometry.{method}({dist.ToString(CultureInfo.InvariantCulture)}) is <= bounding-box diagonal * 1e-12 and silently returns the unbuffered input.",
                    FindingConfidence.High,
                    walker);
                return;
            }

            if (string.Equals(method, "BufferWithTolerance", StringComparison.OrdinalIgnoreCase)
                && node.Parameters.Count >= 3
                && TryFoldDouble(node.Parameters[1]) is { } tol && tol > 0d
                && LiteralComparisonFolder.TryFoldToNumeric(node.Parameters[2]) is { } rel)
            {
                var effectiveTol = rel == 1m ? tol * Math.Abs(dist) : tol;
                if (dist <= effectiveTol)
                {
                    effectiveTol = dist;
                }

                if (diag < effectiveTol)
                {
                    EmitBatch4(
                        ControlFlowRiskFindingKind.SpatialPrecisionAndNoOp,
                        node,
                        $"geometry.BufferWithTolerance() with tolerance {effectiveTol.ToString(CultureInfo.InvariantCulture)} >= bounding-box diagonal collapses multi-point geometry to a single point buffer.",
                        FindingConfidence.High,
                        walker);
                }
            }
        }

        private static double? TryComputeWktDiagonal(string wkt)
        {
            var matches = CoordinatePairRegex().Matches(wkt);
            if (matches.Count < 2)
            {
                return null;
            }

            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            foreach (System.Text.RegularExpressions.Match m in matches)
            {
                if (!double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
                    || !double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
                {
                    return null;
                }

                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }

            var dx = maxX - minX;
            var dy = maxY - minY;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        [System.Text.RegularExpressions.GeneratedRegex(@"([+-]?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?)\s+([+-]?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?)")]
        private static partial System.Text.RegularExpressions.Regex CoordinatePairRegex();
    }
}
