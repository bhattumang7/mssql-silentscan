namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct BitmapProbe(ColRefId Key, int BuildGroupId);

public sealed record RelBitmapJoin(RelJoin Join) : RelOp;

public sealed record RelProbeFilter(RelOp Child, ScalarOp? Predicate, EquatableList<BitmapProbe> Probes) : RelOp
{
    public const string ProbeFunction = "PROBE";

    public ScalarOp Condition()
    {
        var terms = new List<ScalarOp>();
        if (Predicate is not null)
        {
            ScalarOp.CollectConjuncts(Predicate, terms);
        }

        terms.AddRange(Probes.Select(probe => new ScaIntrinsic(
            ProbeFunction,
            EquatableList.Of<ScalarOp>(new ScaColRef(probe.Key), new ScaColRef(probe.Key)))));
        return terms.Count == 1 ? terms[0] : new ScaLogical(LogicalBoolOp.And, EquatableList.From(terms));
    }
}
