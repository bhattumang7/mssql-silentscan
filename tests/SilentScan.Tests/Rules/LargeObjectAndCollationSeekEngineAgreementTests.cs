using System.Xml.Linq;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.TypeInference;
using SilentScan.Tests.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify.Oracle;

namespace SilentScan.Tests.Rules;

public sealed class LargeObjectAndCollationSeekFixture : ScannedDatabaseFixture
{
    private const string Declarations =
        "DECLARE @vm VARCHAR(MAX) = 'a', @nm NVARCHAR(MAX) = N'a', @bm VARBINARY(MAX) = 0x01, @n20 NVARCHAR(20) = N'a', @v20 VARCHAR(20) = 'a';";

    internal const string Ddl = """
        CREATE TABLE dbo.Lob (
            Id INT NOT NULL PRIMARY KEY,
            Nv NVARCHAR(20) COLLATE Latin1_General_CI_AI NOT NULL,
            V VARCHAR(20) COLLATE Latin1_General_CI_AI NOT NULL,
            C CHAR(20) COLLATE Latin1_General_CI_AI NOT NULL,
            Nc NCHAR(20) COLLATE Latin1_General_CI_AI NOT NULL,
            B VARBINARY(20) NOT NULL,
            Nv2 NVARCHAR(20) COLLATE Latin1_General_CI_AS NOT NULL);
        GO
        CREATE INDEX IX_Lob_Nv ON dbo.Lob(Nv);
        CREATE INDEX IX_Lob_V ON dbo.Lob(V);
        CREATE INDEX IX_Lob_C ON dbo.Lob(C);
        CREATE INDEX IX_Lob_Nc ON dbo.Lob(Nc);
        CREATE INDEX IX_Lob_B ON dbo.Lob(B);
        CREATE INDEX IX_Lob_Nv2 ON dbo.Lob(Nv2);
        GO
        INSERT INTO dbo.Lob (Id, Nv, V, C, Nc, B, Nv2)
        SELECT TOP (600) n, CONCAT(N'k', n % 40), CONCAT('k', n % 40), CONCAT('k', n % 40), CONCAT(N'k', n % 40), CAST(n % 40 AS VARBINARY(20)), CONCAT(N'k', n % 40)
        FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects) AS v;
        GO
        """;

    public static string Body(string statement) => Declarations + " " + statement;

    public static string ProcedureText(string procedure, string statement) =>
        $"CREATE PROCEDURE dbo.{procedure} AS BEGIN {Body(statement)} END";

    protected override string Script => Ddl + "\n"
        + string.Concat(LargeObjectAndCollationSeekEngineAgreementTests.Cases.Select(c => ProcedureText(c.Procedure, c.Statement) + "\nGO\n"));
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.VerdictRangeSeekRuleId)]
[Trait("Rule", FindingRuleIds.VerdictScanForcedRuleId)]
public sealed class LargeObjectAndCollationSeekEngineAgreementTests(LargeObjectAndCollationSeekFixture fixture) : IClassFixture<LargeObjectAndCollationSeekFixture>
{
    internal sealed record SeekCase(string Name, string Column, string Statement, Verdict Verdict, bool MismatchedTypeRange, bool Seeks = true)
    {
        public string Procedure => "Case_" + Name;
    }

    private const string Select = "SELECT Id FROM dbo.Lob WHERE ";

