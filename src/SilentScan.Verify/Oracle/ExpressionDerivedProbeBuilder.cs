using SilentScan.Core.Common;
using SilentScan.Core.Predicates;

namespace SilentScan.Verify.Oracle;

public static class ExpressionDerivedProbeBuilder
{
    public static string? Build(ExpressionDerivedFinding finding)
    {
        if (finding.PredicateFragmentText is not { } text || finding.ImmediateRelationQualifiedName is not { } relation)
        {
            return null;
        }

        var table = SqlIdentifier.BracketQualifiedName(relation);
        var fromClause = finding.ImmediateRelationAlias is { } alias
            ? $"{table} AS {SqlIdentifier.Bracket(alias)}"
            : table;

        return $"SELECT 1 FROM {fromClause} WHERE {text};";
    }
}
