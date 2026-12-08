using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Join;

internal static class NullTestArmLeavesNoJoinKey
{
    public static string RuleId => SarifRuleCatalog.CartesianJoinRuleId(CartesianJoinKind.NullTestArmLeavesNoJoinKey);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A hash join and a merge join both need an equality that is a whole AND term of the join
            condition. An equality that is only one arm of an OR with an IS NULL test is not one, so
            the engine can only loop: for every row of one input it searches the other.
            """,
        HowToFixIt: """
            Make the match an equality term of its own, or write the equality case and the NULL
            cases as separate queries combined with UNION ALL.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "An optional match written with OR IS NULL",
                NoncompliantSql: """
                    CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, RegionId INT NULL);
                    CREATE TABLE dbo.Prices (PriceId INT NOT NULL PRIMARY KEY, RegionId INT NULL);
                    GO
                    SELECT o.OrderId, p.PriceId
                    FROM dbo.Orders o
                    JOIN dbo.Prices p ON o.RegionId = p.RegionId OR p.RegionId IS NULL;
                    """,
                NoncompliantExplanation: "The equality is only an OR arm, so the join has no key and can only loop.",
                CompliantSql: """
                    SELECT o.OrderId, p.PriceId
                    FROM dbo.Orders o
                    JOIN dbo.Prices p ON o.RegionId = p.RegionId
                    UNION ALL
                    SELECT o.OrderId, p.PriceId
                    FROM dbo.Orders o
                    CROSS JOIN dbo.Prices p
                    WHERE p.RegionId IS NULL;
                    """,
                CompliantExplanation: "The first query has an equality key, and the unmatched-region prices are added separately."),
        ]);
}
