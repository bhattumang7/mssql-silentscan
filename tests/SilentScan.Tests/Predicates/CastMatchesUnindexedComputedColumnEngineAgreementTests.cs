using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1CastOrConvertOnColumnRuleId)]
public abstract class CastMatchesUnindexedComputedColumnEngineAgreementTests : OracleTestFixture
{
    private const int NoPlanBecauseOfHints = 8622;

    private sealed record Variant(string Table, bool SeekLost);

    private sealed record PredicateCase(string Name, string Predicate, string Parameters = "");

    private static readonly Variant[] Variants =
    [
        new("Plain", false),
        new("Unindexed", true),
        new("Persisted", true),
        new("NonLeading", true),
        new("Leading", false),
        new("Differs", false),
    ];

    private static readonly PredicateCase[] Predicates =
    [
        new("Equality", "CAST(A AS BIGINT) = 5"),
        new("ConvertForm", "CONVERT(BIGINT, A) = 5"),
        new("ConvertStyleZero", "CONVERT(BIGINT, A, 0) = 5"),
        new("Variable", "CAST(A AS BIGINT) = @p", "@p BIGINT = 5"),
        new("GreaterThan", "CAST(A AS BIGINT) > 5"),
        new("LessOrEqual", "CAST(A AS BIGINT) <= 5"),
        new("Between", "CAST(A AS BIGINT) BETWEEN 5 AND 9"),
        new("NotEqual", "CAST(A AS BIGINT) <> 5"),
        new("InList", "CAST(A AS BIGINT) IN (5, 6)"),
        new("OrOfEqualities", "CAST(A AS BIGINT) = 5 OR CAST(A AS BIGINT) = 6"),
        new("DateEquality", "CONVERT(DATE, D) = '20240101'"),
        new("DateVariable", "CAST(D AS DATE) = @d", "@d DATE = '20240101'"),
        new("StringWidening", "CAST(S AS NVARCHAR(40)) = N'abc'"),
    ];

    private static IEnumerable<(Variant Variant, PredicateCase Predicate)> Combinations() =>
        from variant in Variants
        from predicate in Predicates
        select (variant, predicate);

    private static string ProcedureName(Variant variant, PredicateCase predicate) => $"{variant.Table}_{predicate.Name}";

    protected override string Ddl => FullDdl;

    private static string TableDdl(string table, string computedColumns, string indexes) =>
        $"""
        CREATE TABLE dbo.{table} (Id INT NOT NULL PRIMARY KEY, A INT NOT NULL, D DATETIME NOT NULL, S VARCHAR(20) COLLATE Latin1_General_CI_AS NOT NULL{computedColumns});
        GO
        {indexes}
        GO

        """;

    private static string BaseIndexes(string table) =>
        $"CREATE INDEX IX_{table}_A ON dbo.{table} (A);\nCREATE INDEX IX_{table}_D ON dbo.{table} (D);\nCREATE INDEX IX_{table}_S ON dbo.{table} (S);";

    private const string Computed = ",\n CA AS CAST(A AS BIGINT), CD AS CONVERT(DATE, D), CS AS CAST(S AS NVARCHAR(40))";

    private const string ComputedPersisted = ",\n CA AS CAST(A AS BIGINT) PERSISTED, CD AS CONVERT(DATE, D) PERSISTED, CS AS CAST(S AS NVARCHAR(40)) PERSISTED";

    private const string ComputedDiffering = ",\n CA AS CAST(A AS DECIMAL(19, 0)), CD AS CONVERT(DATETIME2(3), D), CS AS CAST(S AS NVARCHAR(41))";

    private static string FullDdl =>
        TableDdl("Plain", string.Empty, BaseIndexes("Plain"))
        + TableDdl("Unindexed", Computed, BaseIndexes("Unindexed"))
        + TableDdl("Persisted", ComputedPersisted, BaseIndexes("Persisted"))
        + TableDdl(
            "NonLeading", Computed,
            "CREATE INDEX IX_NonLeading_A ON dbo.NonLeading (A, CA);\nCREATE INDEX IX_NonLeading_D ON dbo.NonLeading (D, CD);\nCREATE INDEX IX_NonLeading_S ON dbo.NonLeading (S, CS);")
        + TableDdl(
            "Leading", Computed,
            BaseIndexes("Leading") + "\nCREATE INDEX IX_Leading_CA ON dbo.Leading (CA);\nCREATE INDEX IX_Leading_CD ON dbo.Leading (CD);\nCREATE INDEX IX_Leading_CS ON dbo.Leading (CS);")
        + TableDdl("Differs", ComputedDiffering, BaseIndexes("Differs"))
        + string.Concat(Combinations().Select(c => ProcedureDdl(c.Variant, c.Predicate)));

    private static string ProcedureDdl(Variant variant, PredicateCase predicate) =>
        $"CREATE PROCEDURE dbo.{ProcedureName(variant, predicate)}{(predicate.Parameters.Length > 0 ? " " + predicate.Parameters : string.Empty)} AS SELECT Id FROM dbo.{variant.Table} WITH (FORCESEEK) WHERE {predicate.Predicate};\nGO\n";

    protected abstract Lazy<Task<HashSet<string>>> Flagged { get; }

    protected static async Task<HashSet<string>> FlaggedProceduresAsync(SqlServerOptions options)
    {
        var report = await EngineAuthoritativeScan.ScanOnAsync(FullDdl, options, null);
        return
        [
            .. report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<SargabilityFinding>()
                .Where(f => f.Kind == SargabilityFindingKind.CastOrConvertOnColumn).Select(f => f.SourcePath),
        ];
    }

    [Fact]
    public async Task ScannerReportsTheCastExactlyWhereAMatchingComputedColumnWithoutALeadingIndexTakesTheSeekAway()
    {
        var flagged = await Flagged.Value;
        List<string> disagreements = [];

        await using var connection = await OpenConnectionAsync();
        foreach (var (variant, predicate) in Combinations())
        {
            var name = ProcedureName(variant, predicate);
            var engineError = await SqlErrorNumberAsync(connection, $"EXEC dbo.{name};");
            var engineScans = engineError == NoPlanBecauseOfHints;
            if (engineError is not (null or NoPlanBecauseOfHints) || engineScans != variant.SeekLost || flagged.Contains($"dbo.{name}") != engineScans)
            {
                disagreements.Add($"{name}: {predicate.Predicate}: engine error {engineError}, scanner {(flagged.Contains($"dbo.{name}") ? "reports" : "is silent")}, expected the seek {(variant.SeekLost ? "lost" : "kept")}");
            }
        }

        Assert.True(disagreements.Count == 0, $"{disagreements.Count} case(s) disagree:\n{string.Join('\n', disagreements)}");
    }
}

public sealed class CastMatchesUnindexedComputedColumnOnDockerTests : CastMatchesUnindexedComputedColumnEngineAgreementTests
{
    private static readonly Lazy<Task<HashSet<string>>> Scanned = new(() => FlaggedProceduresAsync(SqlServerOptions.LocalDocker));

    protected override Lazy<Task<HashSet<string>>> Flagged => Scanned;
}

public sealed class CastMatchesUnindexedComputedColumnOnLatestTests : CastMatchesUnindexedComputedColumnEngineAgreementTests
{
    private static readonly Lazy<Task<HashSet<string>>> Scanned = new(() => FlaggedProceduresAsync(SqlServerOptions.LocalDockerLatest));

    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;

    protected override Lazy<Task<HashSet<string>>> Flagged => Scanned;
}
