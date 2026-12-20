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

public sealed class DecimalApproximateSeekFixture : ScannedDatabaseFixture
{
    private const string Declarations = "DECLARE @f float = 5, @f2 float = 7, @r real = 5, @r2 real = 7, @f24 float(24) = 5, @f25 float(25) = 5, @b bigint = 5, @b2 bigint = 7;";

    internal const string Ddl = """
        CREATE TABLE dbo.Probe (
            Id INT NOT NULL PRIMARY KEY,
            I INT NOT NULL,
            D7 DECIMAL(7,0) NOT NULL,
            D8 DECIMAL(8,0) NOT NULL,
            D15 DECIMAL(15,0) NOT NULL,
            D16 DECIMAL(16,0) NOT NULL,
            D10S2 DECIMAL(10,2) NOT NULL,
            Bi BIGINT NOT NULL);
        GO
        CREATE INDEX IX_Probe_I ON dbo.Probe(I);
        CREATE INDEX IX_Probe_D7 ON dbo.Probe(D7);
        CREATE INDEX IX_Probe_D8 ON dbo.Probe(D8);
        CREATE INDEX IX_Probe_D15 ON dbo.Probe(D15);
        CREATE INDEX IX_Probe_D16 ON dbo.Probe(D16);
        CREATE INDEX IX_Probe_D10S2 ON dbo.Probe(D10S2);
        CREATE INDEX IX_Probe_Bi ON dbo.Probe(Bi);
        GO
        CREATE TABLE dbo.Approx (Id INT NOT NULL PRIMARY KEY, F FLOAT NOT NULL, R REAL NOT NULL);
        GO
        INSERT INTO dbo.Approx (Id, F, R) VALUES (1, 5, 5), (2, 7, 7), (3, 9, 9);
        GO
        INSERT INTO dbo.Probe (Id, I, D7, D8, D15, D16, D10S2, Bi)
        SELECT TOP (600) n, n % 40, n % 40, n % 40, n % 40, n % 40, n % 40, n % 40
        FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects) AS v;
        GO
        """;

    public static string Body(string statement) => Declarations + " " + statement;

    public static string ProcedureText(string procedure, string statement) =>
        $"CREATE PROCEDURE dbo.{procedure} AS BEGIN {Body(statement)} END";

    protected override string Script => Ddl + "\n"
        + string.Concat(DecimalApproximateSeekEngineAgreementTests.Cases.Select(c => ProcedureText(c.Procedure, c.Statement) + "\nGO\n"))
        + string.Concat(DecimalApproximateSeekEngineAgreementTests.ConvertingOperatorCases.Select(c => ProcedureText(c.Procedure, c.Statement) + "\nGO\n"));
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.VerdictRangeSeekRuleId)]
public sealed class DecimalApproximateSeekEngineAgreementTests(DecimalApproximateSeekFixture fixture) : IClassFixture<DecimalApproximateSeekFixture>
{
    internal sealed record SeekCase(string Name, string Column, string Statement, Verdict Verdict, bool ColumnConverts, bool Seeks = true, bool Equality = false)
    {
        public string Procedure => "Case_" + Name;
    }

    internal sealed record OperatorCase(string Name, string Column, string Statement, bool Modeled)
    {
        public string Procedure => "Case_" + Name;
    }

    private const string FloatD15 = "SELECT D15 FROM dbo.Probe WHERE ";

    private const string FloatD16 = "SELECT D16 FROM dbo.Probe WHERE ";

