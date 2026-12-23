using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed record IndexStrategyFactoryRequest(
    EngineGroup TableGroup,
    ColRefTable ColRefs,
    IReadOnlyList<ScalarOp> Predicates,
    IReadOnlyList<ColRefId> RequiredColumns,
    IndexStrategyContext Context)
{
    public required CardinalityModelOptions CeOptions { get; init; }

    public IReadOnlyList<ColRefSortKey> RequiredOrder { get; init; } = [];

    public double Selectivity { get; init; }

    public Func<int, bool>? FeatureSwitches { get; init; }

    public IndexStrategySetOptions SetOptions { get; init; } = new(true, true, true, true, true, false);

    public ColRefSet? OutputColumns { get; init; }
}

public static class IndexStrategyInputFactory
{
    private const byte TableColumnClass = 0x23;
    private const int ComparisonClass = 0x64;
    private const int ColumnReferenceOperator = 0x63;
    private const int ConstantOperator = 0x62;
    private const int ConversionOperator = 0x60;
    private const int LogicalOperator = 0x59;
    private const int IntrinsicOperator = 0x58;
    private const int OtherOperator = 0;
    private const int AndKind = 0;
    private const int NotKind = 1;
    private const int OrKind = 2;
    private const int LikeIntrinsic = 0x1ad;
    private const int LessKind = 1;
    private const int LessOrEqualKind = 3;
    private const int GreaterKind = 4;
    private const int GreaterOrEqualKind = 6;
    private const int ColumnMember = 1;
    private const int ConstantMember = 4;
    private const byte ClusteredType = 4;
    private const ulong ParserForceSeek = 0x4000000;
    private const ulong ParserForceScan = 0x40000000;
    private const int LikeFlagsPosition = 5;
    private const int LikeLowerBoundFlag = 4;
    private const int LikeUpperBoundFlag = 8;
    private const int LikeInclusiveLowerFlag = 0x10;
    private const int RangeTraceFlag = 4119;
    private const int NullRejectionSwitch = 271;
    private const int NullRejectionLevel = 170;

    public static IndexStrategyContext Context(CardinalityModelOptions ceOptions, DatabaseCatalog? catalog)
    {
        ArgumentNullException.ThrowIfNull(ceOptions);

        return new IndexStrategyContext
        {
            CompatibilityLevel = ceOptions.EffectiveCompatibilityLevel,
            TraceFlag = flag => catalog?.EnabledGlobalTraceFlags?.Contains(flag) == true,
        };
    }

