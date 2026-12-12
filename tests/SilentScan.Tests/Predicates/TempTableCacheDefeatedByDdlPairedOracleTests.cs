using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.QueryAntiPatternTempTableCacheDefeatedByDdlRuleId)]
public sealed class TempTableCacheDefeatedByDdlPairedOracleTests : RuleOracle
{
    private const string Indexed = "index-after-create";

    private const string Statement = "EXEC dbo.P;";

    protected override IReadOnlyList<Func<IFinding, IFinding>> ClaimMutations { get; } =
    [
        finding => ((QueryAntiPatternFinding)finding) with { SourcePath = "dbo.Other" },
    ];

    protected override IReadOnlyList<OracleCase> FiringCases { get; } =
    [
        new(Indexed, Module("CREATE TABLE #t (a INT, b INT); CREATE INDEX i1 ON #t (a);"), Statement),
        new("column-added-after-create", Module("CREATE TABLE #t (a INT, b INT); ALTER TABLE #t ADD c INT;"), Statement),
        new("xml-index-after-create", Module("CREATE TABLE #t (a INT NOT NULL PRIMARY KEY, x XML); CREATE PRIMARY XML INDEX i1 ON #t (x);"), Statement),
        new("index-from-an-exec-string", Module("CREATE TABLE #t (a INT, b INT); EXEC(N'CREATE INDEX i1 ON #t (a)');"), Statement),
        new("statistics-after-create", Module("CREATE TABLE #t (a INT, b INT); CREATE STATISTICS s1 ON #t (a);"), Statement),
        new("index-altered-after-create", Module("CREATE TABLE #t (a INT, b INT, INDEX i1 (a)); ALTER INDEX i1 ON #t REBUILD;"), Statement),
        new("index-dropped-after-create", Module("CREATE TABLE #t (a INT, b INT, INDEX i1 (a)); DROP INDEX i1 ON #t;"), Statement),
    ];

    protected override IReadOnlyList<SilentCase> SilentCases { get; } =
    [
        new(new("inline-indexes", Module("CREATE TABLE #t (a INT, b INT, INDEX i1 (a), INDEX i2 (b));"), Statement), Indexed, OwnSetup: true),
    ];

    private static string Module(string body) =>
        $"CREATE PROCEDURE dbo.P AS BEGIN\n{body}\nSELECT COUNT(*) AS C FROM #t;\nEND\nGO\n";
}
