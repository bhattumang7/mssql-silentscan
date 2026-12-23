using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Optimizer.Ir;

public sealed class DefaultConstraintCheck(DdlStatementBinder binder, StringComparer names, TableDefineState state)
{
    private const int SequentialIdOutsideItsColumn = 302;

    private const int InvalidColumn = 1752;

    private const int IdentityColumn = 1754;

    private const int TimestampColumn = 1755;

    private const int ColumnAlreadyHasDefault = 1781;

    private const uint VectorMarker = 0xff;

    private const string SequentialId = "NEWSEQUENTIALID";

    public void Check(PendingConstraint constraint)
    {
        ArgumentNullException.ThrowIfNull(constraint);
        var target = constraint.TargetColumn ?? throw DdlStatementBinder.NotPorted("DefaultTargetColumn");
        var column = state.FindColumn(target, names);
        if (column is null || column.Computed)
        {
            throw binder.Raise(InvalidColumn, 0, target, state.TableName);
        }

        if (column.Type.Xvt == TdsTypeCode.Timestamp)
        {
            throw binder.Raise(TimestampColumn, 0);
        }

        if (column.Identity)
        {
            throw binder.Raise(IdentityColumn, 0);
        }

        if (column.HasDefault)
        {
            throw binder.Raise(ColumnAlreadyHasDefault, 1);
        }

        if (column.Type.Xvt == TdsTypeCode.VarBinary && column.Type.Dword4 == VectorMarker)
        {
            throw binder.Raise(InvalidColumn, 1, target, state.TableName);
        }

        var expression = constraint.DefaultExpression ?? throw DdlStatementBinder.NotPorted("DefaultExpression");
        CheckAssignment(expression, column);
        CheckSequentialId(expression, column);
        column.HasDefault = true;
    }

    private void CheckAssignment(ScalarExpression expression, DefinedColumn column)
    {
        if (Unwrap(expression) is NullLiteral)
        {
            return;
        }

        binder.CheckImplicitConversion(TypeOf(expression), column.Type);
    }

    private TypeInfo TypeOf(ScalarExpression expression)
    {
        var parts = new UnboundParts();
        expression.Accept(parts);
        if (parts.References.Exists(reference => !parts.DateParts.Contains(reference)) || parts.HasUnboundObject)
        {
            throw DdlStatementBinder.NotPorted("DefaultExpressionObject");
        }

        return binder.BindScalar(expression, state, "DefaultExpressionParse", defaultConstraint: true).Type;
    }

    private static ScalarExpression Unwrap(ScalarExpression expression)
    {
        while (expression is ParenthesisExpression parenthesis)
        {
            expression = parenthesis.Expression;
        }

        return expression;
    }

    private void CheckSequentialId(ScalarExpression expression, DefinedColumn column)
    {
        var calls = new SequentialIdCalls();
        expression.Accept(calls);
        if (calls.Found.Count == 0)
        {
            return;
        }

        if (column.Type.Xvt != TdsTypeCode.UniqueIdentifier || !calls.Found.Contains(Unwrap(expression)))
        {
            throw binder.Raise(SequentialIdOutsideItsColumn, 1);
        }
    }

    private sealed class UnboundParts : TSqlFragmentVisitor
    {
        private static readonly HashSet<string> DatePartFunctions = new(StringComparer.OrdinalIgnoreCase)
        {
            "DATEADD", "DATEDIFF", "DATEDIFF_BIG", "DATENAME", "DATEPART", "DATETRUNC", "DATE_BUCKET",
        };

        public List<ColumnReferenceExpression> References { get; } = [];

        public HashSet<ScalarExpression> DateParts { get; } = [];

        public bool HasUnboundObject { get; private set; }

        public override void Visit(ColumnReferenceExpression node) => References.Add(node);

        public override void Visit(FunctionCall node)
        {
            HasUnboundObject |= node.CallTarget is not null;
            if (DatePartFunctions.Contains(node.FunctionName.Value) && node.Parameters.Count > 0)
            {
                DateParts.Add(node.Parameters[0]);
            }
        }

        public override void Visit(NextValueForExpression node) => HasUnboundObject = true;

        public override void Visit(QuerySpecification node) => HasUnboundObject = true;
    }

    private sealed class SequentialIdCalls : TSqlFragmentVisitor
    {
        public List<ScalarExpression> Found { get; } = [];

        public override void Visit(FunctionCall node)
        {
            if (node.CallTarget is null && string.Equals(node.FunctionName.Value, SequentialId, StringComparison.OrdinalIgnoreCase))
            {
                Found.Add(node);
            }
        }
    }
}
