using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.VerdictScanForcedRuleId)]
public abstract class StringOperandSeekMatrixEngineAgreementTests : OracleTestFixture
{
    private const int NoPlanBecauseOfHints = 8622;

    private const int MaxLength = 0;

    private sealed record SourceColumn(string Name, string Type, string Collation);

    private sealed record Probe(string Procedure, SourceColumn Column, string OperandType, int OperandLength, string? OperandCollation)
    {
        public string Declaration => $"@p {OperandType}({(OperandLength == MaxLength ? "MAX" : OperandLength.ToString(System.Globalization.CultureInfo.InvariantCulture))}) = {(OperandType is "NCHAR" or "NVARCHAR" ? "N'abc'" : "'abc'")}";

        public string Operand => OperandCollation is null ? "@p" : $"@p COLLATE {OperandCollation}";

        public string Body => $"DECLARE {Declaration}; SELECT Id FROM dbo.O WITH (FORCESEEK) WHERE {Column.Name} = {Operand}";
    }

    private static readonly string[] Types = ["CHAR", "VARCHAR", "NCHAR", "NVARCHAR"];

    private static readonly string[] Collations =
    [
        "Latin1_General_100_CI_AS",
        "Latin1_General_100_CS_AS",
        "SQL_Latin1_General_CP1_CI_AS",
        "Latin1_General_100_BIN2",
        "Latin1_General_BIN",
        "SQL_Latin1_General_CP437_BIN",
        "SQL_Latin1_General_CP437_BIN2",
    ];

    private static readonly string[] OperandCollations = [.. Collations, "Japanese_Unicode_BIN2"];

    private static readonly int[] CollatedLengths = [1, 5, 10, 20];

    private static readonly int[] Lengths = [5, 10, 20, MaxLength];

    private static readonly SourceColumn[] Columns =
    [
        .. from type in Types
           from collation in Collations
           select new SourceColumn($"C_{type}_{collation}", type, collation),
    ];

    private static bool AllowsLength(string type, int length) => length != MaxLength || type is "VARCHAR" or "NVARCHAR";

    private static IEnumerable<Probe> Probes()
    {
        var number = 0;
        foreach (var column in Columns)
        {
            foreach (var type in Types)
            {
                foreach (var length in Lengths.Where(l => AllowsLength(type, l)))
                {
                    yield return new Probe($"p{number++}", column, type, length, null);
                }

                foreach (var (length, collation) in from length in CollatedLengths from collation in OperandCollations select (length, collation))
                {
                    yield return new Probe($"p{number++}", column, type, length, collation);
                }
            }
        }
    }

    private static readonly Lazy<IReadOnlyList<Probe>> AllProbes = new(() => [.. Probes()]);

    protected override string Ddl => FullDdl;

    private static string FullDdl =>
        "CREATE TABLE dbo.O (Id INT NOT NULL PRIMARY KEY, "
        + string.Join(", ", Columns.Select(c => $"{c.Name} {c.Type}(10) COLLATE {c.Collation} NOT NULL")) + ");\nGO\n"
        + string.Concat(Columns.Select(c => $"CREATE INDEX IX_{c.Name} ON dbo.O ({c.Name});\n")) + "GO\n"
        + string.Concat(AllProbes.Value.Select(p => $"CREATE PROCEDURE dbo.{p.Procedure} AS BEGIN {p.Body} END;\nGO\n"));

    protected static async Task<HashSet<string>> ScanForcedProceduresAsync(SqlServerOptions options)
    {
        var report = await EngineAuthoritativeScan.ScanOnAsync(FullDdl, options, null);
        return
        [
            .. report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<TypedPredicateFinding>()
                .Where(f => f.Verdict == Verdict.ScanForced).Select(f => f.SourcePath),
        ];
    }

    protected abstract Lazy<Task<HashSet<string>>> Flagged { get; }

    [Fact]
    public async Task ScannerForcesAScanExactlyWhereTheEngineCannotSeekThroughTheImplicitConversion()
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
                unexpected.Add($"{probe.Column.Name} = {probe.Operand} ({probe.Declaration}): error {error}");
                continue;
            }

            var engineSeeks = error is null;
            seeks += engineSeeks ? 1 : 0;
            if (engineSeeks == flagged.Contains($"dbo.{probe.Procedure}"))
            {
                disagreements.Add(
                    $"{probe.Column.Type}(10) {probe.Column.Collation} = {probe.Operand} declared {probe.Declaration}: engine {(engineSeeks ? "seeks" : "scans")}, scanner {(engineSeeks ? "forces a scan" : "does not")}");
            }
        }

        Assert.True(
            seeks > 0 && seeks < AllProbes.Value.Count && flagged.Count > 0,
            $"the matrix must contain both seeking and scanning comparisons: the engine seeks through {seeks} of {AllProbes.Value.Count}, the scanner forces a scan for {flagged.Count}");
        Assert.True(unexpected.Count == 0, $"{unexpected.Count} probe(s) failed for another reason:\n{string.Join('\n', unexpected.Take(20))}");
        var summary = string.Join('\n', disagreements.GroupBy(d => (d.Contains("COLLATE", StringComparison.Ordinal) ? "explicit collate, " : "plain, ") + d.Split(" declared ")[1].Split(':')[1].Trim()).Select(g => $"{g.Count()} x {g.Key}"));
        Assert.True(disagreements.Count == 0, $"{disagreements.Count} of {AllProbes.Value.Count} probe(s) disagree:\n{summary}\n{string.Join('\n', disagreements.Take(30))}");
    }
}

public sealed class StringOperandSeekMatrixOnDockerTests : StringOperandSeekMatrixEngineAgreementTests
{
    private static readonly Lazy<Task<HashSet<string>>> Scanned = new(() => ScanForcedProceduresAsync(SqlServerOptions.LocalDocker));

    protected override Lazy<Task<HashSet<string>>> Flagged => Scanned;
}

public sealed class StringOperandSeekMatrixOnLatestTests : StringOperandSeekMatrixEngineAgreementTests
{
    private static readonly Lazy<Task<HashSet<string>>> Scanned = new(() => ScanForcedProceduresAsync(SqlServerOptions.LocalDockerLatest));

    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;

    protected override Lazy<Task<HashSet<string>>> Flagged => Scanned;
}