    internal static readonly SeekCase[] Cases =
    [
        new("EqFloatD15", "D15", FloatD15 + "D15 = @f;", Verdict.SeekPreserved, false, Equality: true),
        new("EqFloatD16", "D16", FloatD16 + "D16 = @f;", Verdict.RangeSeek, true, Equality: true),
        new("EqFloatD10S2", "D10S2", "SELECT D10S2 FROM dbo.Probe WHERE D10S2 = @f;", Verdict.RangeSeek, true, Equality: true),
        new("EqFloatBigint", "Bi", "SELECT Bi FROM dbo.Probe WHERE Bi = @f;", Verdict.RangeSeek, true, Equality: true),
        new("EqRealD7", "D7", "SELECT D7 FROM dbo.Probe WHERE D7 = @r;", Verdict.SeekPreserved, false, Equality: true),
        new("EqRealD8", "D8", "SELECT D8 FROM dbo.Probe WHERE D8 = @r;", Verdict.RangeSeek, true, Equality: true),
        new("EqFloat24D7", "D7", "SELECT D7 FROM dbo.Probe WHERE D7 = @f24;", Verdict.SeekPreserved, false, Equality: true),
        new("EqFloat24D8", "D8", "SELECT D8 FROM dbo.Probe WHERE D8 = @f24;", Verdict.RangeSeek, true, Equality: true),
        new("EqFloat25D15", "D15", FloatD15 + "D15 = @f25;", Verdict.SeekPreserved, false, Equality: true),
        new("EqFloat25D16", "D16", FloatD16 + "D16 = @f25;", Verdict.RangeSeek, true, Equality: true),
        new("ReversedFloatD15", "D15", FloatD15 + "@f = D15;", Verdict.SeekPreserved, false, Equality: true),
        new("ReversedFloatD16", "D16", FloatD16 + "@f = D16;", Verdict.RangeSeek, true, Equality: true),
        new("ReversedRealD7", "D7", "SELECT D7 FROM dbo.Probe WHERE @r = D7;", Verdict.SeekPreserved, false, Equality: true),
        new("ReversedRealD8", "D8", "SELECT D8 FROM dbo.Probe WHERE @r = D8;", Verdict.RangeSeek, true, Equality: true),
        new("LiteralFloatD15", "D15", FloatD15 + "D15 = 5e0;", Verdict.SeekPreserved, false, Equality: true),
        new("LiteralFloatD16", "D16", FloatD16 + "D16 = 5e0;", Verdict.RangeSeek, true, Equality: true),
        new("LessThanFloatD15", "D15", FloatD15 + "D15 < @f;", Verdict.RangeSeek, false),
        new("LessThanFloatD16", "D16", FloatD16 + "D16 < @f;", Verdict.RangeSeek, true),
        new("GreaterThanFloatD15", "D15", FloatD15 + "D15 > @f;", Verdict.RangeSeek, false),
        new("GreaterThanFloatD16", "D16", FloatD16 + "D16 > @f;", Verdict.RangeSeek, true),
        new("LessEqualFloatD15", "D15", FloatD15 + "D15 <= @f;", Verdict.RangeSeek, false),
        new("LessEqualFloatD16", "D16", FloatD16 + "D16 <= @f;", Verdict.RangeSeek, true),
        new("ReversedGreaterThanFloatD15", "D15", FloatD15 + "@f > D15;", Verdict.RangeSeek, false),
        new("ReversedGreaterThanFloatD16", "D16", FloatD16 + "@f > D16;", Verdict.RangeSeek, true),
        new("GreaterEqualRealD7", "D7", "SELECT D7 FROM dbo.Probe WHERE D7 >= @r;", Verdict.RangeSeek, false),
        new("GreaterEqualRealD8", "D8", "SELECT D8 FROM dbo.Probe WHERE D8 >= @r;", Verdict.RangeSeek, true),
        new("NotLessFloatD15", "D15", FloatD15 + "D15 !< @f;", Verdict.RangeSeek, false),
        new("NotLessFloatD16", "D16", FloatD16 + "D16 !< @f;", Verdict.RangeSeek, true),
        new("NotGreaterFloatD15", "D15", FloatD15 + "D15 !> @f;", Verdict.RangeSeek, false),
        new("NotGreaterFloatD16", "D16", FloatD16 + "D16 !> @f;", Verdict.RangeSeek, true),
        new("NotEqualFloatD15", "D15", FloatD15 + "D15 <> @f;", Verdict.SeekPreserved, false),
        new("NotEqualFloatD16", "D16", FloatD16 + "D16 <> @f;", Verdict.RangeSeek, true),
        new("BangNotEqualFloatD15", "D15", FloatD15 + "D15 != @f;", Verdict.SeekPreserved, false),
        new("BangNotEqualFloatD16", "D16", FloatD16 + "D16 != @f;", Verdict.RangeSeek, true),
        new("NegatedEqualFloatD15", "D15", FloatD15 + "NOT (D15 = @f);", Verdict.SeekPreserved, false),
        new("NegatedEqualFloatD16", "D16", FloatD16 + "NOT (D16 = @f);", Verdict.RangeSeek, true),
        new("BetweenFloatD15", "D15", FloatD15 + "D15 BETWEEN @f AND @f2;", Verdict.RangeSeek, false),
        new("BetweenFloatD16", "D16", FloatD16 + "D16 BETWEEN @f AND @f2;", Verdict.RangeSeek, true),
        new("NotBetweenFloatD15", "D15", FloatD15 + "D15 NOT BETWEEN @f AND @f2;", Verdict.RangeSeek, false),
        new("NotBetweenFloatD16", "D16", FloatD16 + "D16 NOT BETWEEN @f AND @f2;", Verdict.RangeSeek, true),
        new("InListFloatD15", "D15", FloatD15 + "D15 IN (@f, @f2);", Verdict.SeekPreserved, false),
        new("InListFloatD16", "D16", FloatD16 + "D16 IN (@f, @f2);", Verdict.RangeSeek, true),
        new("JoinFloatColumnD15", "D15", "SELECT p.D15 FROM dbo.Approx a JOIN dbo.Probe p ON p.D15 = a.F OPTION (LOOP JOIN);", Verdict.SeekPreserved, false, Equality: true),
        new("JoinFloatColumnD16", "D16", "SELECT p.D16 FROM dbo.Approx a JOIN dbo.Probe p ON p.D16 = a.F OPTION (LOOP JOIN);", Verdict.RangeSeek, true, Equality: true),
        new("JoinReversedFloatColumnD15", "D15", "SELECT p.D15 FROM dbo.Approx a JOIN dbo.Probe p ON a.F = p.D15 OPTION (LOOP JOIN);", Verdict.SeekPreserved, false, Equality: true),
        new("JoinRealColumnD7", "D7", "SELECT p.D7 FROM dbo.Approx a JOIN dbo.Probe p ON p.D7 = a.R OPTION (LOOP JOIN);", Verdict.SeekPreserved, false, Equality: true),
        new("JoinRealColumnD8", "D8", "SELECT p.D8 FROM dbo.Approx a JOIN dbo.Probe p ON p.D8 = a.R OPTION (LOOP JOIN);", Verdict.RangeSeek, true, Equality: true),
        new("InSubqueryFloatD15", "D15", FloatD15 + "D15 IN (SELECT F FROM dbo.Approx);", Verdict.SeekPreserved, false, Equality: true),
        new("InSubqueryFloatD16", "D16", FloatD16 + "D16 IN (SELECT F FROM dbo.Approx);", Verdict.RangeSeek, true, Equality: true),
        new("LikeFloatD15", "D15", FloatD15 + "D15 LIKE @f;", Verdict.ScanForced, true, Seeks: false),
        new("EqFloatInt", "I", "SELECT I FROM dbo.Probe WHERE I = @f;", Verdict.SeekPreserved, false, Equality: true),
        new("NotEqualFloatInt", "I", "SELECT I FROM dbo.Probe WHERE I <> @f;", Verdict.SeekPreserved, false),
        new("EqBigintInt", "I", "SELECT I FROM dbo.Probe WHERE I = @b;", Verdict.SeekPreserved, false, Equality: true),
        new("InListBigintInt", "I", "SELECT I FROM dbo.Probe WHERE I IN (@b, @b2);", Verdict.SeekPreserved, false),
        new("NotInListBigintInt", "I", "SELECT I FROM dbo.Probe WHERE I NOT IN (@b, @b2);", Verdict.SeekPreserved, false),
    ];

