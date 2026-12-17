using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.JsonBuiltin;

internal static class JsonPathCaseCollision
{
    public static string RuleId => SarifRuleCatalog.JsonPathCaseCollisionRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            JSON paths are case sensitive: in a document that holds both "a" and "A", '$.a' and
            '$.A' name different keys. On the json type the engine keeps the paths it has parsed in
            one cache that compares them without regard to ASCII letter case, so the second path of
            a query that differs from an earlier one only in case is given the earlier path's
            parse. Oracle-confirmed on SQL Server 2025: with a document {"a":1,"A":2},
            SELECT JSON_VALUE(d, '$.a'), JSON_VALUE(d, '$.A') returns 1 and 1, and with the paths
            in the other order it returns 2 and 2. Against a document that only holds "a", the call
            for '$.A' returns that value instead of NULL, and a JSON_PATH_EXISTS for '$.A'
            reports that the path exists.

            The same call on an nvarchar document reads each path as written, so the result changes
            when a column is moved from nvarchar to json. Nothing reports the change. Whether the
            result differs depends on the key names the documents hold, so the finding is reported
            at medium confidence.
            """,
        HowToFixIt: """
            Avoid keys that differ only in letter case, or read the second path in a form that is
            not the same text without regard to case (a lax keyword before the root), or read the
            value from an nvarchar copy of the document.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Two keys that differ only in case",
                NoncompliantSql: """
                    CREATE TABLE dbo.Doc (Id INT NOT NULL PRIMARY KEY, Body JSON NOT NULL);

                    SELECT JSON_VALUE(Body, '$.a') AS Lower, JSON_VALUE(Body, '$.A') AS Upper FROM dbo.Doc;
                    """,
                NoncompliantExplanation: "For a document {\"a\":1,\"A\":2} both columns return 1 - the second path is evaluated as the first.",
                CompliantSql: """
                    CREATE TABLE dbo.Doc (Id INT NOT NULL PRIMARY KEY, Body JSON NOT NULL);

                    SELECT JSON_VALUE(Body, '$.a') AS Lower, JSON_VALUE(Body, 'lax $.A') AS Upper FROM dbo.Doc;
                    """,
                CompliantExplanation: "The second path is not the same text as the first, so it is parsed on its own and returns 2."),
        ]);
}
