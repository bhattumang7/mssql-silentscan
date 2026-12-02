using Microsoft.Data.SqlClient;

namespace SilentScan.Tests.Predicates;

public sealed class TautologyWrappedOperandFixture : ScannedDatabaseFixture
{
    protected override string Script =>
        "CREATE TABLE dbo.Probe (i INT NOT NULL, d DECIMAL(5,2) NOT NULL, t VARCHAR(30) COLLATE Latin1_General_BIN2 NOT NULL);\n"
        + "CREATE INDEX IX_Probe_i ON dbo.Probe (i);\nCREATE INDEX IX_Probe_d ON dbo.Probe (d);\nCREATE INDEX IX_Probe_t ON dbo.Probe (t);\n"
        + "INSERT INTO dbo.Probe (i, d, t) SELECT TOP (1000) 5, 0.10, 'a' FROM sys.all_columns;\n"
        + "INSERT INTO dbo.Probe (i, d, t) SELECT TOP (1000) 5, 0.10, 'A' FROM sys.all_columns;\n"
        + "CREATE TABLE dbo.Single (i INT NOT NULL);\nCREATE INDEX IX_Single_i ON dbo.Single (i);\nINSERT INTO dbo.Single (i) VALUES (1);\nGO\n"
        + "CREATE PROCEDURE dbo.Case_Salted AS BEGIN SET NOCOUNT ON; SELECT COUNT(*) FROM dbo.Single WHERE "
        + "CHECKSUM(i, PWDENCRYPT('a')) > 0 AND CHECKSUM(i, PWDENCRYPT('a')) < 0; END\nGO\n"
        + string.Concat(TautologyWrappedOperandEngineAgreementTests.Cases.Select(c =>
            $"CREATE PROCEDURE dbo.{c.Procedure} AS BEGIN SET NOCOUNT ON; DECLARE @missing INT; DECLARE @word VARCHAR(5) = 'a'; SELECT COUNT(*) FROM dbo.Probe WHERE {c.Predicate}; END\nGO\n"))
        + string.Concat(TautologyWrappedOperandEngineAgreementTests.TriggerCases.Select(c =>
            $"CREATE TABLE dbo.{c.Name}_Source (i INT NOT NULL, code VARCHAR(30) NOT NULL, f FLOAT NOT NULL);\n"
            + $"CREATE TABLE dbo.{c.Name}_Rest (i INT NOT NULL, code VARCHAR(30) NOT NULL, f FLOAT NOT NULL);\nGO\n"
            + $"CREATE TRIGGER dbo.{c.Trigger} ON dbo.{c.Name}_Source INSTEAD OF INSERT AS BEGIN SET NOCOUNT ON; "
            + $"INSERT INTO dbo.{c.Name}_Source (i, code, f) SELECT i, code, f FROM inserted WHERE {c.First}; "
            + $"INSERT INTO dbo.{c.Name}_Rest (i, code, f) SELECT i, code, f FROM inserted WHERE {c.Second}; END\nGO\n"));
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1FunctionWrappedColumnRuleId)]
[Trait("Rule", FindingRuleIds.TriggerCorrectnessInsteadOfInsertFilteredNoRejectPathRuleId)]
public sealed class TautologyWrappedOperandEngineAgreementTests(TautologyWrappedOperandFixture fixture)
    : IClassFixture<TautologyWrappedOperandFixture>
{
    private const int RepeatsForVaryingValues = 100;

    internal sealed record BranchCase(string Name, string Predicate, int Findings)
    {
        public string Procedure => "Case_" + Name;

        public bool EveryBranchMatters => Findings > 0;
    }

    internal sealed record TriggerCase(string Name, string First, string Second, string Row, bool RowCanBeLost)
    {
        public string Trigger => "Trigger_" + Name;
    }

    internal static readonly BranchCase[] Cases =
    [
        new("NewIdEitherSide", "CHECKSUM(NEWID(), i) <= 0 OR CHECKSUM(NEWID(), i) > 0", 2),
        new("NewIdOverlapping", "CHECKSUM(NEWID(), i) > 0 OR CHECKSUM(NEWID(), i) > 100", 2),
        new("SaltedEitherSide", "CHECKSUM(ENCRYPTBYPASSPHRASE('k', t)) <= 0 OR CHECKSUM(ENCRYPTBYPASSPHRASE('k', t)) > 0", 2),
        new("FloatEitherSide", "SQRT(i) < 2.23606797749978981 OR SQRT(i) > 2.2360679774997898", 2),
        new("ParsedPartEitherSide", "PARSENAME(t, 2) = 'a' OR PARSENAME(t, 2) <> 'a'", 2),
        new("MissingAddend", "CAST(i + @missing AS BIGINT) > 0 OR CAST(i + @missing AS BIGINT) <= 0", 2),
        new("CollatedAbsorption", "t COLLATE Latin1_General_CI_AS = @word AND (t = @word OR UPPER(t) = 'z')", 1),
        new("BetweenBesideOther", "i BETWEEN 1 AND 2 OR UPPER(t) = 'z'", 1),
        new("BetweenWithComplement", "i BETWEEN 1 AND 9 OR i < 1 OR i > 9 OR UPPER(t) = 'z'", 0),
        new("AbsoluteEitherSide", "ABS(i) <= 0 OR ABS(i) > 0", 0),
        new("PositionEitherSide", "CHARINDEX('a', t) <= 0 OR CHARINDEX('a', t) > 0", 0),
        new("DegreesEitherSide", "DEGREES(i) <= 0 OR DEGREES(i) > 0", 0),
        new("UpperEitherSide","UPPER(t) = 'A' OR UPPER(t) <> 'A'", 0),
        new("PlainAbsorption", "t = @word AND (t = @word OR UPPER(t) = 'z')", 0),
    ];

    internal static readonly TriggerCase[] TriggerCases =
    [
        new("ParsedPart", "PARSENAME(code, 2) = 'a'", "PARSENAME(code, 2) <> 'a'", "(1, 'x', 1)", true),
        new("NewId", "CHECKSUM(NEWID(), i) > 0", "CHECKSUM(NEWID(), i) <= 0", "(1, 'x', 1)", true),
        new("FloatBarelyApart", "f < 0.10000000000000000001", "f > 0.1", "(1, 'x', 0.1)", true),
        new("BetweenAlone", "i BETWEEN 1 AND 2", "i > 100", "(50, 'x', 1)", true),
        new("BetweenComplement", "i BETWEEN 1 AND 9", "i < 1 OR i > 9", "(50, 'x', 1)", false),
        new("Absolute", "ABS(i) > 0", "ABS(i) <= 0", "(1, 'x', 1)", false),
        new("Column", "i > 0", "i <= 0", "(1, 'x', 1)", false),
        new("FloatColumn", "f > 0", "f <= 0", "(1, 'x', 1)", false),
        new("NationalBesideNarrow", "code = 'ss'", "code <> N'ss'", "(1, NCHAR(223), 1)", true),
        new("NationalBothSides", "code = N'ss'", "code <> N'ss'", "(1, NCHAR(223), 1)", false),
    ];

    [Fact]
    public async Task ScannerKeepsFindingsOnAPredicateThatReadsASaltedHashTwiceBecauseTheEngineReturnsRowsOnBothServers()
    {
        Assert.Equal(2, fixture.Servers.Count);

        foreach (var server in fixture.Servers)
        {
            await using var connection = server.Connect();
            await connection.OpenAsync();
            var rows = 0;
            for (var attempt = 0; attempt < RepeatsForVaryingValues && rows == 0; attempt++)
            {
                rows = await CountAsync(connection, "EXEC dbo.Case_Salted;");
            }

            Assert.True(rows > 0, $"{server.Label}: no row in {RepeatsForVaryingValues} attempts.");
        }

        foreach (var server in fixture.Servers)
        {
            var published = ScannedDatabaseFixture.PublishedLocations(
                server.Report, id => id.StartsWith("silentscan/tier1/", StringComparison.Ordinal));
            Assert.Equal(2, published.Count(p => ScannedDatabaseFixture.NamesProcedure(p, "Case_Salted")));
        }
    }

    public static TheoryData<string> CaseNames()
    {
        var data = new TheoryData<string>();
        foreach (var branchCase in Cases)
        {
            data.Add(branchCase.Name);
        }

        return data;
    }

    public static TheoryData<string> TriggerCaseNames()
    {
        var data = new TheoryData<string>();
        foreach (var triggerCase in TriggerCases)
        {
            data.Add(triggerCase.Name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerKeepsWrappedBranchesThatTheEngineStillFiltersByOnBothServers(string name)
    {
        var branchCase = Cases.Single(c => c.Name == name);
        Assert.Equal(2, fixture.Servers.Count);

        foreach (var server in fixture.Servers)
        {
            await using var connection = server.Connect();
            await connection.OpenAsync();
            var total = await CountAsync(connection, "SELECT COUNT(*) FROM dbo.Probe;");
            var baseline = name.EndsWith("Absorption", StringComparison.Ordinal)
                ? await CountAsync(
                    connection,
                    "DECLARE @word VARCHAR(5) = 'a'; SELECT COUNT(*) FROM dbo.Probe WHERE "
                    + branchCase.Predicate[..branchCase.Predicate.IndexOf(" AND ", StringComparison.Ordinal)] + ";")
                : total;
            var rows = await CountAsync(connection, $"EXEC dbo.{branchCase.Procedure};");
            Assert.True(branchCase.EveryBranchMatters == (rows < baseline), $"{name} on {server.Label}: {rows} of {baseline} row(s).");
        }

        foreach (var server in fixture.Servers)
        {
            var published = ScannedDatabaseFixture.PublishedLocations(
                server.Report, id => id.StartsWith("silentscan/tier1/", StringComparison.Ordinal));
            var reported = published.Count(p => ScannedDatabaseFixture.NamesProcedure(p, branchCase.Procedure));
            Assert.True(branchCase.Findings == reported, $"{name}: {reported} finding(s), expected {branchCase.Findings}.");
        }
    }

    [Theory]
    [MemberData(nameof(TriggerCaseNames))]
    public async Task ScannerTreatsTwoFilteredInsertsAsExhaustiveOnlyWhereTheEngineLosesNoRowOnBothServers(string name)
    {
        var triggerCase = TriggerCases.Single(c => c.Name == name);
        Assert.Equal(2, fixture.Servers.Count);

        foreach (var server in fixture.Servers)
        {
            await using var connection = server.Connect();
            await connection.OpenAsync();
            var lost = false;
            for (var attempt = 0; attempt < RepeatsForVaryingValues && !lost; attempt++)
            {
                var kept = await CountAsync(
                    connection,
                    $"SET NOCOUNT ON; BEGIN TRANSACTION; INSERT INTO dbo.{name}_Source (i, code, f) VALUES {triggerCase.Row}; "
                    + $"DECLARE @kept INT = (SELECT COUNT(*) FROM dbo.{name}_Source) + (SELECT COUNT(*) FROM dbo.{name}_Rest); ROLLBACK; SELECT @kept;");
                lost = kept == 0;
            }

            Assert.True(triggerCase.RowCanBeLost == lost, $"{name} on {server.Label}: row lost={lost}.");
        }

        foreach (var server in fixture.Servers)
        {
            var published = ScannedDatabaseFixture.PublishedLocations(
                server.Report, id => id == FindingRuleIds.TriggerCorrectnessInsteadOfInsertFilteredNoRejectPathRuleId);
            var reported = published.Any(p => ScannedDatabaseFixture.NamesProcedure(p, triggerCase.Trigger));
            Assert.True(triggerCase.RowCanBeLost == reported, $"{name}: scanner reported={reported}, expected reported={triggerCase.RowCanBeLost}.");
        }
    }

    private static async Task<int> CountAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        return (int)(await command.ExecuteScalarAsync())!;
    }
}