    internal static readonly OperatorCase[] ConvertingOperatorCases =
    [
        new("NotInListFloatD15", "D15", FloatD15 + "D15 NOT IN (@f, @f2);", Modeled: true),
        new("NegatedInListFloatD15", "D15", FloatD15 + "NOT (D15 IN (@f, @f2));", Modeled: true),
        new("NotInListFloatInt", "I", "SELECT I FROM dbo.Probe WHERE I NOT IN (@f, @f2);", Modeled: true),
        new("NotInSubqueryFloatD15", "D15", FloatD15 + "D15 NOT IN (SELECT F FROM dbo.Approx);", Modeled: false),
        new("IsDistinctFromFloatD15", "D15", FloatD15 + "D15 IS DISTINCT FROM @f;", Modeled: false),
        new("GreaterThanAnySubqueryFloatD15", "D15", FloatD15 + "D15 > ANY (SELECT F FROM dbo.Approx);", Modeled: false),
        new("NotEqualAllSubqueryFloatD15", "D15", FloatD15 + "D15 <> ALL (SELECT F FROM dbo.Approx);", Modeled: false),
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

    public static TheoryData<string> ConvertingOperatorNames()
    {
        var data = new TheoryData<string>();
        foreach (var operatorCase in ConvertingOperatorCases)
        {
            data.Add(operatorCase.Name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerVerdictMatchesWhetherTheEngineConvertsTheColumnOnBothServers(string name)
    {
        var seekCase = Cases.Single(c => c.Name == name);
        Assert.NotEmpty(fixture.Servers);

        var extracted = ExtractFindings(seekCase.Procedure, seekCase.Statement, seekCase.Column);
        Assert.NotEmpty(extracted);
        Assert.All(extracted, f => Assert.Equal(seekCase.Verdict, f.Verdict));

        foreach (var server in fixture.Servers)
        {
            var plan = await PlanAsync(server, seekCase.Statement);
            var converted = ColumnConverted(plan.Xml, seekCase.Column);
            Assert.True(seekCase.ColumnConverts == converted, $"{name} on {server.Label}: the engine {(converted ? "converts" : "does not convert")} {seekCase.Column}.");

            var seeks = ShowPlan.PhysicalOpsOnTable(plan.Document, "Probe").Any(op => op.EndsWith("Seek", StringComparison.Ordinal));
            Assert.True(seekCase.Seeks == seeks, $"{name} on {server.Label}: seek on Probe was {seeks}.");

            if (seekCase.Equality)
            {
                Assert.Equal(seekCase.ColumnConverts, plan.Xml.Contains("GetRangeThroughConvert", StringComparison.Ordinal));
            }

            var reported = ReportedFindings(server, seekCase.Procedure, seekCase.Column);
            if (seekCase.Verdict == Verdict.SeekPreserved)
            {
                Assert.Empty(reported);
            }
            else
            {
                Assert.NotEmpty(reported);
                Assert.All(reported, f => Assert.Equal(seekCase.Verdict, f.Verdict));
            }

            var published = ScannedDatabaseFixture.PublishedLocations(server.Report, id => id == FindingRuleIds.VerdictRangeSeekRuleId);
            Assert.Equal(seekCase.Verdict == Verdict.RangeSeek, published.Any(p => ScannedDatabaseFixture.NamesProcedure(p, seekCase.Procedure)));
        }
    }

    [Theory]
    [InlineData("=", "D15 = @f")]
    [InlineData("<", "D15 < @f")]
    [InlineData(">", "D15 > @f")]
    [InlineData("<=", "D15 <= @f")]
    [InlineData(">=", "D15 >= @f")]
    [InlineData("<>", "D15 <> @f")]
    [InlineData("<>", "D15 != @f")]
    [InlineData("<>", "NOT (D15 = @f)")]
    [InlineData("!<", "D15 !< @f")]
    [InlineData("!>", "D15 !> @f")]
    [InlineData("IN", "D15 IN (@f, @f2)")]
    [InlineData(">=", "D15 BETWEEN @f AND @f2")]
    [InlineData("<=", "D15 NOT BETWEEN @f AND @f2")]
    public async Task EveryExemptOperatorSeeksTheColumnWithoutConvertingItAndOnlyAScanEvaluatesTheConversionOnBothServers(string operatorText, string predicate)
    {
        var rangeOperator = operatorText is "<" or ">" or "<=" or ">=" or "!<" or "!>";
        Assert.Equal(rangeOperator ? Verdict.RangeSeek : Verdict.SeekPreserved, VerdictClassifier.Classify(new SqlType(SqlTypeCategory.Decimal, Precision: 15, Scale: 0), new SqlType(SqlTypeCategory.Float), operatorText: operatorText));
        Assert.NotEmpty(fixture.Servers);

        foreach (var server in fixture.Servers)
        {
            foreach (var statement in new[] { $"SELECT D15 FROM dbo.Probe WHERE {predicate};", $"SELECT D7 FROM dbo.Probe WITH (FORCESEEK) WHERE {predicate};" })
            {
                var plan = await PlanAsync(server, statement);
                Assert.False(ColumnConverted(plan.Xml, "D15"), $"{statement} on {server.Label}: the seek plan converts D15.");
                Assert.Contains(ShowPlan.PhysicalOpsOnTable(plan.Document, "Probe"), op => op.EndsWith("Seek", StringComparison.Ordinal));
            }

            if (rangeOperator)
            {
                Assert.Contains("GetRange", (await PlanAsync(server, $"SELECT D15 FROM dbo.Probe WHERE {predicate};")).Xml, StringComparison.Ordinal);
            }

            var scan = await PlanAsync(server, $"SELECT D15 FROM dbo.Probe WITH (FORCESCAN) WHERE {predicate};");
            Assert.True(ColumnConverted(scan.Xml, "D15"), $"{predicate} on {server.Label}: the forced scan does not evaluate a conversion of D15.");
        }
    }

    [Theory]
    [MemberData(nameof(ConvertingOperatorNames))]
    public async Task AnOperatorWhoseResidualConvertsTheColumnIsNeverCalledSeekPreservedOnBothServers(string name)
    {
        var operatorCase = ConvertingOperatorCases.Single(c => c.Name == name);
        Assert.NotEmpty(fixture.Servers);

        var extracted = ExtractFindings(operatorCase.Procedure, operatorCase.Statement, operatorCase.Column);
        Assert.Equal(operatorCase.Modeled, extracted.Count > 0);
        Assert.All(extracted, f => Assert.NotEqual(Verdict.SeekPreserved, f.Verdict));

        foreach (var server in fixture.Servers)
        {
            var plan = await PlanAsync(server, operatorCase.Statement);
            Assert.True(ColumnConverted(plan.Xml, operatorCase.Column), $"{name} on {server.Label}: the engine does not convert {operatorCase.Column}.");
            Assert.All(ReportedFindings(server, operatorCase.Procedure, operatorCase.Column), f => Assert.NotEqual(Verdict.SeekPreserved, f.Verdict));
        }
    }

    private static async Task<(string Xml, XDocument Document)> PlanAsync(ScannedServer server, string statement)
    {
        var planXml = await new PlanXmlCapture(server.Options).CaptureAsync(server.Database, DecimalApproximateSeekFixture.Body(statement));
        return (planXml, XDocument.Parse(planXml));
    }

    private static bool ColumnConverted(string planXml, string column) =>
        ConvertImplicitDetector.FindColumnConversions(planXml)
            .Any(c => string.Equals(c.Table, "Probe", StringComparison.OrdinalIgnoreCase) && string.Equals(c.Column, column, StringComparison.OrdinalIgnoreCase));

    private static List<TypedPredicateFinding> ReportedFindings(ScannedServer server, string procedure, string column) =>
        [.. server.Report.Find<TypedPredicateFinding>("TypedPredicateExtractor")
            .Where(f => ScannedDatabaseFixture.NamesProcedure(f.SourcePath, procedure) && IsProbeColumn(f, column))];

    private static bool IsProbeColumn(TypedPredicateFinding finding, string column) =>
        string.Equals(finding.Column.ColumnName, column, StringComparison.OrdinalIgnoreCase)
        && finding.Column.TableQualifiedName.EndsWith("Probe", StringComparison.OrdinalIgnoreCase);

    private static List<TypedPredicateFinding> ExtractFindings(string procedure, string statement, string column)
    {
        var ddl = SqlScriptParser.ParseText("ddl.sql", DecimalApproximateSeekFixture.Ddl);
        var module = SqlScriptParser.ParseText(procedure, DecimalApproximateSeekFixture.ProcedureText(procedure, statement));
        Assert.False(ddl.HasErrors || module.HasErrors);
        var catalog = CatalogBuilder.Build([ddl, module]);
        var lineage = LineageResolver.Resolve(catalog, [ddl, module]);
        return [.. TypedPredicateExtractor.Extract(module, catalog, lineage).TypedFindings.Where(f => IsProbeColumn(f, column))];
    }
}
