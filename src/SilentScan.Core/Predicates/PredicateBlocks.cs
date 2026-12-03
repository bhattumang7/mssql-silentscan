using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Predicates;

internal sealed class PredicateBlocks
{
    private readonly List<(int Start, int End, IReadOnlyList<BooleanExpression> Conjuncts)> _blocks;

    private PredicateBlocks(List<(int, int, IReadOnlyList<BooleanExpression>)> blocks) => _blocks = blocks;

    public static PredicateBlocks Build(TSqlFragment root)
    {
        var collector = new Collector();
        root.Accept(collector);
        return new PredicateBlocks(collector.Blocks);
    }

    public IReadOnlyList<BooleanExpression> ConjunctsAround(TSqlFragment trigger)
    {
        var start = trigger.StartOffset;
        var end = start + trigger.FragmentLength;
        var enclosing = _blocks.Where(block => block.Start <= start && end <= block.End).OrderByDescending(block => block.Start).ToList();
        var conjuncts = new List<BooleanExpression>();
        for (var depth = 0; depth < enclosing.Count; depth++)
        {
            conjuncts.AddRange(enclosing[depth].Conjuncts.Where(conjunct => depth == 0 || !Encloses(conjunct, start, end)));
        }

        return conjuncts;
    }

    private static bool Encloses(TSqlFragment outer, int start, int end) =>
        outer.StartOffset <= start && end <= outer.StartOffset + outer.FragmentLength;

    private sealed class Collector : TSqlFragmentVisitor
    {
        public List<(int, int, IReadOnlyList<BooleanExpression>)> Blocks { get; } = [];

        public override void ExplicitVisit(QuerySpecification node)
        {
            Add(node, node.WhereClause?.SearchCondition, node.FromClause);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(UpdateSpecification node)
        {
            Add(node, node.WhereClause?.SearchCondition, node.FromClause);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(DeleteSpecification node)
        {
            Add(node, node.WhereClause?.SearchCondition, node.FromClause);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(MergeSpecification node)
        {
            Add(node, node.SearchCondition, from: null);
            base.ExplicitVisit(node);
        }

        private void Add(TSqlFragment node, BooleanExpression? where, FromClause? from)
        {
            var conjuncts = PredicateTreeWalker.FlattenAnd(where).ToList();
            foreach (var reference in from?.TableReferences ?? [])
            {
                conjuncts.AddRange(PredicateTreeWalker.FlattenJoinNodes(reference).SelectMany(join => PredicateTreeWalker.FlattenAnd(join.SearchCondition)));
            }

            Blocks.Add((node.StartOffset, node.StartOffset + node.FragmentLength, conjuncts));
        }
    }
}
