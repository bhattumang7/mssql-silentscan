using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.IndexShape;

internal static class HashIndexKeyPartlyBound
{
    public static string RuleId => SarifRuleCatalog.HashIndexKeyPartlyBoundRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A hash index finds rows by hashing the values of all its key columns together. With any
            key column missing there is no hash to look up, so the index cannot be used at all and
            the rows are found by scanning.
            """,
        HowToFixIt: """
            Compare every key column for equality, or add a nonclustered index that leads with the
            columns the query constrains.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Filtering on part of a hash index key",
                NoncompliantSql: """
                    CREATE TABLE dbo.Sessions (SessionId INT NOT NULL PRIMARY KEY NONCLUSTERED, TenantId INT NOT NULL, UserId INT NOT NULL,
                        INDEX IX_Sessions_Tenant_User NONCLUSTERED HASH (TenantId, UserId) WITH (BUCKET_COUNT = 1024))
                    WITH (MEMORY_OPTIMIZED = ON, DURABILITY = SCHEMA_ONLY);
                    GO
                    SELECT SessionId
                    FROM dbo.Sessions
                    WHERE TenantId = 1;
                    """,
                NoncompliantExplanation: "UserId is not compared, so the hash index cannot be used.",
                CompliantSql: """
                    SELECT SessionId
                    FROM dbo.Sessions
                    WHERE TenantId = 1 AND UserId = 2;
                    """,
                CompliantExplanation: "Both key columns are compared for equality, so the index is seeked."),
        ]);
}
