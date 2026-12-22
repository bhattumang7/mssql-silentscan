namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class ScalarDerivation
{
    public const int NoRecordedBuiltin = 0x29c;

    private const int DatePartId = 0xe1;

    private const int RandId = 0x104;

    private const int WeekDayPart = 3;

    private const int WeekPart = 10;

    private const byte OmittedArgumentTag = 0xff;

    public QueryOperatorState Query { get; }

    public void CheckConstantDeterminism(BoundOperator constant)
    {
        ArgumentNullException.ThrowIfNull(constant);
        if (constant.Type.Xvt is TdsTypeCode.Real or TdsTypeCode.SqlFloat)
        {
            Query.SetImprecise(constant.ClassNo);
        }
    }

    public void CheckIntrinsicDeterminism(BoundExpression node, BoundIntrinsic intrinsic)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(intrinsic);
        var id = intrinsic.Entry.Id;
        if (BuiltinProperties.IsImprecise(id))
        {
            Query.SetImprecise(intrinsic.ClassNo);
            RecordBuiltin(id);
        }

        var nonDeterministic = id switch
        {
            DatePartId => node.Children[0]!.Operator is BoundConstant { Value.Value: WeekDayPart or WeekPart },
            RandId => node.Children.All(child => IsOmittedArgument(child!.Operator)),
            _ => BuiltinProperties.IsNondeterministic(id),
        };
        intrinsic.Deterministic = !nonDeterministic;
        if (nonDeterministic)
        {
            Query.SetNonDeterministic(intrinsic.ClassNo);
            RecordBuiltin(id);
        }
    }

    private void RecordBuiltin(int id)
    {
        if (Query.RecordedBuiltin == NoRecordedBuiltin)
        {
            Query.RecordedBuiltin = id;
        }
    }

    private static bool IsOmittedArgument(BoundOperator argument) =>
        argument is BoundConstant { Type.Xvt: UntypedCode, Value: { IsNull: false, Tag: OmittedArgumentTag } };
}
