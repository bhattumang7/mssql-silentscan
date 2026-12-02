using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Tests.Predicates;

public sealed class LikeVerdictFixture : ScannedDatabaseFixture
{
    internal static readonly (string Column, string Type)[] Columns =
    [
        ("Bt", "BIT"), ("Ti", "TINYINT"), ("Si", "SMALLINT"), ("I", "INT"), ("Bi", "BIGINT"), ("D", "DECIMAL(10, 2)"), ("D0", "DECIMAL(15, 0)"),
        ("Mo", "MONEY"), ("Sm", "SMALLMONEY"), ("Re", "REAL"), ("Fl", "FLOAT"),
        ("Dt", "DATE"), ("Sd", "SMALLDATETIME"), ("Dm", "DATETIME"), ("D2", "DATETIME2(7)"), ("Dto", "DATETIMEOFFSET(7)"), ("Tm", "TIME(7)"),
        ("G", "UNIQUEIDENTIFIER"), ("Bn", "BINARY(8)"), ("Vb", "VARBINARY(40)"),
        ("Ch", "CHAR(40) COLLATE Latin1_General_100_CI_AS"), ("Vc", "VARCHAR(40) COLLATE Latin1_General_100_CI_AS"),
        ("Nc", "NVARCHAR(40) COLLATE Latin1_General_100_CI_AS"), ("Sq", "VARCHAR(40) COLLATE SQL_Latin1_General_CP1_CI_AS"),
    ];

    internal static string Ddl =>
        "CREATE TABLE dbo.T (Id INT IDENTITY NOT NULL PRIMARY KEY, " + string.Join(", ", Columns.Select(c => $"{c.Column} {c.Type} NULL")) + ");\nGO\n"
        + string.Concat(Columns.Select(c => $"CREATE INDEX IX_{c.Column} ON dbo.T ({c.Column});\nGO\n"));

    protected override string Script => Ddl + string.Concat(LikeVerdictEngineAgreementTests.Cases.Select(c =>
        $"CREATE PROCEDURE dbo.{c.Procedure} AS BEGIN {c.Statement} END\nGO\n"));
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.VerdictScanForcedRuleId)]
public sealed class LikeVerdictEngineAgreementTests(LikeVerdictFixture fixture) : IClassFixture<LikeVerdictFixture>
{
    internal sealed record LikeCase(string Column, string Operand, bool Scans)
    {
        public string Name => Column + "_" + string.Concat(Operand.Where(char.IsLetterOrDigit)) + (Operand.Contains('\'') ? "Literal" : string.Empty);

        public string Procedure => "Like_" + Name;

        public string Statement => Operand.StartsWith('\'') || Operand.StartsWith("N'", StringComparison.Ordinal)
            ? $"SELECT Id FROM dbo.T WHERE {Column} LIKE {Operand};"
            : $"DECLARE @v {Operand}; SELECT Id FROM dbo.T WHERE {Column} LIKE @v;";
    }

    private static readonly string[] NonStringColumns =
        ["Bt", "Ti", "Si", "I", "Bi", "D", "D0", "Mo", "Sm", "Re", "Fl", "Dt", "Sd", "Dm", "D2", "Dto", "Tm", "G", "Bn", "Vb"];

    internal static readonly LikeCase[] Cases =
    [
        .. NonStringColumns.Select(c => new LikeCase(c, "VARCHAR(40)", true)),
        .. NonStringColumns.Select(c => new LikeCase(c, "'1%'", true)),
        new("I", "INT", true), new("I", "FLOAT", true), new("I", "REAL", true), new("D0", "FLOAT", true), new("Dt", "INT", true),
        new("Dt", "DATE", true), new("Bn", "BINARY(8)", true), new("Fl", "FLOAT", true), new("G", "UNIQUEIDENTIFIER", true),
        new("I", "NVARCHAR(40)", true), new("Dm", "DATETIME", true),
        new("Ch", "INT", false), new("Vc", "INT", false), new("Vc", "FLOAT", false), new("Nc", "INT", false), new("Sq", "INT", false),
        new("Vc", "DATETIME", false), new("Nc", "DECIMAL(10, 2)", false), new("Vc", "BIT", false), new("Sq", "MONEY", false),
        new("Vc", "VARCHAR(40)", false), new("Nc", "VARCHAR(40)", false), new("Vc", "'1%'", false), new("Sq", "'1%'", false),
        new("Sq", "NVARCHAR(40)", true), new("Sq", "N'1%'", true),
    ];

    public static TheoryData<string> CaseNames()
    {
        var data = new TheoryData<string>();
        foreach (var likeCase in Cases)
        {
            data.Add(likeCase.Name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task TheVerdictForLikeAgreesWithWhetherTheEngineConvertsTheColumnAndScansOnBothServers(string name)
    {
        var likeCase = Cases.Single(c => c.Name == name);
        Assert.NotEmpty(fixture.Servers);

        foreach (var server in fixture.Servers)
        {
            await using var connection = server.Connect();
            await connection.OpenAsync();
            await ExecuteAsync(connection, "SET SHOWPLAN_XML ON;");
            string plan;
            await using (var command = new SqlCommand(likeCase.Statement, connection))
            {
                await using var reader = await command.ExecuteReaderAsync();
                var plans = new List<string>();
                do
                {
                    while (await reader.ReadAsync())
                    {
                        plans.Add(reader.GetString(0));
                    }
                }
                while (await reader.NextResultAsync());

                plan = plans[^1];
            }

            var operators = XDocument.Parse(plan).Descendants().Where(e => e.Name.LocalName == "RelOp")
                .Select(e => (string?)e.Attribute("PhysicalOp"))
                .ToList();
            var scans = !operators.Contains("Index Seek") && !operators.Contains("Clustered Index Seek");
            Assert.True(likeCase.Scans == scans, $"{name} on {server.Label}: engine operators {string.Join(", ", operators)}.");

            var verdicts = server.Report.FindingsByRuleId.Values.SelectMany(f => f).OfType<TypedPredicateFinding>()
                .Where(f => ScannedDatabaseFixture.NamesProcedure(f.SourcePath, likeCase.Procedure))
                .Select(f => f.Verdict)
                .ToList();
            var forced = verdicts.Contains(Verdict.ScanForced);
            Assert.True(likeCase.Scans == forced, $"{name} on {server.Label}: the scanner reported [{string.Join(", ", verdicts)}], expected a forced scan: {likeCase.Scans}.");
            Assert.DoesNotContain(Verdict.OperandClash, verdicts);
        }
    }

    private static async Task ExecuteAsync(SqlConnection connection, string statement)
    {
        await using var command = new SqlCommand(statement, connection);
        await command.ExecuteNonQueryAsync();
    }
}
