using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.StringBuiltin;

internal static class EditDistanceCappedComparison
{
    public static string RuleId => SarifRuleCatalog.EditDistanceCappedComparisonRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            The optional third argument of EDIT_DISTANCE reads like a filter on the distance, but
            it is a cap on the result. Oracle-confirmed (SQL Server 2025): once the distance
            reaches the cap the engine stops and returns the cap itself, so
            EDIT_DISTANCE('abcdef', 'uvwxyz', 2) is 2 although the strings are 6 edits apart.
            Across a million and a half string pairs the result was never above the cap.

            A predicate that asks for more than the cap - EDIT_DISTANCE(a, b, 2) > 2,
            EDIT_DISTANCE(a, b, 2) >= 3 or EDIT_DISTANCE(a, b, 2) = 5 - can therefore never be
            true. No error or warning is raised; the query just returns no rows, or the branch it
            guards is never taken, for any data.

            Only a literal max_distance of 1 or more compared with an integer literal is flagged.
            A max_distance of 0 or below means no cap, and a variable could hold any value.
            """,
        HowToFixIt: """
            Drop the third argument when the full distance is needed. To test that two strings
            are at least k edits apart, compare the capped result with >= k: it is k whenever the
            true distance is k or more.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Asking a capped distance for more than the cap",
                NoncompliantSql: """
                    SELECT a.Name, b.Name
                    FROM dbo.Customer AS a
                    JOIN dbo.Customer AS b ON a.Id < b.Id
                    WHERE EDIT_DISTANCE(a.Name, b.Name, 3) > 3;
                    """,
                NoncompliantExplanation: "The result is never above 3, so the predicate is never true and the query returns no rows however different the names are.",
                CompliantSql: """
                    SELECT a.Name, b.Name
                    FROM dbo.Customer AS a
                    JOIN dbo.Customer AS b ON a.Id < b.Id
                    WHERE EDIT_DISTANCE(a.Name, b.Name, 4) >= 4;
                    """,
                CompliantExplanation: "The cap is one above the threshold being tested, so reaching it means the names are at least 4 edits apart."),
        ]);
}
