namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class Batch9OptimizerRulesDocs
{
    public static RuleDocContent NoParallelForJsonIndexUpdate { get; } = new(
        WhyItMatters: """
            Modifying a JSON column that has an enabled JSON index in an UPDATE or MERGE statement forces the optimizer
            to compile the entire plan serial (NonParallelPlanReason = NoParallelForJsonIndexUpdate).
            """,
        HowToFixIt: "Isolate JSON updates or avoid indexing high-churn JSON columns.",
        Examples:
        [
            new RuleDocExample(
                Title: "UPDATE on JSON-indexed column forces serial plan",
                NoncompliantSql: "UPDATE dbo.Docs SET Payload = JSON_MODIFY(Payload, '$.a', 9);",
                NoncompliantExplanation: "Maintaining the JSON index on Payload forces the entire query serial.",
                CompliantSql: "UPDATE dbo.Docs SET Status = 1;",
                CompliantExplanation: "Updates that do not modify the JSON-indexed column can run in parallel."),
        ]);

    public static RuleDocContent LobSelfReferencingDml { get; } = new(
        WhyItMatters: """
            A self-referencing DELETE on a table with a LOB column or a self-referencing UPDATE that modifies a LOB column
            forces a serial Halloween Protection spool, disabling parallelism for the entire query plan.
            """,
        HowToFixIt: "Stage target keys into a #temp table first, then perform the DELETE or LOB UPDATE.",
        Examples:
        [
            new RuleDocExample(
                Title: "Self-referencing DELETE on LOB table",
                NoncompliantSql: "DELETE t FROM dbo.LobTable t WHERE EXISTS (SELECT 1 FROM dbo.LobTable s WHERE s.Grp = t.Grp);",
                NoncompliantExplanation: "Halloween Protection spool on a LOB table forces the entire plan serial.",
                CompliantSql: "SELECT Id INTO #Keys FROM dbo.LobTable WHERE ...; DELETE t FROM dbo.LobTable t JOIN #Keys k ON k.Id = t.Id;",
                CompliantExplanation: "Decouple the read and write via a staging table to preserve parallelism."),
        ]);

    public static RuleDocContent MstvfWithNonConstantArgument { get; } = new(
        WhyItMatters: """
            Passing a column or non-constant expression to a multi-statement table-valued function (MSTVF) forces the
            entire query plan serial (CouldNotGenerateValidParallelPlan).
            """,
        HowToFixIt: "Rewrite the MSTVF as an inline TVF or pass a constant/parameter argument.",
        Examples:
        [
            new RuleDocExample(
                Title: "CROSS APPLY MSTVF with column argument",
                NoncompliantSql: "SELECT * FROM dbo.Orders o CROSS APPLY dbo.fn_Mstvf(o.CustomerId);",
                NoncompliantExplanation: "Non-constant MSTVF argument forces the entire plan serial.",
                CompliantSql: "SELECT * FROM dbo.Orders o CROSS APPLY dbo.fn_InlineTvf(o.CustomerId);",
                CompliantExplanation: "Inline TVFs expand into the query tree and support parallelism."),
        ]);

    public static RuleDocContent WideExchangeColumnLimit { get; } = new(
        WhyItMatters: """
            Passing more than 2046 columns across a parallel Exchange operator exceeds SQL Server's Exchange column limit
            and forces the entire query plan serial.
            """,
        HowToFixIt: "Project only the needed columns before ORDER BY, GROUP BY, or DISTINCT.",
        Examples:
        [
            new RuleDocExample(
                Title: "Wide query with > 2046 columns sorted",
                NoncompliantSql: "SELECT c1, c2, /* ... > 2046 columns */ c2047 FROM dbo.WideTable ORDER BY c1;",
                NoncompliantExplanation: "Exceeding 2046 columns across Exchange forces serial execution.",
                CompliantSql: "SELECT c1, c2 FROM dbo.WideTable ORDER BY c1;",
                CompliantExplanation: "Keep projected columns <= 2046 across parallel exchanges."),
        ]);

    public static RuleDocContent TablockInsertWithNciForcedSerial { get; } = new(
        WhyItMatters: """
            Even at compatibility level 130+, INSERT ... WITH (TABLOCK) into a Heap or Clustered Columnstore table with
            an enabled nonclustered index runs the Insert and Index Insert zone serially above Gather Streams.
            """,
        HowToFixIt: "Disable nonclustered indexes before large bulk loads and rebuild them afterward if parallel insert is needed.",
        Examples:
        [
            new RuleDocExample(
                Title: "TABLOCK INSERT into Heap with enabled NCI",
                NoncompliantSql: "INSERT INTO dbo.HeapWithNci WITH (TABLOCK) SELECT * FROM dbo.Staging;",
                NoncompliantExplanation: "The enabled NCI forces the Insert zone serial above Gather Streams.",
                CompliantSql: "ALTER INDEX IX_Nci ON dbo.HeapWithNci DISABLE; INSERT INTO dbo.HeapWithNci WITH (TABLOCK) SELECT * FROM dbo.Staging;",
                CompliantExplanation: "Disable NCIs during the load so the Heap insert runs in parallel."),
        ]);

    public static RuleDocContent BatchModeWindowOrSortDisqualifier { get; } = new(
        WhyItMatters: """
            Window functions or sorts using NTILE(@var), FIRST_VALUE, LAST_VALUE on default/unbounded frame, IGNORE NULLS,
            multi-row sliding frames, Sort > 1024 columns, or LOB sort keys below compat 170 fall back to Row Mode.
            """,
        HowToFixIt: "Use Batch-Mode-eligible framing and keep Sort output columns <= 1024.",
        Examples:
        [
            new RuleDocExample(
                Title: "FIRST_VALUE or sliding frame falls back to Row Mode",
                NoncompliantSql: "SELECT FIRST_VALUE(Val) OVER (PARTITION BY Grp ORDER BY Id) FROM dbo.CciTable;",
                NoncompliantExplanation: "FIRST_VALUE executes in Row-mode Window Spool instead of Batch-mode Window Aggregate.",
                CompliantSql: "SELECT LAST_VALUE(Val) OVER (PARTITION BY Grp ORDER BY Id ROWS BETWEEN 1 PRECEDING AND 1 PRECEDING) FROM dbo.CciTable;",
                CompliantExplanation: "Use Batch-Mode-eligible window functions and frames."),
        ]);
}