    internal static readonly SeekCase[] Cases =
    [
        new("NvarcharEqVarcharMax", "Nv", Select + "Nv = @vm;", Verdict.RangeSeek, true),
        new("CharEqVarcharMax", "C", Select + "C = @vm;", Verdict.RangeSeek, true),
        new("NcharEqNvarcharMax", "Nc", Select + "Nc = @nm;", Verdict.RangeSeek, true),
        new("VarbinaryEqVarbinaryMax", "B", Select + "B = @bm;", Verdict.RangeSeek, true),
        new("NvarcharEqNvarcharMax", "Nv", Select + "Nv = @nm;", Verdict.RangeSeek, true),
        new("ReversedNvarcharEqVarcharMax", "Nv", Select + "@vm = Nv;", Verdict.RangeSeek, true),
        new("NvarcharEqNvarcharBounded", "Nv", Select + "Nv = @n20;", Verdict.SeekPreserved, false),
        new("NvarcharEqValueUnderCaseSensitiveCollation", "Nv", Select + "Nv = @n20 COLLATE Latin1_General_CS_AS;", Verdict.SeekPreserved, false),
        new("NvarcharEqValueUnderBinary2Collation", "Nv", Select + "Nv = @n20 COLLATE Latin1_General_BIN2;", Verdict.ScanForced, false, Seeks: false),
        new("NvarcharCiAsEqValueUnderCiAiCollation", "Nv2", Select + "Nv2 = @n20 COLLATE Latin1_General_CI_AI;", Verdict.ScanForced, false, Seeks: false),
        new("NvarcharCiAsEqValueUnderCaseSensitiveCollation", "Nv2", Select + "Nv2 = @n20 COLLATE Latin1_General_CS_AS;", Verdict.ScanForced, false, Seeks: false),
        new("VarcharCiAiEqValueUnderCaseSensitiveCollation", "V", Select + "V = @v20 COLLATE Latin1_General_CS_AS;", Verdict.ScanForced, false, Seeks: false),
    ];

    public static TheoryData<string> CaseNames()
    {
        var data = new TheoryData<string>();
        foreach (var seekCase in Cases)
        {
            data.Add(seekCase.Name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerVerdictMatchesTheEnginePlanOnBothServers(string name)
    {
        var seekCase = Cases.Single(c => c.Name == name);
        Assert.NotEmpty(fixture.Servers);

        var extracted = ExtractFindings(seekCase.Procedure, seekCase.Statement, seekCase.Column);
        Assert.NotEmpty(extracted);
        Assert.All(extracted, f => Assert.Equal(seekCase.Verdict, f.Verdict));

        foreach (var server in fixture.Servers)
        {
            var planXml = await new PlanXmlCapture(server.Options).CaptureAsync(server.Database, LargeObjectAndCollationSeekFixture.Body(seekCase.Statement));
            var document = XDocument.Parse(planXml);

            var seeks = ShowPlan.PhysicalOpsOnTable(document, "Lob").Any(op => op.EndsWith("Seek", StringComparison.Ordinal));
            Assert.True(seekCase.Seeks == seeks, $"{name} on {server.Label}: seek on Lob was {seeks}.");
            Assert.True(
                seekCase.MismatchedTypeRange == planXml.Contains("GetRangeWithMismatchedTypes", StringComparison.Ordinal),
                $"{name} on {server.Label}: GetRangeWithMismatchedTypes presence differs.");

            var reported = server.Report.Find<TypedPredicateFinding>("TypedPredicateExtractor")
                .Where(f => ScannedDatabaseFixture.NamesProcedure(f.SourcePath, seekCase.Procedure) && IsLobColumn(f, seekCase.Column))
                .ToList();
            if (seekCase.Verdict == Verdict.SeekPreserved)
            {
                Assert.Empty(reported);
            }
            else
            {
                Assert.NotEmpty(reported);
                Assert.All(reported, f => Assert.Equal(seekCase.Verdict, f.Verdict));
            }
        }
    }

    private static bool IsLobColumn(TypedPredicateFinding finding, string column) =>
        string.Equals(finding.Column.ColumnName, column, StringComparison.OrdinalIgnoreCase)
        && finding.Column.TableQualifiedName.EndsWith("Lob", StringComparison.OrdinalIgnoreCase);

    private static List<TypedPredicateFinding> ExtractFindings(string procedure, string statement, string column)
    {
        var ddl = SqlScriptParser.ParseText("ddl.sql", LargeObjectAndCollationSeekFixture.Ddl);
        var module = SqlScriptParser.ParseText(procedure, LargeObjectAndCollationSeekFixture.ProcedureText(procedure, statement));
        Assert.False(ddl.HasErrors || module.HasErrors);
        var catalog = CatalogBuilder.Build([ddl, module]);
        var lineage = LineageResolver.Resolve(catalog, [ddl, module]);
        return [.. TypedPredicateExtractor.Extract(module, catalog, lineage).TypedFindings.Where(f => IsLobColumn(f, column))];
    }
}
