using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Optimizer.Ir.Operators;

namespace SilentScan.Core.Optimizer.Algebrizer;

public sealed partial class QueryTreeBuilder
{
    public BoundExpression Build(DeleteStatement statement)
    {
        ArgumentNullException.ThrowIfNull(statement);
        Refuse(statement.WithCtesAndXmlNamespaces, "common table expressions");
        Refuse(statement.OptimizerHints.Count > 0 ? statement.OptimizerHints : null, "query hints");
        var specification = statement.DeleteSpecification;
        RefuseModificationClauses(specification);
        var operation = new BoundExpression(
            new DeleteOperator(arena, Line(statement)),
            Target(specification.Target),
            Source(specification.FromClause),
            Filter(specification.WhereClause));
        return new BoundExpression(new DmlQueryOperator(arena, BoundClassCode.DeleteQuery, Line(statement)), operation);
    }

    public BoundExpression Build(UpdateStatement statement)
    {
        ArgumentNullException.ThrowIfNull(statement);
        Refuse(statement.WithCtesAndXmlNamespaces, "common table expressions");
        Refuse(statement.OptimizerHints.Count > 0 ? statement.OptimizerHints : null, "query hints");
        var specification = statement.UpdateSpecification;
        RefuseModificationClauses(specification);
        BoundExpression?[] assignments = [.. specification.SetClauses.Select(Assignment)];
        var operation = new BoundExpression(
            new UpdateOperator(arena, Line(statement)),
            Target(specification.Target),
            new BoundExpression(new ElementListOperator(arena, Line(statement)), assignments),
            Source(specification.FromClause),
            Filter(specification.WhereClause));
        return new BoundExpression(new DmlQueryOperator(arena, BoundClassCode.UpdateQuery, Line(statement)), operation);
    }

    private BoundExpression Assignment(SetClause clause)
    {
        if (clause is not AssignmentSetClause { Column: { } column, Variable: null } assignment)
        {
            throw new NotSupportedException("a SET item that assigns a variable or calls a mutator");
        }

        if (assignment.AssignmentKind != AssignmentKind.Equals)
        {
            throw new NotSupportedException("a compound assignment");
        }

        if (assignment.NewValue is DefaultLiteral)
        {
            throw new NotSupportedException("SET column = DEFAULT");
        }

        var line = Line(assignment);
        return new BoundExpression(new AssignOperator(arena, BoundOperator.EmptyType, 0, line), Scalar(column), Scalar(assignment.NewValue));
    }

    private static void RefuseModificationClauses(UpdateDeleteSpecificationBase specification)
    {
        Refuse(specification.TopRowFilter, "TOP in a data modification statement");
        Refuse(specification.OutputClause, "OUTPUT");
        Refuse(specification.OutputIntoClause, "OUTPUT INTO");
    }

    private BoundExpression Target(TableReference target) =>
        target is NamedTableReference named ? Get(named, HintTarget.UpdateOrDeleteTarget) : throw new NotSupportedException($"modification target {target.GetType().Name}");

    private BoundExpression? Source(FromClause? from) =>
        from is null
            ? null
            : new BoundExpression(new FromListOperator(arena, Line(from)), [.. from.TableReferences.Select(Table)]);

    private BoundExpression? Filter(WhereClause? where)
    {
        if (where is null)
        {
            return null;
        }

        Refuse(where.Cursor, "WHERE CURRENT OF");
        return Condition(where.SearchCondition);
    }
}
