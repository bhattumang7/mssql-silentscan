using Microsoft.Data.SqlClient;

namespace SilentScan.Tests.Predicates;

public sealed class ContradictionWrappedOperandFixture : ScannedDatabaseFixture
{
    protected override string Script =>
        "CREATE TABLE dbo.Probe (i INT NOT NULL, d DECIMAL(5,2) NOT NULL, s VARCHAR(30) COLLATE Latin1_General_BIN2 NOT NULL, "
        + "c VARCHAR(30) COLLATE Latin1_General_CI_AS NOT NULL, t VARCHAR(30) COLLATE Latin1_General_BIN2 NOT NULL, dt DATETIME NOT NULL, f FLOAT NOT NULL, "
        + "q VARCHAR(30) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL DEFAULT CHAR(223), "
        + "w DECIMAL(38,31) NOT NULL DEFAULT 1.0000000000000000000000000000005, r REAL NOT NULL DEFAULT 0.1, "
        + "nc AS CHECKSUM(NEWID(), i), dc AS i * 2);\n"
        + "CREATE INDEX IX_Probe_i ON dbo.Probe (i);\nCREATE INDEX IX_Probe_d ON dbo.Probe (d);\nCREATE INDEX IX_Probe_t ON dbo.Probe (t);\n"
        + "CREATE TABLE dbo.One (k INT NOT NULL);\nINSERT INTO dbo.One (k) VALUES (1);\n"
        + "INSERT INTO dbo.Probe (i, d, s, c, t, dt, f) SELECT TOP (2000) 16777217, 0.10, '1', '1.54', 'a', '19000102', 0.1 FROM sys.all_columns;\n"
        + "INSERT INTO dbo.Probe (i, d, s, c, t, dt, f) VALUES (16777217, 0.10, '1', '1.54', 'a', '19000102', 1.54);\nGO\n"
        + "CREATE VIEW dbo.ProbeView AS SELECT CHECKSUM(NEWID(), i) AS vn, CAST(d AS FLOAT) AS vf, RTRIM(c) AS vc, d * 1e0 AS ve, i + 0 AS vi FROM dbo.Probe;\nGO\n"
        + string.Concat(ContradictionWrappedOperandEngineAgreementTests.Cases.Select(c =>
            $"CREATE PROCEDURE dbo.{c.Procedure} AS BEGIN SET NOCOUNT ON; DECLARE @whole INT = 1; DECLARE @approximate FLOAT = 1; DECLARE @single REAL = 1; "
            + $"{c.Prefix}SELECT COUNT(*) FROM {c.From} a INNER JOIN dbo.One o ON o.k = 1 AND {c.Predicate}; END\nGO\n"));
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.CartesianJoinAlwaysFalseInnerJoinPredicateRuleId)]
public sealed class ContradictionWrappedOperandEngineAgreementTests(ContradictionWrappedOperandFixture fixture)
    : IClassFixture<ContradictionWrappedOperandFixture>
{
    private const int RepeatsForVaryingValues = 100;

    internal sealed record WrapperCase(
        string Name, string Predicate, bool Empty, bool? Reported = null, string From = "dbo.Probe", string Prefix = "")
    {
        public string Procedure => "Case_" + Name;

        public bool ExpectReported => Reported ?? Empty;
    }

    internal static readonly WrapperCase[] Cases =
    [
        new("CastFloat", "CAST(a.d AS FLOAT) = 0.1 AND CAST(a.d AS FLOAT) = 0.10000000000000001", false),
        new("ConvertFloat", "CONVERT(FLOAT, a.d) = 0.1 AND CONVERT(FLOAT, a.d) = 0.10000000000000001", false),
        new("CastReal", "CAST(a.i AS REAL) = 16777216 AND CAST(a.i AS REAL) = 16777217", false),
        new("FloatLiteralProduct", "a.d * 1e0 = 0.1 AND a.d * 1e0 = 0.10000000000000001", false),
        new("FloatVariableProduct", "a.d * @approximate = 0.1 AND a.d * @approximate = 0.10000000000000001", false),
        new("RealVariableProduct", "a.i * @single = 16777216 AND a.i * @single = 16777217", false),
        new("SquareRoot", "SQRT(a.i) = 4096.000122070311 AND SQRT(a.i) = 4096.000122070311000000001", false),
        new("AbsoluteOfFloat", "ABS(CAST(a.d AS FLOAT)) = 0.1 AND ABS(CAST(a.d AS FLOAT)) = 0.10000000000000001", false),
        new("RoundedFloat", "ROUND(CAST(a.d AS FLOAT), 1) = 0.1 AND ROUND(CAST(a.d AS FLOAT), 1) = 0.10000000000000001", false),
        new("FloatBetween", "a.f BETWEEN 0.10000000000000001 AND 0.1", false),
        new("CastFloatBetween", "CAST(a.d AS FLOAT) BETWEEN 0.10000000000000001 AND 0.1", false),
        new("TwoColumnFloatBetween", "a.d + a.i * 1e0 BETWEEN 16777217.10000000000000001 AND 16777217.1", false),
        new("VarcharDecimals", "a.c = 1.5 AND a.c = 1.54", false),
        new("TrimmedVarcharDecimals", "RTRIM(a.c) = 1.5 AND RTRIM(a.c) = 1.54", false),
        new("VarcharBetween", "a.c BETWEEN 1.54 AND 1.5", false),
        new("FloatAsTextBetween", "CAST(a.f AS VARCHAR(30)) BETWEEN 1.54 AND 1.5", false),
        new("DateTimeDecimals","a.dt = 1 AND a.dt = 1.00000001", false),
        new("DateTimeBetween", "a.dt BETWEEN 1.00000001 AND 1", false),
        new("CastDateTime", "CAST(a.d AS DATETIME) = 0.1 AND CAST(a.d AS DATETIME) = 0.100000001", false),
        new("CastToInt", "CAST(a.s AS INT) = '1' AND CAST(a.s AS INT) = '01'", false),
        new("LengthAsText", "LEN(a.s) = '1' AND LEN(a.s) = '01'", false),
        new("PlusNumber", "a.s + 0 = '1' AND a.s + 0 = '01'", false),
        new("ConvertStringToFloat", "CONVERT(FLOAT, a.s) = '1' AND CONVERT(FLOAT, a.s) = '1.0'", false),
        new("CollatedBinaryColumn", "a.t COLLATE Latin1_General_CI_AS = 'a' AND a.t COLLATE Latin1_General_CI_AS = 'A'", false),
        new("CollatedBesidePlain", "a.t = 'a' AND a.t COLLATE Latin1_General_CI_AS = 'A'", false),
        new("CollatedFunction", "UPPER(a.t) COLLATE Latin1_General_CI_AS = 'a' AND UPPER(a.t) COLLATE Latin1_General_CI_AS = 'A'", false),
        new("NewIdChecksum", "CHECKSUM(NEWID(), a.i) > 0 AND CHECKSUM(NEWID(), a.i) < 0", false),
        new("NewIdBinaryChecksum", "BINARY_CHECKSUM(a.i, NEWID()) > 0 AND BINARY_CHECKSUM(a.i, NEWID()) < 0", false),
        new("NewIdBetween", "CHECKSUM(NEWID(), a.i) BETWEEN 1 AND -1", false),
        new("RandomBytes", "a.i + CAST(CRYPT_GEN_RANDOM(1) AS INT) > 16777400 AND a.i + CAST(CRYPT_GEN_RANDOM(1) AS INT) < 16777300", false),
        new("UnseededRandom", "a.i + RAND() > 16777217.5 AND a.i + RAND() < 16777217.5", false),
        new("Absolute", "ABS(a.i) > 100 AND ABS(a.i) < 50", true),
        new("Product", "a.i * 2 > 100 AND a.i * 2 < 50", true),
        new("CastFloatApart", "CAST(a.d AS FLOAT) = 0.1 AND CAST(a.d AS FLOAT) = 0.2", true),
        new("CastToIntApart", "CAST(a.d AS INT) = 1 AND CAST(a.d AS INT) = 2", true),
        new("BareDecimal", "a.d = 0.1 AND a.d = 0.10000000000000001", true),
        new("Checksum", "CHECKSUM(a.i) = 1 AND CHECKSUM(a.i) = 2", true),
        new("UpperBinary", "UPPER(a.t) = 'a' AND UPPER(a.t) = 'A'", true),
        new("TrimBinary", "RTRIM(a.t) = 'b' AND RTRIM(a.t) = 'c'", true),
        new("ConvertToString", "CONVERT(VARCHAR(10), a.t) = 'b' AND CONVERT(VARCHAR(10), a.t) = 'c'", true),
        new("Concatenation", "a.t + 'x' = 'bx' AND a.t + 'x' = 'cx'", true),
        new("BareBinary", "a.t = 'b' AND a.t = 'c'", true),
        new("CollatedSameLiteral", "a.c COLLATE Latin1_General_BIN2 = 'b' AND a.c COLLATE Latin1_General_BIN2 <> 'b'", true),
        new("LengthRange", "LEN(a.t) > 10 AND LEN(a.t) < 5", true),
        new("StringAgainstIntegers", "a.s = 1 AND a.s = 2", true),
        new("TrimmedStringAgainstIntegers", "RTRIM(a.s) = 1 AND RTRIM(a.s) = 2", true),
        new("DateTimeIntegers", "a.dt = 1 AND a.dt = 2", true),
        new("DecimalBetween", "a.d BETWEEN 2 AND 1", true),
        new("CastFloatBetweenApart", "CAST(a.d AS FLOAT) BETWEEN 2 AND 1", true),
        new("TwoColumnBetween", "a.d + a.i BETWEEN 2 AND 1", true),
        new("SquareRootRange", "SQRT(a.i) > 100000 AND SQRT(a.i) < 50", true),
        new("IntegerVariable", "a.i + @whole > 100 AND a.i + @whole < 50", true),
        new("CastFloatBarelyApart", "CAST(a.d AS FLOAT) = 0.1 AND CAST(a.d AS FLOAT) = 0.1000000001", true),
        new("StringDecimalsApart", "a.c = 2.5 AND a.c = 3.5", true),
        new("FloatColumnApart", "a.f = 0.1 AND a.f = 0.2", true),
        new("FloatColumnRange", "a.f > 5 AND a.f < 1", true),
        new("FloatColumnSameDouble", "a.f = 0.1 AND a.f = 0.10000000000000001", false),
        new("RealColumnApart", "a.r = 0.1 AND a.r = 0.2", true),
        new("RealColumnSameSingle", "a.r = 0.1 AND a.r = 0.1000000001", false),
        new("DateTimeDecimalsApart", "a.dt = 1.5 AND a.dt = 2.5", true),
        new("CastDateTimeApart", "CAST(a.d AS DATETIME) = 1 AND CAST(a.d AS DATETIME) = 2.5", true),
        new("CastVarcharDecimalsApart", "CAST(a.i AS VARCHAR(30)) = 1.5 AND CAST(a.i AS VARCHAR(30)) = 3.5", true),
        new("TrimmedStringDecimalsApart", "RTRIM(a.c) = 2.5 AND RTRIM(a.c) = 3.5", true),
        new("StringRoundingOverlap", "a.c >= 1.54 AND a.c <= 1.5", false),
        new("DateTimeRoundingOverlap", "a.dt >= 1.00000001 AND a.dt <= 0.99999999", false),
        new("NationalEqualNarrowDifferent", "a.q = N'ss' AND a.q <> 'ss'", false),
        new("NationalSameBinary", "a.t = N'a' AND a.t <> N'a'", true),
        new("NarrowSameLiteral", "a.t = 'a' AND a.t <> 'a'", true),
        new("NarrowNonAsciiOutsideCodePage", "a.t = 'ā' AND a.t = 'a'", false),
        new("NationalNonAsciiApart", "a.t = N'ā' AND a.t = N'a'", true),
        new("ComputedNewId", "a.nc > 0 AND a.nc < 0", true),
        new("ComputedApart", "a.dc = 1 AND a.dc = 2", true),
        new("ViewNewId", "a.vn > 0 AND a.vn < 0", true, From: "dbo.ProbeView"),
        new("ViewFloatSameDouble", "a.vf = 0.1 AND a.vf = 0.10000000000000001", false, From: "dbo.ProbeView"),
        new("ViewFloatProductSameDouble", "a.ve = 0.1 AND a.ve = 0.10000000000000001", false, From: "dbo.ProbeView"),
        new("ViewStringRounding", "a.vc = 1.5 AND a.vc = 1.54", false, From: "dbo.ProbeView"),
        new("ViewFloatApart", "a.vf = 0.1 AND a.vf = 0.2", true, From: "dbo.ProbeView"),
        new("ViewStringApart", "a.vc = 2.5 AND a.vc = 3.5", true, From: "dbo.ProbeView"),
        new("ViewIntApart", "a.vi = 1 AND a.vi = 2", true, From: "dbo.ProbeView"),
        new("DerivedFloatSameDouble", "a.vf = 0.1 AND a.vf = 0.10000000000000001", false, From: "(SELECT CAST(d AS FLOAT) AS vf FROM dbo.Probe)"),
        new("CteFloatSameDouble", "a.vf = 0.1 AND a.vf = 0.10000000000000001", false, From: "z", Prefix: "WITH z AS (SELECT CAST(d AS FLOAT) AS vf FROM dbo.Probe) "),
        new("SeededRandom", "a.i + RAND(7) > 16777300 AND a.i + RAND(7) < 16777200", true),
        new("BeyondScannerPrecision", "a.w > 1.0000000000000000000000000000001 AND a.w < 1.0000000000000000000000000000009", false),
    ];

    public static TheoryData<string> CaseNames()
    {
        var data = new TheoryData<string>();
        foreach (var wrapperCase in Cases)
        {
            data.Add(wrapperCase.Name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerCallsThePredicateAlwaysFalseOnlyWhereTheEngineReturnsNoRowsOnBothServers(string name)
    {
        var wrapperCase = Cases.Single(c => c.Name == name);
        Assert.Equal(2, fixture.Servers.Count);

        foreach (var server in fixture.Servers)
        {
            await using var connection = server.Connect();
            await connection.OpenAsync();
            var rows = 0;
            for (var attempt = 0; attempt < (wrapperCase.Empty ? 3 : RepeatsForVaryingValues) && rows == 0; attempt++)
            {
                await using var command = new SqlCommand($"EXEC dbo.{wrapperCase.Procedure};", connection);
                rows = (int)(await command.ExecuteScalarAsync())!;
            }

            Assert.True(wrapperCase.Empty == (rows == 0), $"{name} on {server.Label}: {rows} row(s), expected empty={wrapperCase.Empty}.");
        }

        foreach (var server in fixture.Servers)
        {
            var published = ScannedDatabaseFixture.PublishedLocations(
                server.Report, id => id == FindingRuleIds.CartesianJoinAlwaysFalseInnerJoinPredicateRuleId);
            var reported = published.Any(p => ScannedDatabaseFixture.NamesProcedure(p, wrapperCase.Procedure));
            Assert.True(wrapperCase.ExpectReported == reported, $"{name}: scanner reported={reported}, expected reported={wrapperCase.ExpectReported}.");
        }
    }
}
