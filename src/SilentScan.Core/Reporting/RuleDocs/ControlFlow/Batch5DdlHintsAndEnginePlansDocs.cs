namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class Batch5DdlHintsAndEnginePlansDocs
{
    public static RuleDocContent TempTableForeignKeySkipped { get; } = new(
        WhyItMatters: """
            SQL Server does not enforce FOREIGN KEY constraints on #local or ##global temporary tables: DDL succeeds with a
            severity-10 warning and silently skips creating the constraint, allowing orphan rows without error.
            """,
        HowToFixIt: "Remove the FOREIGN KEY from the temporary table DDL and enforce integrity in DML or with triggers/checks.",
        Examples:
        [
            new RuleDocExample(
                Title: "FOREIGN KEY on a temporary table is skipped",
                NoncompliantSql: "CREATE TABLE #Child (Id INT PRIMARY KEY, ParentId INT REFERENCES #Parent(Id));",
                NoncompliantExplanation: "The FOREIGN KEY is never created or checked on #Child.",
                CompliantSql: "CREATE TABLE #Child (Id INT PRIMARY KEY, ParentId INT NOT NULL);",
                CompliantExplanation: "Do not rely on FOREIGN KEY enforcement on temporary tables."),
        ]);

    public static RuleDocContent TempTableDbPrefixIgnored { get; } = new(
        WhyItMatters: """
            Qualifying a #temp or ##temp table with a database name (such as MyDb.dbo.#t) emits a severity-10 warning and
            silently ignores the database qualifier, resolving the object in tempdb instead.
            """,
        HowToFixIt: "Reference temporary tables without a database qualifier (#t or ##t).",
        Examples:
        [
            new RuleDocExample(
                Title: "Database prefix on #temp table ignored",
                NoncompliantSql: "CREATE TABLE AppDb.dbo.#Stage (Id INT);",
                NoncompliantExplanation: "AppDb is silently ignored and the table is created in tempdb.",
                CompliantSql: "CREATE TABLE #Stage (Id INT);",
                CompliantExplanation: "Omit the database prefix when creating or querying temporary tables."),
        ]);

    public static RuleDocContent LocalJoinHintForcesOrder { get; } = new(
        WhyItMatters: """
            Using any local join hint (LOOP, HASH, MERGE, or REMOTE JOIN) in a multi-table join implicitly enforces the
            syntactic join order for the entire query block, emitting warning 8625 and blocking optimizer join reordering.
            """,
        HowToFixIt: "Remove the local join hint unless the entire join order is intentionally fixed (or make OPTION (FORCE ORDER) explicit).",
        Examples:
        [
            new RuleDocExample(
                Title: "Local join hint locks join order",
                NoncompliantSql: "SELECT * FROM dbo.A a INNER LOOP JOIN dbo.B b ON b.Id = a.Id INNER JOIN dbo.C c ON c.Id = b.Id;",
                NoncompliantExplanation: "The LOOP hint locks the join order of A, B, and C across the whole query.",
                CompliantSql: "SELECT * FROM dbo.A a INNER JOIN dbo.B b ON b.Id = a.Id INNER JOIN dbo.C c ON c.Id = b.Id;",
                CompliantExplanation: "Removing the local join hint allows cost-based join reordering."),
        ]);

    public static RuleDocContent ViewIndexHintIgnored { get; } = new(
        WhyItMatters: """
            An INDEX(...) hint on a view without NOEXPAND is silently ignored (warning 4430) because the view is expanded into
            its underlying tables before index selection.
            """,
        HowToFixIt: "Add NOEXPAND with INDEX(...) on an indexed view, or remove the hint from a non-indexed view.",
        Examples:
        [
            new RuleDocExample(
                Title: "INDEX hint on view without NOEXPAND",
                NoncompliantSql: "SELECT * FROM dbo.IndexedView WITH (INDEX(IX_V));",
                NoncompliantExplanation: "The INDEX hint is silently discarded when the view is expanded.",
                CompliantSql: "SELECT * FROM dbo.IndexedView WITH (NOEXPAND, INDEX(IX_V));",
                CompliantExplanation: "NOEXPAND preserves the indexed view match and honors the INDEX hint."),
        ]);

    public static RuleDocContent AutoParamRecompileHintIgnored { get; } = new(
        WhyItMatters: """
            When PARAMETERIZATION FORCED is enabled, a RECOMPILE hint supplied via sp_create_plan_guide is silently stripped
            from auto-parameterized statements with severity-10 warning 10525.
            """,
        HowToFixIt: "Include OPTION (RECOMPILE) directly in the query text instead of attaching it via a plan guide on a forced-parameterization database.",
        Examples:
        [
            new RuleDocExample(
                Title: "Plan guide RECOMPILE stripped under FORCED parameterization",
                NoncompliantSql: "EXEC sys.sp_create_plan_guide @name = N'PG1', @stmt = N'SELECT * FROM dbo.T WHERE A = 1', @type = N'SQL', @hints = N'OPTION (RECOMPILE)';",
                NoncompliantExplanation: "The RECOMPILE hint is silently stripped when the statement auto-parameterizes.",
                CompliantSql: "SELECT * FROM dbo.T WHERE A = 1 OPTION (RECOMPILE);",
                CompliantExplanation: "An explicit OPTION (RECOMPILE) in the statement text is honored."),
        ]);

    public static RuleDocContent IndexDisableCascade { get; } = new(
        WhyItMatters: """
            ALTER INDEX ... DISABLE silently cascades with severity-10 warnings to disable referencing foreign keys, edge
            constraints, nonclustered indexes (when disabling a clustered index), and indexed views. Rebuilding only the
            target index later does not re-enable disabled foreign keys.
            """,
        HowToFixIt: "Re-enable dependent nonclustered indexes and indexed views, and re-enable/validate referencing foreign keys with CHECK CHECK CONSTRAINT.",
        Examples:
        [
            new RuleDocExample(
                Title: "Disabling a PK/clustered index cascades disables",
                NoncompliantSql: "ALTER INDEX PK_Parent ON dbo.Parent DISABLE;",
                NoncompliantExplanation: "Referencing foreign keys and nonclustered indexes are silently disabled.",
                CompliantSql: "ALTER INDEX PK_Parent ON dbo.Parent REBUILD;",
                CompliantExplanation: "REBUILD avoids disabling dependent indexes and constraints."),
        ]);

    public static RuleDocContent IndexReorganizeInUserTransaction { get; } = new(
        WhyItMatters: """
            Running ALTER INDEX ... REORGANIZE inside an explicit user transaction escalates the table lock from online IX to
            an exclusive X table lock (warning 2553), blocking all concurrent readers and writers.
            """,
        HowToFixIt: "Run ALTER INDEX ... REORGANIZE outside any explicit BEGIN TRANSACTION block.",
        Examples:
        [
            new RuleDocExample(
                Title: "REORGANIZE inside BEGIN TRAN takes an X table lock",
                NoncompliantSql: "BEGIN TRAN;\nALTER INDEX IX_T ON dbo.T REORGANIZE;\nCOMMIT;",
                NoncompliantExplanation: "The table is exclusively locked for the duration of the reorganize.",
                CompliantSql: "ALTER INDEX IX_T ON dbo.T REORGANIZE;",
                CompliantExplanation: "Outside a user transaction REORGANIZE runs online with IX locking."),
        ]);

    public static RuleDocContent HeapRebuildIndexOptionsIgnored { get; } = new(
        WhyItMatters: """
            Specifying PAD_INDEX, FILLFACTOR, SORT_IN_TEMPDB, IGNORE_DUP_KEY, or STATISTICS_NORECOMPUTE in ALTER TABLE ... REBUILD
            on a heap (a table with no clustered index) emits warning 11414 and applies only to nonclustered indexes, not the heap.
            """,
        HowToFixIt: "Remove clustered-index-only options from heap rebuilds, or add a clustered index.",
        Examples:
        [
            new RuleDocExample(
                Title: "Index options ignored on heap REBUILD",
                NoncompliantSql: "ALTER TABLE dbo.HeapTable REBUILD WITH (FILLFACTOR = 80, SORT_IN_TEMPDB = ON);",
                NoncompliantExplanation: "FILLFACTOR and SORT_IN_TEMPDB do not apply to the heap itself.",
                CompliantSql: "ALTER TABLE dbo.HeapTable REBUILD;",
                CompliantExplanation: "Rebuild the heap without clustered-index-only options."),
        ]);

    public static RuleDocContent PartitioningDdlWarning { get; } = new(
        WhyItMatters: """
            Partitioning DDL emits severity-10 warnings and alters behavior silently: unsorted CREATE PARTITION FUNCTION boundaries
            are sorted before mapping filegroups, extra filegroups in CREATE PARTITION SCHEME are ignored, SWITCH PARTITION on an
            unpartitioned table ignores the partition number, and clustered constraint filegroups override table filegroups.
            """,
        HowToFixIt: "Keep partition boundaries sorted, match scheme filegroup counts to boundaries + 1 (or +2 with NEXT USED), and specify matching filegroups.",
        Examples:
        [
            new RuleDocExample(
                Title: "Unsorted partition function boundaries",
                NoncompliantSql: "CREATE PARTITION FUNCTION PF (INT) AS RANGE RIGHT FOR VALUES (100, 10);",
                NoncompliantExplanation: "SQL Server sorts values to (10, 100), shifting filegroup mapping order.",
                CompliantSql: "CREATE PARTITION FUNCTION PF (INT) AS RANGE RIGHT FOR VALUES (10, 100);",
                CompliantExplanation: "Sorted boundary values match the intended filegroup order."),
        ]);

    public static RuleDocContent FullTextSilentWarning { get; } = new(
        WhyItMatters: """
            OPTIMIZE FOR (@v UNKNOWN) is silently ignored on full-text predicates (warning 30079), and ALTER FULLTEXT INDEX ...
            SET SEARCH PROPERTY LIST ... WITH NO POPULATION silently truncates the full-text index (warning 31202) so queries
            return partial/empty results until repopulated.
            """,
        HowToFixIt: "Remove OPTIMIZE FOR UNKNOWN on full-text variables and run a full population after changing a search property list.",
        Examples:
        [
            new RuleDocExample(
                Title: "Changing search property list with NO POPULATION",
                NoncompliantSql: "ALTER FULLTEXT INDEX ON dbo.Docs SET SEARCH PROPERTY LIST MyList WITH NO POPULATION;",
                NoncompliantExplanation: "Existing full-text index data is truncated and queries return empty results until populated.",
                CompliantSql: "ALTER FULLTEXT INDEX ON dbo.Docs SET SEARCH PROPERTY LIST MyList;\nALTER FULLTEXT INDEX ON dbo.Docs START FULL POPULATION;",
                CompliantExplanation: "Triggering full population restores full-text query completeness."),
        ]);

    public static RuleDocContent ExternalRestUserAgentOverwritten { get; } = new(
        WhyItMatters: """
            sys.sp_invoke_external_rest_endpoint always overwrites any caller-supplied User-Agent header with a system-defined
            value (severity-10 warning 31616).
            """,
        HowToFixIt: "Do not rely on custom User-Agent headers in @headers for sp_invoke_external_rest_endpoint.",
        Examples:
        [
            new RuleDocExample(
                Title: "User-Agent header silently overwritten",
                NoncompliantSql: "EXEC sys.sp_invoke_external_rest_endpoint @url = N'https://example.com', @headers = N'{\"User-Agent\":\"MyApp\"}';",
                NoncompliantExplanation: "The User-Agent header is silently replaced by SQL Server.",
                CompliantSql: "EXEC sys.sp_invoke_external_rest_endpoint @url = N'https://example.com';",
                CompliantExplanation: "Omit User-Agent or pass custom metadata in an application-specific header."),
        ]);

    public static RuleDocContent ColumnstoreBatchPushdownDisqualifier { get; } = new(
        WhyItMatters: """
            Batch-mode and columnstore pushdowns enforce strict compile-time limits: aggregate pushdown rejects DISTINCT,
            float/real/datetimeoffset/uniqueidentifier/string types, decimal(19..38), and divide/modulo; filter pushdown
            rejects multi-column conjuncts and non-range LIKE; batch HashAgg rejects MAX/MIN on MAX LOBs; batch TOP rejects
            PERCENT/WITH TIES; and bitmap filters / global string dictionaries require exact type/length/precision/scale equality.
            """,
        HowToFixIt: "Use supported types (decimal <= 18, integers, date/datetime2), avoid DISTINCT/LOB aggregates where pushdown matters, and align join key types/lengths.",
        Examples:
        [
            new RuleDocExample(
                Title: "DISTINCT or wide decimal disables columnstore aggregate pushdown",
                NoncompliantSql: "SELECT SUM(DISTINCT Amount) FROM dbo.FactColumnstore;",
                NoncompliantExplanation: "DISTINCT disqualifies storage-engine aggregate pushdown.",
                CompliantSql: "SELECT SUM(Amount) FROM dbo.FactColumnstore;",
                CompliantExplanation: "Removing DISTINCT enables storage-engine aggregate pushdown on supported types."),
        ]);

    public static RuleDocContent OptimizedLockingLaqDisqualified { get; } = new(
        WhyItMatters: """
            Under SQL Server 2025 Optimized Locking with RCSI, DML statements with UPDLOCK/XLOCK/HOLDLOCK/READCOMMITTEDLOCK
            hints or TOP ... WITH TIES disqualify Lock After Qualification (LAQ), falling back to acquiring U locks before
            qualification.
            """,
        HowToFixIt: "Remove locking hints and TOP ... WITH TIES from DML statements when Lock After Qualification concurrency is desired.",
        Examples:
        [
            new RuleDocExample(
                Title: "UPDLOCK disables Lock After Qualification",
                NoncompliantSql: "UPDATE t SET Val = 1 FROM dbo.T AS t WITH (UPDLOCK) WHERE Id = 1;",
                NoncompliantExplanation: "UPDLOCK forces pre-qualification locking and disables LAQ.",
                CompliantSql: "UPDATE dbo.T SET Val = 1 WHERE Id = 1;",
                CompliantExplanation: "Without locking hints, SQL Server 2025 can qualify rows under RCSI before locking."),
        ]);
}
