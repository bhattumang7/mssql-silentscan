using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Predicates;

namespace SilentScan.Verify.Oracle;

public static class Tier1ProbeBuilder
{
    public static string? Build(SargabilityFinding finding, DatabaseCatalog catalog)
    {
        if (finding.Kind is SargabilityFindingKind.RegexpSeekDropsMatches or SargabilityFindingKind.LikeSeekDropsMatches
            || finding.PredicateFragmentText is not { } fragmentText || finding.TableQualifiedName is not { } tableQualifiedName)
        {
            return null;
        }

        var table = SqlIdentifier.BracketQualifiedName(tableQualifiedName);

        if (finding.Kind is SargabilityFindingKind.LeadingWildcardLike or SargabilityFindingKind.RegexpPatternNoLiteralPrefix)
        {

            return $"SELECT 1 FROM {table} WHERE {fragmentText};";
        }

        var columnType = catalog.Find(tableQualifiedName)?.FindColumn(finding.ColumnName)?.Type;
        if (columnType is null)
        {
            return null;
        }

        var typeSyntax = SqlTypeSyntaxFormatter.Format(columnType);
        if (typeSyntax is null)
        {
            return null;
        }

        var collateClause = SqlTypeSyntaxFormatter.FormatCollateClause(columnType);
        return $"""
            DECLARE @p {typeSyntax};
            SELECT 1 FROM {table} WHERE {fragmentText} = @p{collateClause};
            """;
    }
}