    public static IndexStrategyConstructorInput? TryCreate(IndexStrategyFactoryRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var get = request.TableGroup.Expressions.Select(static expression => expression.Op).OfType<RelGet>().FirstOrDefault();
        if (get is null || !IsSupported(get.Table) || get.TableHints is { TableSample: true })
        {
            return null;
        }

        var columns = ColRefSet.From(get.OutputCols);
        var indexes = Indexes(get, columns, request.TableGroup.BaseRows);
        if (indexes is null
            || !ForcedIndexIds(get, indexes.Value, out var forced)
            || !ComputedColumns(get, out var computed))
        {
            return null;
        }

        var virtualColumns = ColRefSet.From(computed.Virtual);
        var conjuncts = new List<IndexStrategyConjunct>();
        foreach (var predicate in request.Predicates)
        {
            if (predicate.UsedColRefs().Overlaps(virtualColumns)
                || Conjunct(predicate, request.ColRefs, columns) is not { } conjunct)
            {
                return null;
            }

            conjuncts.AddRange(Flatten(conjunct));
        }

        if (conjuncts.Any(conjunct => SeeksDisjointIntervals(conjunct, columns)))
        {
            return null;
        }

        var context = request.Context;
        if (request.FeatureSwitches is { } switches)
        {
            context = context with { OptionBit = switches, FeatureSwitch = switches };
        }
        else if (context.CompatibilityLevel >= NullRejectionLevel
            && !context.OptionBit(NullRejectionSwitch)
            && conjuncts.Any(test => IndexStrategyConjunctAnalysis.IsNotNullTest(test) && NullRejectedElsewhere(test, conjuncts)))
        {
            return null;
        }

        var sources = new IndexStrategyCalleeSources(request.TableGroup, request.ColRefs, request.CeOptions, get.ColumnBindings)
        {
            IndexesByPosition = indexes.Value.ByPosition,
            Conjuncts = conjuncts,
            RequiredOrder = request.RequiredOrder,
            SelectRows = request.Selectivity,
            CompatibilityLevel = context.CompatibilityLevel,
            SetOptions = request.SetOptions,
            OutputColumns = request.OutputColumns,
        };
        if (context.TraceFlag(RangeTraceFlag))
        {
            for (var i = 0; i < conjuncts.Count; i++)
            {
                conjuncts[i] = conjuncts[i] with { EstimatedRows = IndexStrategyIndexBuildCallees.DerivedRows(sources, [i]) };
            }
        }

        var rows = request.TableGroup.BaseRows;
        var table = new IndexStrategyTableFacts
        {
            Columns = columns,
            Pages = (long)Math.Ceiling(EngineAccessHelper.EstimateTablePages(get.Table, rows)),
            HasForceSeekHint = get.TableHints is { ForceSeek: true },
            HasSeekColumnsHint = get.TableHints is { SeekColumnCount: > 0 },
            IndexedColumns = ColRefSet.From(indexes.Value.All.SelectMany(static index => index.KeyColumns)),
            ComputedColumnMap = computed.Map,
            ComputedInputs = computed.Inputs,
            StatisticsRows = rows,
            CardinalityObjectRows = rows,
            Rows = get.Table.RowCount ?? (long)rows,
            FlagsD2 = get.Table.IsMemoryOptimized ? (byte)2 : (byte)0,
            Indexes = indexes.Value.All,
            BaseIndex = indexes.Value.Base,
        };

        return new IndexStrategyConstructorInput(
            context,
            new IndexStrategyGetExpression
            {
                Hints = Hints(get.TableHints),
                ForcedIndexIds = forced,
                OutputColumns = columns,
            },
            table,
            new IndexStrategyRequirements
            {
                RequiredColumns = request.RequiredColumns.Select(id => Column(id, request.ColRefs, columns)).ToList(),
                RequiredOrderCount = request.RequiredOrder.Count,
            })
        {
            Callees = IndexStrategyIndexBuildCallees.From(sources),
            Sources = sources,
            PredicateConjuncts = conjuncts,
            Selectivity = request.Selectivity,
        };
    }

    private static bool SeeksDisjointIntervals(IndexStrategyConjunct conjunct, ColRefSet tableColumns)
    {
        var inequality = conjunct.OperatorId == ComparisonClass && conjunct.ComparisonType == OperatorTypeCallbacks.NotEqualKind;
        return inequality && conjunct.UsedColumns.Count(column => tableColumns.Contains(column.Column)) > 1;
    }

    private static bool NullRejectedElsewhere(IndexStrategyConjunct test, IReadOnlyList<IndexStrategyConjunct> conjuncts) =>
        conjuncts.Any(other => !IndexStrategyConjunctAnalysis.IsNotNullTest(other)
            && other.NullRejectingColumns.Any(rejected => test.UsedColumns.Any(used => used.Column == rejected.Column)));

    private static bool ComputedColumns(
        RelGet get,
        out (List<IndexStrategyComputedMapEntry> Map, List<IndexStrategyComputedInput> Inputs, List<ColRefId> Virtual) computed)
    {
        List<IndexStrategyComputedMapEntry> map = [];
        List<IndexStrategyComputedInput> inputs = [];
        List<ColRefId> virtualColumns = [];
        computed = (map, inputs, virtualColumns);
        var bindings = get.ColumnBindings.ToDictionary(
            static binding => binding.ColumnName,
            static binding => binding.ColRef,
            StringComparer.OrdinalIgnoreCase);
        foreach (var column in get.Table.Columns.Where(static column => column.IsComputed))
        {
            if (!bindings.TryGetValue(column.Name, out var id))
            {
                continue;
            }

            if (DefinitionColumns(column.ComputedDefinitionText) is not { } names || !names.All(bindings.ContainsKey))
            {
                return false;
            }

            var used = ColRefSet.From(names.Select(name => bindings[name]));
            map.Add(new IndexStrategyComputedMapEntry(used, id));
            inputs.Add(new IndexStrategyComputedInput(id, used));
            if (!column.IsPersisted)
            {
                virtualColumns.Add(id);
            }
        }

        return true;
    }

    private static List<string>? DefinitionColumns(string? definition)
    {
        if (definition is null
            || SqlScriptParser.ParseText("computed column", $"SELECT {definition};") is not { Errors.Count: 0, Fragment: { } fragment })
        {
            return null;
        }

        var collector = new ColumnNameCollector();
        fragment.Accept(collector);
        return collector.Names;
    }

