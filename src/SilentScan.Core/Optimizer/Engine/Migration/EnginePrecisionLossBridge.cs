using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Migration;

public sealed record PrecisionLossReportItem(
    int Line,
    int Column,
    string TargetName,
    SqlType TargetType,
    ValueLossVerdict Verdict,
    string Detail);

public static class EnginePrecisionLossBridge
{
    public static IReadOnlyList<PrecisionLossReportItem> ScanDmlAndAssignments(
        TSqlScript script,
        DatabaseCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(catalog);

        var visitor = new AssignmentVisitor(catalog);
        script.Accept(visitor);
        return visitor.Items;
    }

    private sealed class AssignmentVisitor : TSqlFragmentVisitor
    {
        private readonly DatabaseCatalog _catalog;

        public AssignmentVisitor(DatabaseCatalog catalog)
        {
            _catalog = catalog;
        }

        public List<PrecisionLossReportItem> Items { get; } = [];

        public override void Visit(UpdateStatement node)
        {
            var spec = node.UpdateSpecification;
            if (spec?.Target is NamedTableReference named && spec.SetClauses is { Count: > 0 })
            {
                var tableName = SchemaObjectNameHelper.Qualify(named.SchemaObject);
                var table = _catalog.Find(tableName) ?? _catalog.Find(named.SchemaObject.BaseIdentifier.Value);
                if (table is not null)
                {
                    var colRefs = new ColRefTable();
                    var bindings = new List<ColumnBinding>(table.Columns.Count);
                    var colMap = new Dictionary<string, ColRefId>(StringComparer.OrdinalIgnoreCase);
                    foreach (var c in table.Columns)
                    {
                        var cid = colRefs.AllocateBaseColumn(table, c, table.Name);
                        bindings.Add(new ColumnBinding(c.Name, cid));
                        colMap[c.Name] = cid;
                    }

                    var constraints = ConstraintProperty.ExtractFromTableConstraints(_catalog, table, bindings, colRefs);
                    foreach (var setClause in spec.SetClauses.OfType<AssignmentSetClause>())
                    {
                        var colName = setClause.Column?.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value;
                        if (colName is null)
                        {
                            continue;
                        }

                        var targetCol = table.FindColumn(colName);
                        if (targetCol?.Type is null)
                        {
                            continue;
                        }

                        var boundVal = BindSimpleExpression(setClause.NewValue, colMap, colRefs);
                        var dom = ValueDomainAnalyzer.Analyze(boundVal, colRefs, constraints);
                        var verdict = ValueDomainAnalyzer.EvaluateAssignment(dom, targetCol.Type);
                        if (verdict != ValueLossVerdict.Safe)
                        {
                            Items.Add(new PrecisionLossReportItem(
                                setClause.StartLine,
                                setClause.StartColumn,
                                $"{table.QualifiedName}.{targetCol.Name}",
                                targetCol.Type,
                                verdict,
                                $"Assignment to {table.QualifiedName}.{targetCol.Name} ({targetCol.Type.Category}) risks {verdict}."));
                        }
                    }
                }
            }

            base.Visit(node);
        }

        private static ScalarOp BindSimpleExpression(
            ScalarExpression? expr,
            Dictionary<string, ColRefId> colMap,
            ColRefTable colRefs)
        {
            switch (expr)
            {
                case ColumnReferenceExpression colRef:
                {
                    var name = colRef.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value;
                    if (name is not null && colMap.TryGetValue(name, out var cid))
                    {
                        return new ScaColRef(cid);
                    }

                    return new ScaUnsupported("UnresolvedColumn", ColRefSet.Empty);
                }

                case IntegerLiteral i when long.TryParse(i.Value, out var v):
                    return new ScaConst(v, new SqlType(SqlTypeCategory.Int), false);

                case StringLiteral s:
                    return new ScaConst(s.Value, new SqlType(s.IsNational ? SqlTypeCategory.NVarChar : SqlTypeCategory.VarChar, Length: Math.Max(1, s.Value.Length)), false);

                case FunctionCall fn:
                    return new ScaIntrinsic(
                        fn.FunctionName.Value,
                        EquatableList.From(fn.Parameters.Select(p => BindSimpleExpression(p, colMap, colRefs))));

                case CastCall cast:
                    return new ScaConvert(BindSimpleExpression(cast.Parameter, colMap, colRefs), new SqlType(SqlTypeCategory.VarChar), false);

                default:
                    return new ScaUnsupported(expr?.GetType().Name ?? "Null", ColRefSet.Empty);
            }
        }
    }
}
