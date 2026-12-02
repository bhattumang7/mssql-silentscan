using Microsoft.Data.SqlClient;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class NumericRoundAbortTryConversionFixture : ScannedDatabaseFixture
{
    protected override string Script =>
        """
        CREATE TABLE dbo.Amounts (D4 DECIMAL(10, 4) NOT NULL, D2 DECIMAL(10, 2) NOT NULL, M MONEY NOT NULL, Sm SMALLMONEY NOT NULL, F FLOAT NOT NULL, S VARCHAR(20) NOT NULL, N5 NUMERIC(12, 5) NOT NULL);
        GO
        INSERT INTO dbo.Amounts (D4, D2, M, Sm, F, S, N5) VALUES (0, 0, 0, 0, 0, '0', 0), (1.5, 1.5, 1.5, 1.5, 1.5, '1.5', 1.5);
        GO
        """ + "\n" + string.Concat(NumericRoundAbortTryConversionEngineAgreementTests.Cases.Select(c => $"CREATE PROCEDURE dbo.{c.Procedure} AS BEGIN {c.Body} END\nGO\n"));
}

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.WriteLossTryConversionRoundAbortRuleId)]
public sealed class NumericRoundAbortTryConversionEngineAgreementTests(NumericRoundAbortTryConversionFixture fixture) : IClassFixture<NumericRoundAbortTryConversionFixture>
{
    private const string Rule = "silentscan/write-loss/numeric-roundabort-try-conversion-null";

    private const string On = "SET NUMERIC_ROUNDABORT ON; ";

    internal sealed record Conversion(string Procedure, string Body, bool Reported, string Engine);

    private const string Nulls = "null";

    private const string Values = "value";

    private const string Fails = "error";

    internal static readonly Conversion[] Cases =
    [
        new("TryCastColumn", On + "SELECT TRY_CAST(D4 AS DECIMAL(10, 2)) FROM dbo.Amounts;", true, Nulls),
        new("TryConvertMoney", On + "SELECT TRY_CONVERT(DECIMAL(10, 2), M) FROM dbo.Amounts;", true, Nulls),
        new("TryConvertSmallMoneyWithStyle", On + "SELECT TRY_CONVERT(NUMERIC(10, 3), Sm, 1) FROM dbo.Amounts;", true, Nulls),
        new("TryCastToDefaultScale", On + "SELECT TRY_CAST(D2 AS DECIMAL) FROM dbo.Amounts;", true, Nulls),
        new("TryCastNumericToPrecisionOnly", On + "SELECT TRY_CAST(a.N5 AS NUMERIC(18)) FROM dbo.Amounts AS a;", true, Nulls),
        new("TryCastVariable", On + "DECLARE @v DECIMAL(9, 3) = 1.5; SELECT TRY_CAST(@v AS DECIMAL(9, 1));", true, Nulls),
        new("TryCastWithBothOverflowSettingsOff", "SET ANSI_WARNINGS OFF; SET ARITHABORT OFF; " + On + "SELECT TRY_CAST(D4 AS DECIMAL(10, 2)) FROM dbo.Amounts;", true, Nulls),
        new("SameScale", On + "SELECT TRY_CAST(D4 AS DECIMAL(12, 4)) FROM dbo.Amounts;", false, Values),
        new("WiderScale", On + "SELECT TRY_CAST(M AS DECIMAL(20, 6)) FROM dbo.Amounts;", false, Values),
        new("SettingOff", "SELECT TRY_CAST(D4 AS DECIMAL(10, 2)) FROM dbo.Amounts;", false, Values),
        new("SettingTurnedOffAgain", On + "SET NUMERIC_ROUNDABORT OFF; SELECT TRY_CAST(D4 AS DECIMAL(10, 2)) FROM dbo.Amounts;", false, Values),
        new("SettingOnOnlyInABranch", "IF EXISTS (SELECT 1 FROM dbo.Amounts WHERE D4 > 100) SET NUMERIC_ROUNDABORT ON; SELECT TRY_CAST(D4 AS DECIMAL(10, 2)) FROM dbo.Amounts;", false, Values),
        new("SettingOnAfterTheStatement", "SELECT TRY_CAST(D4 AS DECIMAL(10, 2)) FROM dbo.Amounts; " + On, false, Values),
        new("FloatSource", On + "SELECT TRY_CAST(F AS DECIMAL(10, 2)) FROM dbo.Amounts;", false, Values),
        new("IntegerTarget", On + "SELECT TRY_CAST(D4 AS INT) FROM dbo.Amounts;", false, Values),
        new("MoneyTarget", On + "SELECT TRY_CAST(N5 AS MONEY) FROM dbo.Amounts;", false, Values),
        new("PlainCastRaises", On + "SELECT CAST(D4 AS DECIMAL(10, 2)) FROM dbo.Amounts;", false, Fails),
    ];

