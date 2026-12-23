namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class ScalarDerivation
{
    private const int LegacyDatePartLevel = 100;

    private const int IsNullId = 0x24;

    private const int LikeId = 0x1ad;

    private const int DateAddNarrowTraceFlag = 0x3f59;

    private const byte UntypedCode = 0x1f;

    private const byte NotNullFlag = 1;

    private readonly BindSession _session;

    public ScalarDerivation(BindSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;
        Query = new QueryOperatorState
        {
            Arena = this,
            DeterminismCode = 0,
            SecondaryCode = 0,
            ColumnOrdinal = 0,
        };
    }

    public BindSettings Settings => _session.Settings;

    public BindErrors Errors => _session.Errors;

    public object Arena => this;

    public int DefaultCollationWord => _session.DefaultCollationWord;

    public bool DeriveByRules(BoundExpression node, int kind, int firstRule, int ruleCount, bool raise)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (LeaveUnknown(node))
        {
            return true;
        }

        var op = node.Operator;
        var operands = node.Children.Select(child => OperandOf(child!.Operator)).ToArray();
        var rules = new Rules(this, node, new RuleOperator(op.ClassNo, kind, op.IntrinsicId, 0), operands);
        var raisedBefore = Errors.Raised.Count;
        var succeeded = rules.Derive(firstRule, ruleCount, raise);
        if (!succeeded || Errors.Raised.Count > raisedBefore)
        {
            return false;
        }

        op.SetType(rules.ResultType);
        op.Coercibility = rules.ResultCoercibility;
        op.TypeDerived = true;
        return true;
    }

    public bool DeriveIntrinsic(BoundExpression node, BuiltinRuleEntry entry, bool raise)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (entry.Id == IsNullId && node.Children.Length == 2)
        {
            return DeriveIsNull(node, raise);
        }

        if (entry.Id is ConcatId or ConcatWithSeparatorId)
        {
            return LeaveUnknown(node) || DeriveConcat(node, raise);
        }

        if (entry.Id is GreatestId or LeastId)
        {
            return DeriveGreatestLeast(node, raise);
        }

        if (entry.Id == FormatMessageId)
        {
            return LeaveUnknown(node) || DeriveFormatMessage(node, entry, raise);
        }

        if (entry.Id is AiClassifyId or AiExtractId)
        {
            return LeaveUnknown(node) || DeriveAiCommon(node, entry, raise);
        }

        var (first, count) = IntrinsicRules(entry, node.Children.Length);
        if (count == 0)
        {
            throw new NotSupportedException($"result type derivation of {entry.Name}");
        }

        if (!Enumerable.Range(first, count).Any(rule => OperatorRule.At(rule).ParameterCount == node.Children.Length))
        {
            throw new NotSupportedException($"argument list of {entry.Name} with {node.Children.Length} arguments");
        }

        return DeriveByRules(node, 0, first, count, raise);
    }

    private (int First, int Count) IntrinsicRules(BuiltinRuleEntry entry, int arguments)
    {
        var legacy = Settings.CompatibilityLevel < LegacyDatePartLevel;
        return entry.Id switch
        {
            0xa6 when legacy => (0xbd, 3),
            0xcb when legacy => (0xca, 2),
            0xe1 when legacy => (0x42, 2),
            0x23d => (entry.FirstRule + (arguments == 3 ? 2 : arguments == 1 ? 4 : 0), 2),
            0x91 or 0x8a when arguments == 1 => (entry.FirstRule + 2, 2),
            0x91 or 0x8a => throw new NotSupportedException("trim characters feature switch"),
            0x9a => (Settings.DateAddTakesBigInteger && !Settings.SessionTraceFlags.Contains(DateAddNarrowTraceFlag)
                ? entry.FirstRule + 6
                : entry.FirstRule, 6),
            LikeId => (entry.FirstRule, entry.RuleCount),
            _ => (entry.FirstRule, entry.RuleCount),
        };
    }

    private bool DeriveIsNull(BoundExpression node, bool raise)
    {
        if (LeaveUnknown(node))
        {
            return true;
        }

        var op = node.Operator;
        var first = node.Children[0]!.Operator;
        var second = node.Children[1]!.Operator;
        var secondNotNull = (second.Type.Flags & NotNullFlag) != 0;
        if (first.Type.Xvt == UntypedCode)
        {
            var source = second.Type.Xvt == UntypedCode ? first : second;
            op.SetType(source.Type);
            op.Coercibility = source.Coercibility;
            op.TypeDerived = true;
            return true;
        }

        var notNull = (first.Type.Flags & NotNullFlag) != 0;
        if (!CastChild(node, 1, new CastTarget(first.Type, 0, first.Coercibility, 0), raise))
        {
            return false;
        }

        var flags = notNull || secondNotNull ? (byte)(first.Type.Flags | NotNullFlag) : (byte)(first.Type.Flags & ~NotNullFlag);
        op.SetType(first.Type with { Flags = flags });
        op.Coercibility = first.Coercibility;
        op.TypeDerived = true;
        return true;
    }

    private static bool LeaveUnknown(BoundExpression node)
    {
        if (!node.Children.Any(child => child is { Operator.Type.Xvt: 0 }))
        {
            return false;
        }

        node.Operator.SetType(BoundOperator.EmptyType);
        node.Operator.TypeDerived = true;
        return true;
    }

    private static RuleOperand OperandOf(BoundOperator op)
    {
        var column = (op as IdentifierOperator)?.Value as ScannedColumnValueReference;
        return new RuleOperand(
            op.Type,
            op.Coercibility,
            op.ClassNo,
            op is IdentifierOperator { Value.Kind: ValueReferenceKind.Variable },
            op is BoundConstant constant ? constant.Value : null)
        {
            TableName = column?.TableName,
            ColumnName = column?.TableName is null ? null : column.Name,
        };
    }

    private bool CastChild(BoundExpression node, int index, CastTarget target, bool raise)
    {
        var child = node.Children[index]!;
        var insertion = ImplicitCastInsertion.Plan(child.Operator.Type, child.Operator.Coercibility, target, raise, false, false, _session);
        if (insertion.ErrorNumber != 0)
        {
            _session.Report(ConversionErrorReport.Create(insertion.ErrorNumber, child.Operator.Type, target.Type, null, null, node.Operator.LineNumber));
            return false;
        }

        switch (insertion.Outcome)
        {
            case CastOutcome.Refused:
                return false;
            case CastOutcome.NullRetyped:
                child.Operator.SetType(insertion.Target);
                child.Operator.Coercibility = insertion.Coercibility;
                break;
            case CastOutcome.ConversionAdded:
                CheckConversionDeterminism(child.Operator.Type.Xvt, insertion.Target.Xvt, 0);
                var request = new ConvertRequest(Arena, insertion.Target, child, insertion.Coercibility, insertion.ConversionFlags, insertion.Style, null);
                var converted = ConvertNodeBinding.Generate(request, _session);
                converted.Operator.TypeDerived = true;
                node.Children[index] = converted;
                break;
        }

        return true;
    }
}
