namespace SilentScan.Core.Optimizer.Ir;

public static class OutputChecks
{
    public const int CollationConflictInOutput = 451;

    private const int ErrorSeverity = 16;

    private const byte ConflictCoercibility = 3;

    private const byte UntypedCode = 0x1f;

    private const byte XmlNodeCode = 0xf2;

    public static void VerifyOutput(ColumnNameSpace space, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(errors);
        var ordinal = 0;
        foreach (var (value, expression) in Columns(space))
        {
            ordinal++;
            if (TypeComparabilityCheck.IsCharacter(expression.Operator.Type) && expression.Operator.Coercibility == ConflictCoercibility)
            {
                errors.Report(new EngineError(CollationConflictInOutput, ErrorSeverity, 1, value.Name, ordinal)
                {
                    Line = expression.Operator.LineNumber,
                });
            }
        }
    }

    public static IReadOnlyList<BoundOutputColumn> SnapshotMetadata(ColumnNameSpace space)
    {
        ArgumentNullException.ThrowIfNull(space);
        var output = new List<BoundOutputColumn>();
        foreach (var (value, expression) in Columns(space))
        {
            var type = expression.Operator.Type;
            if (type.Xvt == UntypedCode)
            {
                throw new NotSupportedException("FCheckForXvtNull and CastNullToAti");
            }

            if (type.Xvt == XmlNodeCode)
            {
                throw new NotSupportedException("ThrowInvalidXMLNodeUsage");
            }

            output.Add(new BoundOutputColumn(value.Name, type));
        }

        return output;
    }

    private static IEnumerable<(ComputedValueReference Value, BoundExpression Expression)> Columns(ColumnNameSpace space)
    {
        var count = space.ColumnCount();
        space.StartColumns();
        for (var index = 0; index < count; index++)
        {
            var value = space.NextColumn() as ComputedValueReference
                ?? throw new NotSupportedException("output column that is not a select list element");
            yield return (value, value.Element?.Children[0] ?? throw new InvalidOperationException("An output column has no element."));
        }
    }
}
