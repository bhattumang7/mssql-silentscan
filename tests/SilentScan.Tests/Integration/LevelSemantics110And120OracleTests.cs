using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting;
using SilentScan.Core.Rules;
using SilentScan.Live;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class LevelSemantics110And120OracleTests : EngineDivergenceOracleTestBase
{
    [Fact]
    public async Task XmlExistNullPolarity_IncludesNullRowsAt100_ExcludesAt110()
    {
        await ExecuteAsync("CREATE TABLE dbo.Docs (Id INT NOT NULL PRIMARY KEY, Payload XML NULL);");
        await ExecuteAsync("INSERT INTO dbo.Docs (Id, Payload) VALUES (1, N'<a/>'), (2, N'<b/>'), (3, NULL);");

        const string query = "SELECT COUNT(*) FROM dbo.Docs WHERE Payload.exist('/a') = 0;";

        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 100;");
        Assert.Equal(2, await ScalarAsync<int>(query));

        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 110;");
        Assert.Equal(1, await ScalarAsync<int>(query));

        var (parsed, catalog) = Parse($"CREATE TABLE dbo.Docs (Id INT NOT NULL PRIMARY KEY, Payload XML NULL);\nGO\n{query}");
        catalog.CompatibilityLevel = 100;
        var at100 = Assert.Single(LevelSemanticsScanner.Scan(parsed, catalog), f => f.Kind == LevelSemanticsKind.XmlExistNullPolarity);
        Assert.True(at100.Advisory);

        catalog.CompatibilityLevel = 110;
        Assert.DoesNotContain(LevelSemanticsScanner.Scan(parsed, catalog), f => f.Kind == LevelSemanticsKind.XmlExistNullPolarity);
    }

    [Fact]
    public async Task SoundexAlgorithmChange_MatchesEngineAt100And110()
    {
        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 100;");
        Assert.Equal("A226", await ScalarAsync<string>("SELECT SOUNDEX('ASHCRAFT');"));
        Assert.Equal("A226", await ScalarAsync<string>("SELECT SOUNDEX('ashcraft');"));
        Assert.Equal("P123", await ScalarAsync<string>("SELECT SOUNDEX('Pfister');"));

        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 110;");
        Assert.Equal("A261", await ScalarAsync<string>("SELECT SOUNDEX('ASHCRAFT');"));
        Assert.Equal("A226", await ScalarAsync<string>("SELECT SOUNDEX('ashcraft');"));
        Assert.Equal("P236", await ScalarAsync<string>("SELECT SOUNDEX('Pfister');"));

        var (parsed, catalog) = Parse("SELECT SOUNDEX('ASHCRAFT'), SOUNDEX('ashcraft'), SOUNDEX('Pfister');");
        catalog.CompatibilityLevel = 100;
        var findings = LevelSemanticsScanner.Scan(parsed, catalog)
            .Where(f => f.Kind == LevelSemanticsKind.SoundexAlgorithmChange)
            .ToList();
        Assert.Equal(2, findings.Count);
        Assert.DoesNotContain(findings, f => f.Expression.Contains("ashcraft", StringComparison.Ordinal));

        catalog.CompatibilityLevel = 110;
        Assert.DoesNotContain(LevelSemanticsScanner.Scan(parsed, catalog), f => f.Kind == LevelSemanticsKind.SoundexAlgorithmChange);
    }

    [Fact]
    public async Task OpenXmlAliasDecimalScale_DropsScaleAt100_PreservesAt110()
    {
        await ExecuteAsync("CREATE TYPE dbo.MoneyAmount FROM DECIMAL(18, 4);");
        const string sql = """
            DECLARE @h INT;
            EXEC sp_xml_preparedocument @h OUTPUT, N'<r Amt="12.3456"/>';
            SELECT Amt FROM OPENXML(@h, '/r', 1) WITH (Amt dbo.MoneyAmount);
            EXEC sp_xml_removedocument @h;
            """;

        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 100;");
        Assert.Equal(12m, await ScalarAsync<decimal>(sql));

        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 110;");
        Assert.Equal(12.3456m, await ScalarAsync<decimal>(sql));

        var (parsed, catalog) = Parse($"CREATE TYPE dbo.MoneyAmount FROM DECIMAL(18, 4);\nGO\nSELECT Amt FROM OPENXML(@h, '/r', 1) WITH (Amt dbo.MoneyAmount);");
        catalog.CompatibilityLevel = 100;
        var finding = Assert.Single(LevelSemanticsScanner.Scan(parsed, catalog), f => f.Kind == LevelSemanticsKind.OpenXmlAliasDecimalScale);
        Assert.True(finding.Advisory);

        catalog.CompatibilityLevel = 110;
        Assert.DoesNotContain(LevelSemanticsScanner.Scan(parsed, catalog), f => f.Kind == LevelSemanticsKind.OpenXmlAliasDecimalScale);
    }

    [Fact]
    public async Task DateToStringLanguage_IgnoresLanguageAt110_UsesSessionLanguageAt120()
    {
        const string query = "SET LANGUAGE German; SELECT CONVERT(VARCHAR(30), CAST('2020-03-15' AS DATE), 106);";

        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 110;");
        var at110 = await ScalarAsync<string>(query);

        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 120;");
        var at120 = await ScalarAsync<string>(query);

        Assert.Equal("15 Mar 2020", at110);
        Assert.NotEqual(at110, at120);

        var (parsed, catalog) = Parse("SELECT CONVERT(VARCHAR(30), CAST('2020-03-15' AS DATE), 106);");
        catalog.CompatibilityLevel = 110;
        var finding = Assert.Single(LevelSemanticsScanner.Scan(parsed, catalog), f => f.Kind == LevelSemanticsKind.DateToStringLanguage);
        Assert.True(finding.Advisory);

        catalog.CompatibilityLevel = 120;
        Assert.DoesNotContain(LevelSemanticsScanner.Scan(parsed, catalog), f => f.Kind == LevelSemanticsKind.DateToStringLanguage);
    }

    [Fact]
    public async Task SchemaExpressions_PersistedComputedColumnCheckConstraintAndFilteredIndex_AreReportedAndClassifiedAsSilentResultChanges()
    {
        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 120;");
        await ExecuteAsync("""
            CREATE TABLE dbo.Events (
                Id INT NOT NULL PRIMARY KEY,
                CreatedAt DATETIME NOT NULL,
                Boundary DATETIME2(3) NOT NULL,
                MsPart AS DATEPART(millisecond, CreatedAt) PERSISTED,
                CONSTRAINT CK_NullStyle CHECK (CONVERT(INT, '5', NULL) = 5)
            );
            """);
        await ExecuteAsync("""
            CREATE NONCLUSTERED INDEX IX_Events_Filtered
            ON dbo.Events (Id)
            WHERE CreatedAt = CAST('2020-01-01T00:00:00.003' AS DATETIME2(3));
            """);

        var result = await LiveScanRunner.RunAsync(
            Options.BuildConnectionString(DatabaseName),
            migrationTarget: new CompatibilityMigrationTarget(170, LegacyCardinalityEstimation: false));

        var advisory = result.MigrationAdvisory;
        Assert.NotNull(advisory);
        Assert.Contains(advisory.SilentResultChanges, c => c.RuleId == FindingRuleIds.DatetimeSubsecondPartRuleId && c.SourcePath == "dbo.Events");
        Assert.Contains(advisory.SilentResultChanges, c => c.RuleId == FindingRuleIds.ConvertNullStyleRuleId && c.SourcePath == "dbo.Events");
        Assert.Contains(advisory.SilentResultChanges, c => c.RuleId == FindingRuleIds.DateTimeEqualityRuleId && c.SourcePath == "dbo.Events");
    }
}
