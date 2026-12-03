using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1CastOrConvertOnColumnRuleId)]
public abstract class StringConversionSeekMatrixEngineAgreementTests : OracleTestFixture
{
    private const int NoPlanBecauseOfHints = 8622;

    private sealed record SourceColumn(string Name, string Type, string Collation, bool Nullable);

    private sealed record Probe(string Procedure, SourceColumn Column, string Target, int TargetLength, string Form, string? Collation)
    {
        public string Operand => Form == "Inner" ? $"{Column.Name} COLLATE {Collation}" : Column.Name;

        public string Cast => $"CAST({Operand} AS {Target}({(TargetLength == MaxLength ? "MAX" : TargetLength.ToString(System.Globalization.CultureInfo.InvariantCulture))})){(Form == "Outer" ? $" COLLATE {Collation}" : string.Empty)}";

        public string Literal => Target is "NCHAR" or "NVARCHAR" ? "N'abc'" : "'abc'";

        public string Body => $"SELECT Id FROM dbo.M WITH (FORCESEEK) WHERE {Cast} = {Literal}";
    }

    private static readonly string[] SourceTypes = ["CHAR", "VARCHAR", "NCHAR", "NVARCHAR"];

    private static readonly string[] SourceCollations =
    [
        "Latin1_General_100_CI_AS",
        "Latin1_General_100_CS_AS",
        "SQL_Latin1_General_CP1_CI_AS",
        "Latin1_General_100_BIN2",
        "Latin1_General_BIN",
        "SQL_Latin1_General_CP437_BIN",
        "SQL_Latin1_General_CP437_BIN2",
    ];

    private static readonly string[] ExplicitCollations =
    [
        "Latin1_General_100_CS_AS",
        "Latin1_General_100_CI_AI",
        "SQL_Latin1_General_CP1_CI_AS",
        "Latin1_General_100_BIN2",
        "Latin1_General_BIN",
        "SQL_Latin1_General_CP437_BIN",
        "Japanese_Unicode_BIN2",
    ];

    private const int MaxLength = 0;

    private static readonly int[] PlainTargetLengths = [5, 10, 20, MaxLength];

    private static readonly int[] CollatedTargetLengths = [10, MaxLength];

    private static readonly SourceColumn[] Columns =
    [
        .. from type in SourceTypes
           from collation in SourceCollations
           select new SourceColumn($"C_{type}_{collation}", type, collation, false),
        .. from type in SourceTypes
           select new SourceColumn($"N_{type}", type, SourceCollations[0], true),
    ];

    private static bool AllowsLength(string target, int length) => length != MaxLength || target is "VARCHAR" or "NVARCHAR";

    private static IEnumerable<Probe> Probes()
    {
        var number = 0;
        foreach (var column in Columns)
        {
            foreach (var target in SourceTypes)
            {
                foreach (var length in PlainTargetLengths.Where(l => AllowsLength(target, l)))
                {
                    yield return new Probe($"p{number++}", column, target, length, "None", null);
                }

                if (column.Nullable)
                {
                    continue;
                }

                foreach (var (length, collation) in from length in CollatedTargetLengths.Where(l => AllowsLength(target, l)) from collation in ExplicitCollations select (length, collation))
                {
                    yield return new Probe($"p{number++}", column, target, length, "Outer", collation);
                    yield return new Probe($"p{number++}", column, target, length, "Inner", collation);
                }
            }
        }
    }

    private static readonly Lazy<IReadOnlyList<Probe>> AllProbes = new(() => [.. Probes()]);

    protected override string Ddl => FullDdl;

    private static string FullDdl =>
        "CREATE TABLE dbo.M (Id INT NOT NULL PRIMARY KEY, "
        + string.Join(", ", Columns.Select(c => $"{c.Name} {c.Type}(10) COLLATE {c.Collation} {(c.Nullable ? "NULL" : "NOT NULL")}")) + ");\nGO\n"
        + string.Concat(Columns.Select(c => $"CREATE INDEX IX_{c.Name} ON dbo.M ({c.Name});\n")) + "GO\n"
        + string.Concat(AllProbes.Value.Select(p => $"CREATE PROCEDURE dbo.{p.Procedure} AS {p.Body};\nGO\n"));

    protected static async Task<HashSet<string>> FlaggedProceduresAsync(SqlServerOptions options)
    {
        var report = await EngineAuthoritativeScan.ScanOnAsync(FullDdl, options, null);
        return
        [
            .. report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<SargabilityFinding>()
                .Where(f => f.Kind == SargabilityFindingKind.CastOrConvertOnColumn).Select(f => f.SourcePath),
        ];
    }

    protected abstract Lazy<Task<HashSet<string>>> Flagged { get; }

    [Fact]
    public async Task ScannerReportsTheCastExactlyWhereTheEngineCannotSeekThroughTheConversion()
    {
        var flagged = await Flagged.Value;
        List<string> disagreements = [];
        List<string> unexpected = [];
        var seeks = 0;

        await using var connection = await OpenConnectionAsync();
        foreach (var probe in AllProbes.Value)
        {
            var error = await SqlErrorNumberAsync(connection, $"EXEC dbo.{probe.Procedure};");
            if (error is not (null or NoPlanBecauseOfHints))
            {
                unexpected.Add($"{probe.Cast} over {probe.Column.Type}({probe.Column.Collation}): error {error}");
                continue;
            }

            var engineSeeks = error is null;
            seeks += engineSeeks ? 1 : 0;
            if (engineSeeks == flagged.Contains($"dbo.{probe.Procedure}"))
            {
                disagreements.Add(
                    $"{probe.Cast} over {probe.Column.Type}(10) {probe.Column.Collation} {(probe.Column.Nullable ? "NULL" : "NOT NULL")}: engine {(engineSeeks ? "seeks" : "scans")}, scanner {(engineSeeks ? "reports" : "is silent")}");
            }
        }

        Assert.True(
            seeks > 0 && seeks < AllProbes.Value.Count && flagged.Count > 0,
            $"the matrix must contain both seeking and scanning conversions: the engine seeks through {seeks} of {AllProbes.Value.Count}, the scanner reports {flagged.Count}");
        Assert.True(unexpected.Count == 0, $"{unexpected.Count} probe(s) failed for another reason:\n{string.Join('\n', unexpected.Take(20))}");
        Assert.True(disagreements.Count == 0, $"{disagreements.Count} of {AllProbes.Value.Count} probe(s) disagree:\n{string.Join('\n', disagreements.Take(80))}");
    }
}

public sealed class StringConversionSeekMatrixOnDockerTests : StringConversionSeekMatrixEngineAgreementTests
{
    private static readonly Lazy<Task<HashSet<string>>> Scanned = new(() => FlaggedProceduresAsync(SqlServerOptions.LocalDocker));

    protected override Lazy<Task<HashSet<string>>> Flagged => Scanned;
}

public sealed class StringConversionSeekMatrixOnLatestTests : StringConversionSeekMatrixEngineAgreementTests
{
    private static readonly Lazy<Task<HashSet<string>>> Scanned = new(() => FlaggedProceduresAsync(SqlServerOptions.LocalDockerLatest));

    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;

    protected override Lazy<Task<HashSet<string>>> Flagged => Scanned;
}