    public static TheoryData<string> CaseNames()
    {
        var data = new TheoryData<string>();
        foreach (var conversion in Cases)
        {
            data.Add(conversion.Procedure);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task AConversionIsReportedExactlyWhereEveryValueComesBackNullWithoutAnError(string procedure)
    {
        var conversion = Cases.Single(c => c.Procedure == procedure);
        Assert.NotEmpty(fixture.Servers);

        foreach (var server in fixture.Servers)
        {
            await using var connection = server.Connect();
            await connection.OpenAsync();
            var observed = await ObserveAsync(connection, procedure);
            Assert.True(conversion.Engine == observed, $"{procedure} on {server.Label}: the engine gave {observed}, expected {conversion.Engine}.");

            var reported = ScannedDatabaseFixture.PublishedLocations(server.Report, id => id == Rule)
                .Any(location => ScannedDatabaseFixture.NamesProcedure(location, procedure));
            Assert.True(conversion.Reported == reported, $"{procedure} on {server.Label}: reported {reported}, expected {conversion.Reported}.");
        }
    }

    private const string DefinitionTable =
        "CREATE TABLE dbo.TvAmounts (D4 DECIMAL(10, 4) NOT NULL);\nGO\nINSERT INTO dbo.TvAmounts (D4) VALUES (1.5);\nGO\n";

    internal sealed record DefinitionCase(string Name, string[] Batches, string Query, string Engine, int Reported);

    internal static readonly DefinitionCase[] DefinitionCases =
    [
        new("AdHocBatchUnderTheSetting", [On, "SELECT TRY_CAST(D4 AS DECIMAL(10, 2)) AS V FROM dbo.TvAmounts;"], "SELECT 1 AS V;", Nulls, 1),
        new("ViewDefinedUnderTheSetting", [On, "CREATE VIEW dbo.TvView AS SELECT TRY_CAST(D4 AS DECIMAL(10, 2)) AS V FROM dbo.TvAmounts;"], "SELECT V FROM dbo.TvView;", Values, 0),
        new("InlineFunctionDefinedUnderTheSetting", [On, "CREATE FUNCTION dbo.TvInline () RETURNS TABLE AS RETURN SELECT TRY_CAST(D4 AS DECIMAL(10, 2)) AS V FROM dbo.TvAmounts;"], "SELECT V FROM dbo.TvInline();", Values, 0),
        new("ScalarFunctionDefinedUnderTheSetting", [On, "CREATE FUNCTION dbo.TvScalar (@x DECIMAL(10, 4)) RETURNS DECIMAL(10, 2) AS BEGIN RETURN TRY_CAST(@x AS DECIMAL(10, 2)); END"], "SELECT dbo.TvScalar(1.5) AS V;", Values, 0),
        new("ComputedColumnDefinedUnderTheSetting", [On, "CREATE TABLE dbo.TvComputed (D4 DECIMAL(10, 4) NOT NULL, C AS TRY_CAST(D4 AS DECIMAL(10, 2)));", "INSERT INTO dbo.TvComputed (D4) VALUES (1.5);"], "SELECT C AS V FROM dbo.TvComputed;", Values, 0),
    ];

    public static TheoryData<string> DefinitionCaseNames()
    {
        var data = new TheoryData<string>();
        foreach (var definition in DefinitionCases)
        {
            data.Add(definition.Name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(DefinitionCaseNames))]
    public async Task AModuleDefinedUnderTheSettingIsReportedOnlyWhereTheSettingStillAppliesWhenItRuns(string name)
    {
        var definition = DefinitionCases.Single(c => c.Name == name);
        Assert.NotEmpty(fixture.Servers);

        var parsed = SqlScriptParser.ParseText("script.sql", DefinitionTable + string.Join("\nGO\n", definition.Batches));
        Assert.False(parsed.HasErrors, string.Join("; ", parsed.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([parsed]);
        var reported = TypedPredicateExtractor.Extract(parsed, catalog, LineageResolver.Resolve(catalog, [parsed])).WriteLossFindings
            .Count(f => f.Kind == WriteLossKind.TryConversionNullUnderNumericRoundAbort);
        Assert.True(definition.Reported == reported, $"{name}: the scanner reported {reported}, expected {definition.Reported}.");

        foreach (var server in fixture.Servers)
        {
            await using var connection = server.Connect();
            await connection.OpenAsync();
            await ExecuteAsync(connection, "DROP VIEW IF EXISTS dbo.TvView; DROP FUNCTION IF EXISTS dbo.TvInline; DROP FUNCTION IF EXISTS dbo.TvScalar; DROP TABLE IF EXISTS dbo.TvComputed; DROP TABLE IF EXISTS dbo.TvAmounts;");
            string? observed = null;
            try
            {
                await ExecuteAsync(connection, "CREATE TABLE dbo.TvAmounts (D4 DECIMAL(10, 4) NOT NULL); INSERT INTO dbo.TvAmounts (D4) VALUES (1.5);");
                var lastBatch = definition.Batches[^1];
                foreach (var batch in definition.Batches)
                {
                    await ExecuteAsync(connection, batch);
                }

                if (definition.Name == "AdHocBatchUnderTheSetting")
                {
                    observed = await ObserveTextAsync(connection, lastBatch);
                }
                else
                {
                    await using var other = server.Connect();
                    await other.OpenAsync();
                    observed = await ObserveTextAsync(other, definition.Query);
                }
            }
            finally
            {
                await ExecuteAsync(connection, "SET NUMERIC_ROUNDABORT OFF; DROP VIEW IF EXISTS dbo.TvView; DROP FUNCTION IF EXISTS dbo.TvInline; DROP FUNCTION IF EXISTS dbo.TvScalar; DROP TABLE IF EXISTS dbo.TvComputed; DROP TABLE IF EXISTS dbo.TvAmounts;");
            }

            Assert.True(definition.Engine == observed, $"{name} on {server.Label}: the engine gave {observed}, expected {definition.Engine}.");
        }
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string> ObserveTextAsync(SqlConnection connection, string sql)
    {
        try
        {
            await using var command = new SqlCommand(sql, connection);
            await using var reader = await command.ExecuteReaderAsync();
            var values = new List<bool>();
            while (await reader.ReadAsync())
            {
                values.Add(reader.IsDBNull(0));
            }

            return values.Count > 0 && values.All(isNull => isNull) ? Nulls : Values;
        }
        catch (SqlException)
        {
            return Fails;
        }
    }

    private static async Task<string> ObserveAsync(SqlConnection connection, string procedure)
    {
        try
        {
            await using var command = new SqlCommand($"EXEC dbo.{procedure};", connection);
            await using var reader = await command.ExecuteReaderAsync();
            var values = new List<bool>();
            while (await reader.ReadAsync())
            {
                values.Add(reader.IsDBNull(0));
            }

            await reader.NextResultAsync();
            if (values.All(isNull => isNull))
            {
                return Nulls;
            }

            return values.Any(isNull => isNull) ? "mixed" : Values;
        }
        catch (SqlException)
        {
            return Fails;
        }
    }
}
