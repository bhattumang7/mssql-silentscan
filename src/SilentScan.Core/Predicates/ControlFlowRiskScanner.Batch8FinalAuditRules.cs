using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static partial class ControlFlowRiskScanner
{
    internal sealed partial class Rule
    {
        private readonly Dictionary<string, HashSet<string>> _schemaBoundViewBaseTables = new(StringComparer.OrdinalIgnoreCase);
        private bool _inTriggerBody;

        private void OnBatch8EnterScope(TSqlBatch batch, ModuleWalker walker)
        {
            var visitor = new Batch8PreScanVisitor(this, walker);
            batch.Accept(visitor);
        }

        private void InspectBatch8FunctionCall(FunctionCall node, ModuleWalker walker)
        {
            if (node.CallTarget is not null)
            {
                return;
            }

            var name = node.FunctionName.Value.ToUpperInvariant();
            var scope = walker.CurrentScopeChain();

            switch (name)
            {
                case "DECOMPRESS" when node.Parameters.Count == 1:
                    if (UnwrapParens(node.Parameters[0]) is BinaryLiteral { Value: "0x" or "0X" })
                    {
                        EmitBatch6(ControlFlowRiskFindingKind.DecompressEmptyBinaryNoError, node, "DECOMPRESS(0x) silently returns 0x instead of raising Msg 9826", walker);
                    }

                    break;

                case "SET_BIT" when node.Parameters.Count == 3:
                    if (TypeOf(node.Parameters[0], scope, walker)?.IsBinaryFamily == true
                        && LiteralComparisonFolder.TryFoldToNumeric(node.Parameters[2]) is { } bitVal
                        && bitVal != 0m
                        && bitVal != 1m)
                    {
                        EmitBatch6(ControlFlowRiskFindingKind.SetBitBinaryCoercesInvalidBit, node.Parameters[2], $"SET_BIT on binary coerces invalid bit_value {bitVal.ToString(CultureInfo.InvariantCulture)} by its low byte", walker);
                    }

                    break;

                case "ROUND" when node.Parameters.Count == 3:
                    if (UnwrapParens(node.Parameters[2]) is NullLiteral)
                    {
                        EmitBatch6(ControlFlowRiskFindingKind.RoundNullFunctionIgnored, node.Parameters[2], "ROUND(x, length, NULL) treats NULL operation flag as 0 in scalar mode and can leak prior row state in Batch Mode", walker);
                    }

                    break;

                case "REGEXP_INSTR" when node.Parameters.Count >= 5:
                    if (UnwrapParens(node.Parameters[4]) is NullLiteral)
                    {
                        EmitBatch6(ControlFlowRiskFindingKind.RegexpInstrNullReturnOptionIgnored, node.Parameters[4], "REGEXP_INSTR omits NULL check on return_option (5th argument)", walker);
                    }

                    break;

                case "BASE64_ENCODE" when node.Parameters.Count == 2:
                    if (UnwrapParens(node.Parameters[1]) is NullLiteral)
                    {
                        EmitBatch6(ControlFlowRiskFindingKind.Base64EncodeNullUrlSafeIgnored, node.Parameters[1], "BASE64_ENCODE(expr, NULL) treats NULL url_safe as 0 instead of returning NULL", walker);
                    }

                    break;

                case "RADIANS" or "DEGREES" when node.Parameters.Count == 1:
                    if (TypeOf(node.Parameters[0], scope, walker) is { } angleType
                        && (angleType.Category is SqlTypeCategory.Money or SqlTypeCategory.SmallMoney
                            || (angleType.Category == SqlTypeCategory.Decimal && (angleType.Precision ?? 0) > 15)))
                    {
                        EmitBatch6(ControlFlowRiskFindingKind.MoneyOrDecimalAnglePrecisionLoss, node, $"{name} on {angleType.Category} loses precision via 4-decimal money or 53-bit float conversion", walker);
                    }

                    break;

                case "LOWER" or "UPPER" when node.Parameters.Count == 1:
                    if (TypeOf(node.Parameters[0], scope, walker) is { IsNonUnicodeString: true, IsMax: false, Length: >= 2667, Collation: { } col }
                        && (col.IsUtf8 || LevelSemantics.IsDbcsCodePage(CollationCodePageCatalog.TryGetCodePage(col.Name))))
                    {
                        EmitBatch6(ControlFlowRiskFindingKind.ChangeCaseUtf8ExpansionTruncatesToEmpty, node, $"{name} on non-MAX UTF-8/DBCS varchar silently returns '' if case folding expands past 8000 bytes", walker);
                    }

                    break;

                case "STUFF" when node.Parameters.Count == 4:
                    if (UnwrapParens(node.Parameters[3]) is NullLiteral)
                    {
                        EmitBatch6(ControlFlowRiskFindingKind.StuffNullReplacementDeletesChars, node.Parameters[3], "STUFF(expr, start, len, NULL) deletes characters instead of returning NULL", walker);
                    }

                    break;

                case "VECTOR_NORMALIZE" when node.Parameters.Count == 2:
                    if (IsZeroVectorExpression(node.Parameters[0]))
                    {
                        EmitBatch6(ControlFlowRiskFindingKind.VectorZeroNormSilentResult, node, "VECTOR_NORMALIZE on zero-norm vector silently returns the zero vector unchanged", walker);
                    }

                    break;

                case "VECTOR_DISTANCE" when node.Parameters.Count == 3:
                    if (string.Equals(LiteralComparisonFolder.TryFoldToString(node.Parameters[0]), "cosine", StringComparison.OrdinalIgnoreCase)
                        && (IsZeroVectorExpression(node.Parameters[1]) || IsZeroVectorExpression(node.Parameters[2])))
                    {
                        EmitBatch6(ControlFlowRiskFindingKind.VectorZeroNormSilentResult, node, "VECTOR_DISTANCE('cosine', ...) on zero vector silently returns 1.0", walker);
                    }

                    break;

                case "BINARY_CHECKSUM" when node.Parameters.Count >= 1:
                    InspectBinaryChecksum(node, scope, walker);
                    break;
            }
        }

        private void InspectBinaryChecksum(FunctionCall node, ScopeChain scope, ModuleWalker walker)
        {
            foreach (var param in node.Parameters)
            {
                if (UnwrapParens(param) is NullLiteral)
                {
                    EmitBatch6(ControlFlowRiskFindingKind.BinaryChecksumDropsNonComparableOrNull, param, "BINARY_CHECKSUM silently drops untyped NULL literals", walker);
                    return;
                }

                var cat = TypeOf(param, scope, walker)?.Category;
                if (cat is SqlTypeCategory.Text or SqlTypeCategory.NText or SqlTypeCategory.Image
                    or SqlTypeCategory.Xml or SqlTypeCategory.Json or SqlTypeCategory.Vector
                    or SqlTypeCategory.Geometry or SqlTypeCategory.Geography)
                {
                    EmitBatch6(ControlFlowRiskFindingKind.BinaryChecksumDropsNonComparableOrNull, param, $"BINARY_CHECKSUM silently drops non-comparable {cat} argument", walker);
                    return;
                }
            }
        }

        private void InspectBatch8ConvertCall(ConvertCall node, ModuleWalker walker)
        {
            if (SqlTypeReferenceResolver.Resolve(node.DataType, columnCollation: null, catalog.TypeAliases)?.Category == SqlTypeCategory.Xml
                && LiteralComparisonFolder.TryFoldToNumeric(node.Style) is 2m or 3m
                && LiteralComparisonFolder.TryFoldToString(node.Parameter) is { } xmlText
                && xmlText.Contains("<!DOCTYPE", StringComparison.OrdinalIgnoreCase))
            {
                EmitBatch6(ControlFlowRiskFindingKind.ConvertXmlStripsDoctypeDtd, node, "CONVERT(XML, ..., 2|3) strips DOCTYPE and ignores external DTD subsets (warning 6338)", walker);
            }
        }

        private static bool IsZeroVectorExpression(ScalarExpression expr)
        {
            var unwrapped = UnwrapParens(expr);
            string? text = unwrapped switch
            {
                CastCall c => LiteralComparisonFolder.TryFoldToString(c.Parameter),
                ConvertCall cv => LiteralComparisonFolder.TryFoldToString(cv.Parameter),
                StringLiteral s => s.Value,
                _ => null,
            };

            if (text is null || !ZeroVectorLiteralRegex().IsMatch(text))
            {
                return false;
            }

            if (unwrapped is CastCall cc && SqlTypeReferenceResolver.Resolve(cc.DataType, columnCollation: null)?.Category != SqlTypeCategory.Vector)
            {
                return false;
            }

            if (unwrapped is ConvertCall cvc && SqlTypeReferenceResolver.Resolve(cvc.DataType, columnCollation: null)?.Category != SqlTypeCategory.Vector)
            {
                return false;
            }

            return true;
        }

        [GeneratedRegex(@"^\s*\[\s*(?:[+-]?0+(?:\.0+)?\s*,\s*)*[+-]?0+(?:\.0+)?\s*\]\s*$")]
        private static partial Regex ZeroVectorLiteralRegex();

        [GeneratedRegex(@"<(?:\w+:)?restriction\b[^>]*\bbase\s*=\s*[""'](?:\w+:)?(integer|int|long|short|byte|decimal|float|double|boolean|dateTime|date|time|duration|gDay|gMonth|gYear|gMonthDay|gYearMonth|positiveInteger|nonNegativeInteger|negativeInteger|nonPositiveInteger|unsignedLong|unsignedInt|unsignedShort|unsignedByte)[""'][^>]*>(.*?)</(?:\w+:)?restriction>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
        private static partial Regex XsdRestrictionRegex();

        [GeneratedRegex(@"<(?:\w+:)?pattern\b[^>]*\bvalue\s*=\s*[""']([^""']*)[""']", RegexOptions.IgnoreCase)]
        private static partial Regex XsdPatternRegex();

        [GeneratedRegex(@"<(?:\w+:)?(enumeration|minInclusive|maxInclusive|minExclusive|maxExclusive)\b", RegexOptions.IgnoreCase)]
        private static partial Regex XsdFloatFacetRegex();

        private sealed class Batch8PreScanVisitor(Rule owner, ModuleWalker walker) : TSqlFragmentVisitor
        {
            private bool _hasNonConformingIccSetOption;

            public override void ExplicitVisit(CreateTriggerStatement node) => VisitTrigger(node, base.ExplicitVisit);
            public override void ExplicitVisit(AlterTriggerStatement node) => VisitTrigger(node, base.ExplicitVisit);
            public override void ExplicitVisit(CreateOrAlterTriggerStatement node) => VisitTrigger(node, base.ExplicitVisit);

            private void VisitTrigger<T>(T node, Action<T> visitBase) where T : TriggerStatementBody
            {
                var prev = owner._inTriggerBody;
                owner._inTriggerBody = true;
                try
                {
                    visitBase(node);
                }
                finally
                {
                    owner._inTriggerBody = prev;
                }
            }

            public override void ExplicitVisit(PredicateSetStatement node)
            {
                if (!node.IsOn && node.Options.HasFlag(SetOptions.AnsiNulls | SetOptions.QuotedIdentifier | SetOptions.ConcatNullYieldsNull | SetOptions.AnsiWarnings | SetOptions.AnsiPadding))
                {
                    _hasNonConformingIccSetOption = true;
                }
                else if (node.IsOn && node.Options.HasFlag(SetOptions.NumericRoundAbort))
                {
                    _hasNonConformingIccSetOption = true;
                }

                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(CreateViewStatement node)
            {
                RecordSchemaBoundView(node.SchemaObjectName, node.ViewOptions, node.SelectStatement);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(AlterViewStatement node)
            {
                RecordSchemaBoundView(node.SchemaObjectName, node.ViewOptions, node.SelectStatement);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(CreateOrAlterViewStatement node)
            {
                RecordSchemaBoundView(node.SchemaObjectName, node.ViewOptions, node.SelectStatement);
                base.ExplicitVisit(node);
            }

            private void RecordSchemaBoundView(SchemaObjectName name, IList<ViewOption> options, SelectStatement select)
            {
                if (!options.Any(o => o.OptionKind == ViewOptionKind.SchemaBinding))
                {
                    return;
                }

                var key = NormalizeObjectKey(name);
                var tableCollector = new NodeCollector<NamedTableReference>();
                select.Accept(tableCollector);
                var baseTables = new HashSet<string>(tableCollector.Nodes.Select(t => NormalizeObjectKey(t.SchemaObject)), StringComparer.OrdinalIgnoreCase);
                owner._schemaBoundViewBaseTables[key] = baseTables;
            }

            public override void ExplicitVisit(NamedTableReference node)
            {
                if (node.TableHints.Any(h => h.HintKind == TableHintKind.NoExpand))
                {
                    var key = NormalizeObjectKey(node.SchemaObject);
                    var hasMaskedBase = false;
                    if (owner._schemaBoundViewBaseTables.TryGetValue(key, out var baseTables))
                    {
                        hasMaskedBase = baseTables.Any(bt => owner.Catalog.Find(bt, walker.CurrentProcScope)?.Columns.Any(c => c.IsMasked) == true);
                    }
                    else
                    {
                        var viewEntry = owner.Catalog.Find(key, walker.CurrentProcScope);
                        hasMaskedBase = viewEntry?.Columns.Any(c => c.IsMasked) == true;
                    }

                    if (hasMaskedBase && owner._emittedBatch6Nodes.Add(node))
                    {
                        owner.EmitBatch6(ControlFlowRiskFindingKind.DdmBypassedByIndexedViewNoExpand, node, $"WITH (NOEXPAND) on indexed view '{key}' bypasses Dynamic Data Masking on underlying columns", walker);
                    }
                }

                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(CreateXmlSchemaCollectionStatement node)
            {
                InspectXmlSchemaCollection(node, node.Expression);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(AlterXmlSchemaCollectionStatement node)
            {
                InspectXmlSchemaCollection(node, node.Expression);
                base.ExplicitVisit(node);
            }

            private void InspectXmlSchemaCollection(TSqlFragment node, ScalarExpression? expr)
            {
                if (expr is null || LiteralComparisonFolder.TryFoldToString(expr) is not { } xsd)
                {
                    return;
                }

                foreach (Match m in XsdRestrictionRegex().Matches(xsd))
                {
                    var baseType = m.Groups[1].Value;
                    var body = m.Groups[2].Value;
                    var patternMatch = XsdPatternRegex().Match(body);
                    if (patternMatch.Success)
                    {
                        var isExemptDecimal = baseType.Equals("decimal", StringComparison.OrdinalIgnoreCase)
                            && patternMatch.Groups[1].Value == "[+-]?[0-9]+";
                        if (!isExemptDecimal)
                        {
                            owner.EmitBatch6(ControlFlowRiskFindingKind.XmlSchemaFacetWarning, node, $"XSD pattern facet on '{baseType}' emits warning 6966 and may impede round-tripping", walker);
                            return;
                        }
                    }

                    if ((baseType.Equals("float", StringComparison.OrdinalIgnoreCase) || baseType.Equals("double", StringComparison.OrdinalIgnoreCase))
                        && XsdFloatFacetRegex().IsMatch(body))
                    {
                        owner.EmitBatch6(ControlFlowRiskFindingKind.XmlSchemaFacetWarning, node, $"XSD range/enumeration facet on '{baseType}' emits warning 6966 and may impede round-tripping", walker);
                        return;
                    }
                }
            }

            public override void ExplicitVisit(DeclareCursorStatement node)
            {
                var def = node.CursorDefinition;
                if (def?.Select is null)
                {
                    base.ExplicitVisit(node);
                    return;
                }

                var isKeysetOrDynamic = def.Options.Any(o => o.OptionKind is CursorOptionKind.Keyset or CursorOptionKind.Dynamic);
                var isFastForward = def.Options.Any(o => o.OptionKind == CursorOptionKind.FastForward);

                if (isKeysetOrDynamic)
                {
                    var tableCollector = new NodeCollector<NamedTableReference>();
                    def.Select.Accept(tableCollector);
                    if (owner._inTriggerBody && tableCollector.Nodes.Any(t =>
                        t.SchemaObject.BaseIdentifier.Value.Equals("inserted", StringComparison.OrdinalIgnoreCase)
                        || t.SchemaObject.BaseIdentifier.Value.Equals("deleted", StringComparison.OrdinalIgnoreCase)))
                    {
                        owner.EmitBatch6(ControlFlowRiskFindingKind.CursorDowngradedByOptionsOrTrigger, node, "KEYSET/DYNAMIC cursor over trigger inserted/deleted table silently downgrades to SnapShot (Read Only)", walker);
                    }
                    else if (_hasNonConformingIccSetOption && tableCollector.Nodes.Any(t => HasComputedColumnUniqueIndex(t.SchemaObject)))
                    {
                        owner.EmitBatch6(ControlFlowRiskFindingKind.CursorDowngradedByOptionsOrTrigger, node, "KEYSET/DYNAMIC cursor over computed-column index with non-conforming SET options downgrades to SnapShot (Read Only)", walker);
                    }
                }

                if (isFastForward
                    && def.Select.QueryExpression is QuerySpecification { OrderByClause: { OrderByElements.Count: > 0 } orderBy, FromClause.TableReferences: [NamedTableReference singleTable] })
                {
                    var table = owner.Catalog.Find(SchemaObjectNameHelper.Qualify(singleTable.SchemaObject), walker.CurrentProcScope);
                    if (table is not null && table.Indexes.Count > 0 && !OrderByMatchesAnyIndexLead(orderBy, table))
                    {
                        owner.EmitBatch6(ControlFlowRiskFindingKind.FastForwardCursorTempdbWorktable, node, "FAST_FORWARD cursor with unindexed ORDER BY materializes into a tempdb worktable on OPEN", walker);
                    }
                }

                base.ExplicitVisit(node);
            }

            private bool HasComputedColumnUniqueIndex(SchemaObjectName tableName)
            {
                var table = owner.Catalog.Find(SchemaObjectNameHelper.Qualify(tableName), walker.CurrentProcScope);
                if (table is null)
                {
                    return false;
                }

                var computedCols = new HashSet<string>(table.Columns.Where(c => c.IsComputed).Select(c => c.Name), StringComparer.OrdinalIgnoreCase);
                return computedCols.Count > 0 && table.Indexes.Any(i => !i.IsDisabled && i.IsUnique && i.KeyColumns.Any(computedCols.Contains));
            }

            private static bool OrderByMatchesAnyIndexLead(OrderByClause orderBy, CatalogTable table)
            {
                if (orderBy.OrderByElements[0].Expression is not ColumnReferenceExpression colRef)
                {
                    return false;
                }

                var firstCol = colRef.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value;
                return firstCol is not null && table.Indexes.Any(i => !i.IsDisabled && i.KeyColumns.Count > 0 && i.KeyColumns[0].Equals(firstCol, StringComparison.OrdinalIgnoreCase));
            }
        }
    }
}