    private static bool IsSupported(CatalogTable table) =>
        table.PartitionSchemeName is null
        && !table.Indexes.Any(static index => !index.IsDisabled
            && (index.IsColumnstore
                || index.IsXmlIndex
                || index.IsSpatialIndex
                || index.IsJsonIndex
                || index.IsVectorIndex
                || index.IsHash
                || index.PartitionSchemeName is not null));

    private static IndexStrategyTableHints? Hints(LogGetTableHints? hints)
    {
        if (hints is null)
        {
            return null;
        }

        var flags = hints.LockWords
            | (hints.ForceSeek ? ParserForceSeek : 0)
            | (hints.ForceScan ? ParserForceScan : 0);
        var source = new IndexStrategyHintSource(flags) { SeekColumnCount = (uint)hints.SeekColumnCount };
        return IndexStrategyHintTranslation.Translate(source, new IndexStrategyHintStatement()).Hints;
    }

    private static bool ForcedIndexIds(
        RelGet get,
        (IReadOnlyList<IndexStrategyIndexFacts> All, IndexStrategyIndexFacts Base, IReadOnlyDictionary<string, int> Named, IReadOnlyDictionary<int, CatalogIndex> ByPosition) table,
        out IReadOnlyList<int>? ids)
    {
        ids = null;
        var (indexes, _, named, byPosition) = table;
        if (get.TableHints?.Resolved is { } resolved)
        {
            var positions = resolved.Indexes
                .SelectMany(index => byPosition.Where(entry => entry.Value == index).Select(entry => indexes[entry.Key].IndexId))
                .ToList();
            if (positions.Count != resolved.Indexes.Count)
            {
                return false;
            }

            ids = resolved.Heap ? [0, .. positions] : positions;
            return true;
        }

        var forced = (get.TableHints?.ForcedIndexes ?? [])
            .Concat(get.TableHints?.SeekIndex is { } seekIndex ? [seekIndex] : Array.Empty<string>())
            .ToList();
        if (forced.Count == 0)
        {
            return true;
        }

        var found = new List<int>(forced.Count);
        foreach (var name in forced)
        {
            if ((named.TryGetValue(name, out var id) || int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out id))
                && indexes.Any(index => index.IndexId == id))
            {
                found.Add(id);
                continue;
            }

            return false;
        }

