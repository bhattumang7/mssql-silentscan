using System.Globalization;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Ir;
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
    public int RequiredOrderCount { get; init; }

    public double Selectivity { get; init; }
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
    private const byte ColumnstoreType = 2;
    private const byte ClusteredType = 4;
    private const ulong ParserForceSeek = 0x4000000;
    private const ulong ParserForceScan = 0x40000000;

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
        if (indexes is null || !ForcedIndexIds(get, indexes.Value.Named, out var forced))
        {
            return null;
        }

        var conjuncts = new List<IndexStrategyConjunct>();
        foreach (var predicate in request.Predicates)
        {
            if (Conjunct(predicate, request.ColRefs, columns) is not { } conjunct)
            {
                return null;
            }

            conjuncts.AddRange(Flatten(conjunct));
        }

        var rows = request.TableGroup.BaseRows;
        var table = new IndexStrategyTableFacts
        {
            Columns = columns,
            Pages = (long)Math.Ceiling(EngineAccessHelper.EstimateTablePages(get.Table, rows)),
            HasForceSeekHint = get.TableHints is { ForceSeek: true },
            StatisticsRows = rows,
            CardinalityObjectRows = rows,
            Rows = get.Table.RowCount ?? (long)rows,
            FlagsD2 = get.Table.IsMemoryOptimized ? (byte)2 : (byte)0,
            Indexes = indexes.Value.All,
            BaseIndex = indexes.Value.Base,
        };

        return new IndexStrategyConstructorInput(
            request.Context,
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
                RequiredOrderCount = request.RequiredOrderCount,
            })
        {
            PredicateConjuncts = conjuncts,
            Selectivity = request.Selectivity,
        };
    }

    private static bool IsSupported(CatalogTable table) =>
        table.PartitionSchemeName is null
        && !table.Indexes.Any(static index => !index.IsDisabled
            && (index.IsFiltered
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

        var flags = (hints.ForceSeek ? ParserForceSeek : 0) | (hints.ForceScan ? ParserForceScan : 0);
        return IndexStrategyHintTranslation.Translate(new IndexStrategyHintSource(flags), new IndexStrategyHintStatement()).Hints;
    }

    private static bool ForcedIndexIds(RelGet get, IReadOnlyDictionary<string, int> named, out IReadOnlyList<int>? ids)
    {
        ids = null;
        if (get.TableHints?.ForcedIndexes is not { Count: > 0 } forced)
        {
            return true;
        }

        var found = new List<int>(forced.Count);
        foreach (var name in forced)
        {
            if (named.TryGetValue(name, out var id) || int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out id))
            {
                found.Add(id);
                continue;
            }

            return false;
        }

        ids = found;
        return true;
    }

    private static (IReadOnlyList<IndexStrategyIndexFacts> All, IndexStrategyIndexFacts Base, IReadOnlyDictionary<string, int> Named)? Indexes(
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
            var facts = new IndexStrategyIndexFacts(id)
            {
                TypeBits = (byte)((index.IsColumnstore ? ColumnstoreType : 0) | (index.IsClustered ? ClusteredType : 0)),
                CoveredColumns = covered,
                KeyColumns = keys,
                KeyDescending = index.KeyColumnIsDescending,
                Pages = (long)Math.Ceiling(EngineAccessHelper.EstimateIndexPages(get.Table, index, tablePages)),
            };
            all.Add(facts);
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

        return (all.OrderBy(static facts => facts.IndexId).ToList(), baseIndex, named);
    }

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
            case ScaLogical { Operator: not LogicalBoolOp.Not } logical:
                return Logical(
                    op,
                    logical.Operator == LogicalBoolOp.And ? AndKind : OrKind,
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
                Shell(source as ScaComp ?? new ScaComp(ComparisonOperator.Equal, left, right), ComparisonClass, colRefs, tableColumns),
                kind,
                first,
                second)
            : null;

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
        var present = operands.OfType<IndexStrategyConjunct>().ToList();
        return present.Count == operands.Count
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
        if (like.Pattern is ScaConst
            || Operand(like.Column, colRefs, tableColumns) is not { } column
            || Operand(like.Pattern, colRefs, tableColumns) is not { } pattern)
        {
            return null;
        }

        var intrinsic = Shell(like, IntrinsicOperator, colRefs, tableColumns) with
        {
            IntrinsicId = LikeIntrinsic,
            Values = [column, pattern],
        };
        return like.IsNot
            ? Shell(like, LogicalOperator, colRefs, tableColumns) with { LogicalKind = NotKind, Arity = 1, Operands = [intrinsic] }
            : intrinsic;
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
                return Converted(source, convert.TargetType);
            case ScaIntrinsic or ScaArithmetic or ScaCase or ScaSubquery when !used.Intersect(tableColumns).IsEmpty:
                return new IndexStrategyOperand(OtherOperator) { UsedColumns = used };
            case ScaIntrinsic { ExplicitReturnType: { } returnType }:
                return new IndexStrategyOperand(OtherOperator) { Type = returnType, UsedColumns = used };
            default:
                return null;
        }
    }

    private static IndexStrategyOperand Converted(IndexStrategyOperand source, SqlType target) =>
        source.OperatorId == ConstantOperator
            ? source with { Type = target }
            : new IndexStrategyOperand(ConversionOperator)
            {
                Type = target,
                Source = source,
                UsedColumns = source.UsedColumns,
            };
}