        ids = found;
        return true;
    }

    private static (
        IReadOnlyList<IndexStrategyIndexFacts> All,
        IndexStrategyIndexFacts Base,
        IReadOnlyDictionary<string, int> Named,
        IReadOnlyDictionary<int, CatalogIndex> ByPosition)? Indexes(
        RelGet get,
        ColRefSet columns,
        double rows)
    {
        var bindings = new Dictionary<string, ColRefId>(StringComparer.OrdinalIgnoreCase);
        foreach (var binding in get.ColumnBindings)
        {
            bindings[binding.ColumnName] = binding.ColRef;
        }

        var tablePages = EngineAccessHelper.EstimateTablePages(get.Table, rows);
        var named = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var all = new List<IndexStrategyIndexFacts>();
        var catalogIndexes = new Dictionary<int, CatalogIndex>();
        IndexStrategyIndexFacts? baseIndex = null;
        var nextId = 2;
        foreach (var index in get.Table.Indexes.Where(static index => !index.IsDisabled))
        {
            var id = index.IndexId ?? (index.IsClustered ? 1 : nextId++);
            var keys = new List<ColRefId>(index.KeyColumns.Count);
            foreach (var name in index.KeyColumns)
            {
                if (!bindings.TryGetValue(name, out var key))
                {
                    return null;
                }

                keys.Add(key);
            }

            var covered = index.IsClustered
                ? columns
                : ColRefSet.From(EngineAccessHelper.GetAvailableColumns(get.Table, index)
                    .Where(bindings.ContainsKey)
                    .Select(name => bindings[name]));
            var filteredRows = index.IsFiltered ? FilteredRows(get.Table, index) : null;
            if (index.IsFiltered
                && filteredRows is null
                && (get.TableHints?.Resolved is not { Indexes.Count: > 0 } forcedOnly || forcedOnly.Indexes.Contains(index)))
            {
                return null;
            }

            var facts = new IndexStrategyIndexFacts(id)
            {
                HasFilter = index.IsFiltered,
                FilteredRows = filteredRows ?? 0,
                TypeBits = index.IsClustered ? ClusteredType : (byte)0,
                StorageAnswersVirtual18 = !get.Table.IsMemoryOptimized,
                CoveredColumns = covered,
                KeyColumns = keys,
                KeyDescending = index.KeyColumnIsDescending,
                Pages = (long)Math.Ceiling(EngineAccessHelper.EstimateIndexPages(get.Table, index, tablePages)),
            };
            all.Add(facts);
            catalogIndexes[id] = index;
            if (index.IsClustered)
            {
                baseIndex = facts;
            }

            if (index.Name is not null)
            {
                named[index.Name] = id;
            }
        }

        if (baseIndex is null)
        {
            baseIndex = new IndexStrategyIndexFacts(0)
            {
                CoveredColumns = columns,
                Pages = (long)Math.Ceiling(tablePages),
            };
            all.Add(baseIndex);
        }

        var ordered = all.OrderBy(static facts => facts.IndexId).ToList();
        var byPosition = new Dictionary<int, CatalogIndex>();
        for (var i = 0; i < ordered.Count; i++)
        {
            if (catalogIndexes.TryGetValue(ordered[i].IndexId, out var catalogIndex))
            {
                byPosition[i] = catalogIndex;
            }
        }

        return (ordered, baseIndex, named, byPosition);
    }

    private static long? FilteredRows(CatalogTable table, CatalogIndex index) =>
        table.EffectiveStatistics
            .FirstOrDefault(statistic => string.Equals(statistic.Name, index.Name, StringComparison.OrdinalIgnoreCase))
            ?.Properties?.Rows;

    private static IndexStrategyColumnRef Column(ColRefId id, ColRefTable colRefs, ColRefSet tableColumns)
    {
        var type = colRefs.Get(id).Type;
        var owned = tableColumns.Contains(id);
        return new IndexStrategyColumnRef(id, TableColumnClass)
        {
            OwnedByTable = owned,
            IsBaseTableColumn = owned,
            IsComparableType = type is not null && ConversionModel.IsSelfComparableCategory(type.Category),
        };
    }

    private static IEnumerable<IndexStrategyConjunct> Flatten(IndexStrategyConjunct conjunct) =>
        conjunct.OperatorId == LogicalOperator && conjunct.LogicalKind == AndKind
            ? conjunct.Operands.SelectMany(Flatten)
            : [conjunct];

    private static IndexStrategyConjunct? Conjunct(ScalarOp op, ColRefTable colRefs, ColRefSet tableColumns)
    {
        switch (op)
        {
            case ScaComp comparison:
                return ComparisonKind(comparison) is { } kind
                    ? Comparison(op, kind, comparison.Left, comparison.Right, colRefs, tableColumns)
                    : null;
            case ScaIsNull isNull:
                return NullTest(isNull, colRefs, tableColumns);
            case ScaBetween between:
                return between.IsNot
                    ? Logical(
                        op,
                        OrKind,
                        [
                            Comparison(op, LessKind, between.Column, between.Low, colRefs, tableColumns),
                            Comparison(op, GreaterKind, between.Column, between.High, colRefs, tableColumns),
                        ],
                        colRefs,
                        tableColumns)
                    : Logical(
                        op,
                        AndKind,
                        [
                            Comparison(op, GreaterOrEqualKind, between.Column, between.Low, colRefs, tableColumns),
                            Comparison(op, LessOrEqualKind, between.Column, between.High, colRefs, tableColumns),
                        ],
                        colRefs,
                        tableColumns);
            case ScaInList list:
                return InList(list, colRefs, tableColumns);
            case ScaLogical logical:
                return Logical(
                    op,
                    logical.Operator switch
                    {
                        LogicalBoolOp.And => AndKind,
                        LogicalBoolOp.Or => OrKind,
                        _ => NotKind,
                    },
                    logical.Children.Select(child => Conjunct(child, colRefs, tableColumns)).ToList(),
                    colRefs,
                    tableColumns);
            case ScaLike like:
                return Like(like, colRefs, tableColumns);
            case ScaIntrinsic intrinsic when !string.Equals(intrinsic.FunctionName, "REGEXP_LIKE", StringComparison.OrdinalIgnoreCase):
                return Shell(op, OtherOperator, colRefs, tableColumns);
            case ScaSubquery:
                return Shell(op, OtherOperator, colRefs, tableColumns);
            default:
                return null;
        }
    }

    private static int? ComparisonKind(ScaComp comparison)
    {
        if (comparison.IsNullSafe)
        {
            return comparison.Operator switch
            {
                ComparisonOperator.Equal => OperatorTypeCallbacks.IsKind,
                ComparisonOperator.NotEqual => OperatorTypeCallbacks.IsNotKind,
                _ => null,
            };
        }

        return comparison.Operator switch
        {
            ComparisonOperator.Equal => OperatorTypeCallbacks.EqualKind,
            ComparisonOperator.NotEqual => OperatorTypeCallbacks.NotEqualKind,
            ComparisonOperator.LessThan => LessKind,
            ComparisonOperator.LessThanOrEqual => LessOrEqualKind,
            ComparisonOperator.GreaterThan => GreaterKind,
            ComparisonOperator.GreaterThanOrEqual => GreaterOrEqualKind,
            _ => null,
        };
    }

    private static IndexStrategyConjunct Shell(ScalarOp op, int operatorId, ColRefTable colRefs, ColRefSet tableColumns)
    {
        var used = op.UsedColRefs().ToList().Select(id => Column(id, colRefs, tableColumns)).ToList();
        return new IndexStrategyConjunct
        {
            Source = op,
            OperatorId = operatorId,
            UsedColumns = used,
            NullRejectingColumns = used.Where(column => op.IsNullRejecting(column.Column)).ToList(),
        };
    }

    private static IndexStrategyConjunct? Comparison(
        ScalarOp source,
        int kind,
        ScalarOp left,
        ScalarOp right,
        ColRefTable colRefs,
        ColRefSet tableColumns) =>
        Operand(left, colRefs, tableColumns) is { } first && Operand(right, colRefs, tableColumns) is { } second
            ? Comparison(
                Shell(source as ScaComp ?? Compare(kind, left, right), ComparisonClass, colRefs, tableColumns),
                kind,
                first,
                second)
            : null;

    private static ScaComp Compare(int kind, ScalarOp left, ScalarOp right) =>
        new(
            kind switch
            {
                LessKind => ComparisonOperator.LessThan,
                LessOrEqualKind => ComparisonOperator.LessThanOrEqual,
                GreaterKind => ComparisonOperator.GreaterThan,
                GreaterOrEqualKind => ComparisonOperator.GreaterThanOrEqual,
                OperatorTypeCallbacks.NotEqualKind => ComparisonOperator.NotEqual,
                _ => ComparisonOperator.Equal,
            },
            left,
            right);

    private static IndexStrategyConjunct Comparison(
        IndexStrategyConjunct shell,
        int kind,
        IndexStrategyOperand first,
        IndexStrategyOperand second) =>
        shell with
        {
            ComparisonType = kind,
            Values = [first, second],
            FirstOperandIsNullConstant = first.IsNullConstant,
            SecondOperandIsNullConstant = second.IsNullConstant,
        };

    private static IndexStrategyConjunct? NullTest(ScaIsNull test, ColRefTable colRefs, ColRefSet tableColumns)
    {
        if (Operand(test.Child, colRefs, tableColumns) is not { } tested)
        {
            return null;
        }

        var constant = new IndexStrategyOperand(ConstantOperator)
        {
            Type = tested.Type,
            IsNullConstant = true,
            MemberKind = ConstantMember,
        };
        var kind = test.IsNotNull ? OperatorTypeCallbacks.IsNotKind : OperatorTypeCallbacks.IsKind;
        return Comparison(Shell(test, ComparisonClass, colRefs, tableColumns), kind, tested, constant);
    }

    private static IndexStrategyConjunct? Logical(
        ScalarOp source,
        int logicalKind,
        List<IndexStrategyConjunct?> operands,
        ColRefTable colRefs,
        ColRefSet tableColumns)
    {
        var bound = operands.OfType<IndexStrategyConjunct>().ToList();
        var present = bound
            .SelectMany(operand => logicalKind != NotKind && operand.OperatorId == LogicalOperator && operand.LogicalKind == logicalKind
                ? operand.Operands
                : [operand])
            .ToList();
        return bound.Count == operands.Count
            ? Shell(source, LogicalOperator, colRefs, tableColumns) with
            {
                LogicalKind = logicalKind,
                Arity = (uint)present.Count,
                Operands = present,
            }
            : null;
    }

    private static IndexStrategyConjunct? InList(ScaInList list, ColRefTable colRefs, ColRefSet tableColumns)
    {
        var kind = list.IsNot ? OperatorTypeCallbacks.NotEqualKind : OperatorTypeCallbacks.EqualKind;
        var operands = list.Values.Select(value => Comparison(list, kind, list.Column, value, colRefs, tableColumns)).ToList();
        return operands.Count == 1
            ? operands[0]
            : Logical(list, list.IsNot ? AndKind : OrKind, operands, colRefs, tableColumns);
    }

    private static IndexStrategyConjunct? Like(ScaLike like, ColRefTable colRefs, ColRefSet tableColumns)
    {
        if (Operand(like.Column, colRefs, tableColumns) is not { } column
            || Operand(like.Pattern, colRefs, tableColumns) is not { } pattern)
        {
            return null;
        }

        List<IndexStrategyOperand> values = [column, pattern];
        if (like.Pattern is ScaConst constant)
        {
            if (constant.Value is not string text || !TryEscape(like.Escape, out var escape))
            {
                return null;
            }

            var outcome = LikePrefixExtraction.Extract(
                text,
                complete: true,
                escape,
                LikePrefixExtraction.RegularityOf(column.Type));
            if (outcome == LikeRangeOutcome.Undecided)
            {
                return null;
            }

            if (outcome == LikeRangeOutcome.Range)
            {
                var bound = pattern with { IsNullConstant = false };
                while (values.Count < LikeFlagsPosition)
                {
                    values.Add(bound);
                }

                values.Add(bound with { ConstantNumber = LikeLowerBoundFlag | LikeUpperBoundFlag | LikeInclusiveLowerFlag });
            }
        }

        var intrinsic = Shell(like, IntrinsicOperator, colRefs, tableColumns) with
        {
            IntrinsicId = LikeIntrinsic,
            Values = values,
        };
        return like.IsNot
            ? Shell(like, LogicalOperator, colRefs, tableColumns) with { LogicalKind = NotKind, Arity = 1, Operands = [intrinsic] }
            : intrinsic;
    }

    private static bool TryEscape(ScalarOp? escape, out char? marker)
    {
        marker = null;
        if (escape is null)
        {
            return true;
        }

        if (escape is ScaConst { Value: string { Length: > 0 } text })
        {
            marker = text[0];
            return true;
        }

        return false;
    }

    private static IndexStrategyOperand? Operand(ScalarOp op, ColRefTable colRefs, ColRefSet tableColumns)
    {
        var used = op.UsedColRefs();
        switch (op)
        {
            case ScaColRef reference when colRefs.Get(reference.ColRef).Type is { } columnType:
                return new IndexStrategyOperand(ColumnReferenceOperator)
                {
                    Column = Column(reference.ColRef, colRefs, tableColumns),
                    Type = columnType,
                    UsedColumns = used,
                    MemberKind = tableColumns.Contains(reference.ColRef) ? ColumnMember : 0,
                };
            case ScaParam { Type: { } parameterType }:
                return new IndexStrategyOperand(ColumnReferenceOperator)
                {
                    Type = parameterType,
                    IsParameterOrVariable = true,
                    MemberKind = ConstantMember,
                };
            case ScaConst constant when constant.Type is not null:
                return new IndexStrategyOperand(ConstantOperator)
                {
                    Type = constant.Type,
                    IsNullConstant = constant.IsNull,
                    MemberKind = ConstantMember,
                };
            case ScaConvert convert when Operand(convert.Child, colRefs, tableColumns) is { } source:
                return Converted(source, convert);
            case ScaIntrinsic or ScaArithmetic or ScaCase or ScaSubquery when !used.Intersect(tableColumns).IsEmpty:
                return new IndexStrategyOperand(OtherOperator) { UsedColumns = used };
            case ScaIntrinsic { ExplicitReturnType: { } returnType }:
                return new IndexStrategyOperand(OtherOperator) { Type = returnType, UsedColumns = used };
            default:
                return null;
        }
    }

    private static IndexStrategyOperand Converted(IndexStrategyOperand source, ScaConvert convert) =>
        source.OperatorId == ConstantOperator
            ? source with { Type = convert.TargetType }
            : new IndexStrategyOperand(ConversionOperator)
            {
                Type = convert.TargetType,
                Implicit = convert.IsImplicit,
                Source = source,
                UsedColumns = source.UsedColumns,
            };

    private sealed class ColumnNameCollector : TSqlFragmentVisitor
    {
        public List<string> Names { get; } = [];

        public override void Visit(ColumnReferenceExpression node)
        {
            if (node?.MultiPartIdentifier is { Count: > 0 } name)
            {
                Names.Add(name.Identifiers[^1].Value);
            }
        }
    }
}
