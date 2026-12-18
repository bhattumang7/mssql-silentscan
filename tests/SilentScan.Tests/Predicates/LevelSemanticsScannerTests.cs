using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Predicates;

public sealed class LevelSemanticsScannerTests
{
    private const string Schema = "CREATE TABLE dbo.T (A DATETIME NOT NULL, N DATETIME NULL, F FLOAT NOT NULL, B BIGINT NOT NULL, D2 DATETIME2(3) NOT NULL, D2Coarse DATETIME2(2) NOT NULL, Tm TIME(7) NOT NULL, S SMALLMONEY NOT NULL, Style INT NULL);\nGO\n";

    private static IReadOnlyList<LevelSemanticsFinding> Scan(string sql, int? level)
    {
        var result = SqlScriptParser.ParseText("test.sql", Schema + sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);
        catalog.CompatibilityLevel = level;
        return LevelSemanticsScanner.Scan(result, catalog);
    }

    [Theory]
    [InlineData("SELECT CONVERT(INT, '5', NULL) AS V;", 120, true)]
    [InlineData("SELECT TRY_CONVERT(INT, '5', NULL) AS V;", 120, true)]
    [InlineData("SELECT CONVERT(INT, '5', NULL) AS V;", 150, false)]
    public void NullStyleLiteral_FiresOnBothSidesOfTheBoundary(string sql, int level, bool advisory)
    {
        var finding = Assert.Single(Scan(sql, level), f => f.Kind == LevelSemanticsKind.ConvertNullStyle);

        Assert.Equal(advisory, finding.Advisory);
        Assert.Equal(level, finding.DatabaseLevel);
        Assert.Equal(FindingConfidence.High, finding.Confidence);
        Assert.Equal(SilentScan.Core.Rules.FindingRuleIds.ConvertNullStyleRuleId, finding.RuleId);
    }

    [Theory]
    [InlineData("SELECT CONVERT(VARCHAR(10), 5, NULL) AS V;")]
    [InlineData("SELECT CONVERT(DATE, '2020-01-02', NULL) AS V;")]
    [InlineData("SELECT CONVERT(INT, '5', 1) AS V;")]
    [InlineData("SELECT CONVERT(INT, NULL, NULL) AS V;")]
    public void NullStyle_StaysSilentWhereBothLevelsAgree(string sql)
    {
        Assert.Empty(Scan(sql, 120));
    }

    [Theory]
    [InlineData("SELECT CAST(CAST(0.0000001 AS FLOAT) AS DATETIME) AS V;", FindingConfidence.High, "1900-01-01 00:00:00.007 -> 1900-01-01 00:00:00.010")]
    [InlineData("SELECT CAST(45000.1 AS DATETIME) AS V;", FindingConfidence.High, "2023-03-17 02:23:59.997 -> 2023-03-17 02:24:00.000")]
    [InlineData("SELECT CAST(0.590625 AS SMALLDATETIME) AS V;", FindingConfidence.High, "1900-01-01 14:10 -> 1900-01-01 14:11")]
    [InlineData("SELECT CAST(F AS DATETIME) AS V FROM dbo.T;", FindingConfidence.Low, "Float(53) to DateTime")]
    public void NumericToDatetime_ReportsTheConstantOutcomeOrNamesTheDataDependency(string sql, FindingConfidence confidence, string detail)
    {
        var finding = Assert.Single(Scan(sql, 120));

        Assert.Equal(LevelSemanticsKind.NumericToDatetimeFraction, finding.Kind);
        Assert.Equal(confidence, finding.Confidence);
        Assert.Equal(detail, finding.Detail, ignoreCase: true);
        Assert.Equal(SilentScan.Core.Rules.FindingRuleIds.DatetimeConversionRoundingRuleId, finding.RuleId);
    }

    [Fact]
    public void NullStyleParameterAndNullableColumn_FireAtMediumConfidence()
    {
        var parameter = Scan("CREATE PROCEDURE dbo.P @s INT AS SELECT CONVERT(INT, '5', @s) AS V;", 120);
        var column = Scan("SELECT CONVERT(INT, '5', Style) AS V FROM dbo.T;", 120);

        Assert.Equal(FindingConfidence.Medium, Assert.Single(parameter).Confidence);
        Assert.Equal(FindingConfidence.Medium, Assert.Single(column).Confidence);
    }

    [Fact]
    public void NullStyle_UnknownLevelStaysSilent()
    {
        Assert.Empty(Scan("SELECT CONVERT(INT, '5', NULL) AS V;", null));
    }

    [Theory]
    [InlineData("SELECT DATEPART(millisecond, A) AS V FROM dbo.T;", FindingConfidence.Medium)]
    [InlineData("SELECT DATEDIFF(millisecond, A, N) AS V FROM dbo.T;", FindingConfidence.Medium)]
    [InlineData("SELECT DATEPART(millisecond, CAST('2020-01-01T00:00:00.007' AS DATETIME)) AS V;", FindingConfidence.High)]
    [InlineData("SELECT DATEPART(nanosecond, CAST('2020-01-01T00:00:00.003' AS DATETIME)) AS V;", FindingConfidence.High)]
    public void SubsecondPart_FiresBelowTheBoundary(string sql, FindingConfidence confidence)
    {
        var finding = Assert.Single(Scan(sql, 120));

        Assert.Equal(LevelSemanticsKind.DatetimeSubsecondPart, finding.Kind);
        Assert.True(finding.Advisory);
        Assert.Equal(confidence, finding.Confidence);
    }

    [Theory]
    [InlineData("SELECT DATEPART(millisecond, CAST('2020-01-01T00:00:00.010' AS DATETIME)) AS V;")]
    [InlineData("SELECT DATEPART(millisecond, CAST('2020-01-01T00:00:00.003' AS DATETIME)) AS V;")]
    [InlineData("SELECT DATEPART(second, A) AS V FROM dbo.T;")]
    [InlineData("SELECT DATEPART(millisecond, D2) AS V FROM dbo.T;")]
    [InlineData("SELECT DATEDIFF(millisecond, A, D2) AS V FROM dbo.T;")]
    [InlineData("SELECT DATEDIFF(millisecond, '2020-01-01T00:00:00.003', '2020-01-01T00:00:00.010') AS V;")]
    public void SubsecondPart_StaysSilentWhereBothLevelsAgree(string sql)
    {
        Assert.Empty(Scan(sql, 120));
    }

    [Fact]
    public void SubsecondPart_NeverFiresAtOrAboveTheBoundary()
    {
        Assert.Empty(Scan("SELECT DATEPART(millisecond, A) AS V FROM dbo.T;", 130));
    }

    [Theory]
    [InlineData("SELECT CAST(A AS INT) AS V FROM dbo.T;", LevelSemanticsKind.DatetimeIntegerNoon)]
    [InlineData("SELECT CAST(CAST('2020-01-01T11:59:59.997' AS DATETIME) AS INT) AS V;", LevelSemanticsKind.DatetimeIntegerNoon)]
    [InlineData("SELECT CAST(A AS DECIMAL(18, 4)) AS V FROM dbo.T;", LevelSemanticsKind.DatetimeExactNumeric)]
    [InlineData("SELECT CAST(A AS MONEY) AS V FROM dbo.T;", LevelSemanticsKind.DatetimeExactNumeric)]
    [InlineData("SELECT CAST(Tm AS DATETIME) AS V FROM dbo.T;", LevelSemanticsKind.TimeToDatetimeCarry)]
    [InlineData("SELECT CAST(Tm AS SMALLDATETIME) AS V FROM dbo.T;", LevelSemanticsKind.TimeToDatetimeCarry)]
    [InlineData("SELECT CAST(Tm AS DATETIME2(0)) AS V FROM dbo.T;", LevelSemanticsKind.TimeToDatetimeCarry)]
    [InlineData("SELECT CAST(F AS DECIMAL(38, 20)) AS V FROM dbo.T;", LevelSemanticsKind.FloatToDecimalDigits)]
    [InlineData("SELECT CAST(S * S AS MONEY) AS V FROM dbo.T;", LevelSemanticsKind.SmallmoneyProductSign)]
    [InlineData("SELECT ROUND(B, -20) AS V FROM dbo.T;", LevelSemanticsKind.BigintRoundLength)]
    [InlineData("SELECT CAST('-1' AS BIT) AS V;", LevelSemanticsKind.StringBitSignOrSpace)]
    [InlineData("SELECT CAST(' 1' AS BIT) AS V;", LevelSemanticsKind.StringBitSignOrSpace)]
    [InlineData("SELECT CAST(CAST(0.0000001 AS FLOAT) AS DATETIME) AS V;", LevelSemanticsKind.NumericToDatetimeFraction)]
    [InlineData("SELECT CAST(45000.1 AS DATETIME) AS V;", LevelSemanticsKind.NumericToDatetimeFraction)]
    [InlineData("SELECT CAST(-0.0000001 AS DATETIME) AS V;", LevelSemanticsKind.NumericToDatetimeFraction)]
    [InlineData("SELECT CONVERT(DATETIME, $45000.1) AS V;", LevelSemanticsKind.NumericToDatetimeFraction)]
    [InlineData("SELECT CAST(CAST(45000.1 AS SMALLMONEY) AS DATETIME) AS V;", LevelSemanticsKind.NumericToDatetimeFraction)]
    [InlineData("SELECT CAST(0.590625 AS SMALLDATETIME) AS V;", LevelSemanticsKind.NumericToDatetimeFraction)]
    [InlineData("SELECT CAST(F AS DATETIME) AS V FROM dbo.T;", LevelSemanticsKind.NumericToDatetimeFraction)]
    [InlineData("SELECT CAST(S AS DATETIME) AS V FROM dbo.T;", LevelSemanticsKind.NumericToDatetimeFraction)]
    [InlineData("SELECT A + F AS V FROM dbo.T;", LevelSemanticsKind.NumericToDatetimeFraction)]
    [InlineData("SELECT F + A AS V FROM dbo.T;", LevelSemanticsKind.NumericToDatetimeFraction)]
    [InlineData("SELECT A - F AS V FROM dbo.T;", LevelSemanticsKind.NumericToDatetimeFraction)]
    [InlineData("DECLARE @d DECIMAL(12, 1) = 45000.1; SELECT A + @d AS V FROM dbo.T;", LevelSemanticsKind.NumericToDatetimeFraction)]
    public void ConversionFamilies_FireBelowTheBoundary(string sql, LevelSemanticsKind kind)
    {
        var finding = Assert.Single(Scan(sql, 120), f => f.Kind == kind);

        Assert.True(finding.Advisory);
        Assert.Equal(120, finding.DatabaseLevel);
    }

    [Theory]
    [InlineData("SELECT CAST(CAST('2020-01-01T10:00:00.000' AS DATETIME) AS INT) AS V;")]
    [InlineData("SELECT CAST(A AS DECIMAL(18, 2)) AS V FROM dbo.T;")]
    [InlineData("SELECT CAST(A AS DATETIME2(3)) AS V FROM dbo.T;")]
    [InlineData("SELECT CAST(Tm AS DATETIME2(7)) AS V FROM dbo.T;")]
    [InlineData("SELECT CAST(F AS DECIMAL(10, 2)) AS V FROM dbo.T;")]
    [InlineData("SELECT CAST(F AS FLOAT) AS V FROM dbo.T;")]
    [InlineData("SELECT ROUND(B, -19) AS V FROM dbo.T;")]
    [InlineData("SELECT ROUND(F, -20) AS V FROM dbo.T;")]
    [InlineData("SELECT CAST('1' AS BIT) AS V;")]
    [InlineData("SELECT CAST('true' AS BIT) AS V;")]
    [InlineData("SELECT CAST('1 ' AS BIT) AS V;")]
    [InlineData("SELECT CAST(CAST(1 AS MONEY) * S AS MONEY) AS V FROM dbo.T;")]
    [InlineData("SELECT CAST(CAST(0.5 AS FLOAT) AS DATETIME) AS V;")]
    [InlineData("SELECT CAST(0.25 AS DATETIME) AS V;")]
    [InlineData("SELECT CAST(45000 AS DATETIME) AS V;")]
    [InlineData("SELECT CAST(CAST(45000 AS DECIMAL(10, 0)) AS DATETIME) AS V;")]
    [InlineData("SELECT CAST(0.1 AS SMALLDATETIME) AS V;")]
    [InlineData("SELECT CAST(F AS SMALLDATETIME) AS V FROM dbo.T;")]
    [InlineData("SELECT CAST(F AS DATETIME2(3)) AS V FROM dbo.T;")]
    [InlineData("SELECT A + 1 AS V FROM dbo.T;")]
    [InlineData("SELECT A + 0.5 AS V FROM dbo.T;")]
    [InlineData("SELECT F + F AS V FROM dbo.T;")]
    [InlineData("SELECT F - A AS V FROM dbo.T;")]
    public void ConversionFamilies_StayQuietWhereBothLevelsAgree(string sql)
    {
        Assert.Empty(Scan(sql, 120));
    }

    [Fact]
    public void ConversionFamilies_NeverFireAtOrAboveTheBoundary()
    {
        Assert.Empty(Scan("SELECT CAST(A AS INT) AS V, CAST('-1' AS BIT) AS W, ROUND(B, -20) AS X FROM dbo.T;", 130));
    }

    [Theory]
    [InlineData("SELECT 1 FROM dbo.T WHERE A < D2;", 120, true)]
    [InlineData("SELECT 1 FROM dbo.T WHERE D2 >= A;", 120, true)]
    [InlineData("SELECT 1 FROM dbo.T WHERE A BETWEEN D2 AND D2;", 120, true)]
    [InlineData("SELECT 1 FROM dbo.T WHERE A IN (D2);", 150, false)]
    [InlineData("SELECT 1 FROM dbo.T WHERE A = D2;", 150, false)]
    [InlineData("SELECT 1 FROM dbo.T AS x JOIN dbo.T AS y ON x.A < y.D2;", 120, true)]
    public void DateTimeComparison_FiresAccordingToTheLevel(string sql, int level, bool advisory)
    {
        var result = SqlScriptParser.ParseText("test.sql", Schema + sql);
        var catalog = CatalogBuilder.Build([result]);
        catalog.CompatibilityLevel = level;

        var finding = Assert.Single(DateTimeEqualityScanner.Scan(result, catalog));

        Assert.Equal(advisory, finding.Advisory);
    }

    [Theory]
    [InlineData("SELECT 1 FROM dbo.T WHERE A < D2;", 150)]
    [InlineData("SELECT 1 FROM dbo.T WHERE A BETWEEN D2 AND D2;", 150)]
    [InlineData("SELECT 1 FROM dbo.T WHERE A < D2Coarse;", 120)]
    [InlineData("SELECT 1 FROM dbo.T WHERE A < CAST(D2 AS DATETIME);", 120)]
    [InlineData("SELECT 1 FROM dbo.T WHERE A < CAST('2024-01-01T10:00:00.010' AS DATETIME2(3)) AND D2 = D2;", 120)]
    public void DateTimeComparison_StaysSilentWhereBothLevelsAgree(string sql, int level)
    {
        var result = SqlScriptParser.ParseText("test.sql", Schema + sql);
        var catalog = CatalogBuilder.Build([result]);
        catalog.CompatibilityLevel = level;

        Assert.Empty(DateTimeEqualityScanner.Scan(result, catalog));
    }

    [Fact]
    public void Level110Rules_FireBelow110_AndStaySilentAt110()
    {
        const string sql = """
            CREATE TYPE dbo.MoneyAmount FROM DECIMAL(18, 4);
            GO
            CREATE TABLE dbo.Docs (
                Id INT NOT NULL PRIMARY KEY,
                Payload XML NULL,
                NonNullPayload XML NOT NULL,
                DbcsName VARCHAR(20) COLLATE Japanese_CI_AS NOT NULL,
                LatinName VARCHAR(20) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL
            );
            GO
            SELECT Id
            FROM dbo.Docs
            WHERE Payload.exist('/a') = 0
              AND NonNullPayload.exist('/a') = 0;
            SELECT SUBSTRING(DbcsName, 5, 2), SUBSTRING(LatinName, 5, 2) FROM dbo.Docs;
            SELECT Amt FROM OPENXML(@h, '/r', 1) WITH (Amt dbo.MoneyAmount);
            SELECT SOUNDEX('ASHCRAFT'), SOUNDEX('ashcraft'), SOUNDEX('Pfister');
            """;

        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);
        catalog.CompatibilityLevel = 100;

        var at100 = LevelSemanticsScanner.Scan(result, catalog);
        Assert.Single(at100, f => f.Kind == LevelSemanticsKind.XmlExistNullPolarity);
        Assert.Single(at100, f => f.Kind == LevelSemanticsKind.DbcsSubstringEmptyVsNull);
        Assert.Single(at100, f => f.Kind == LevelSemanticsKind.OpenXmlAliasDecimalScale);
        Assert.Equal(3, at100.Count(f => f.Kind == LevelSemanticsKind.SoundexAlgorithmChange));

        catalog.CompatibilityLevel = 110;
        var at110 = LevelSemanticsScanner.Scan(result, catalog);
        Assert.Empty(at110);
    }

    [Fact]
    public void Level120Rules_FireBelow120_AndStaySilentAt120()
    {
        const string sql = """
            CREATE TABLE dbo.Target (Id INT NOT NULL PRIMARY KEY, Val INT NOT NULL);
            CREATE TABLE dbo.Source (Id INT NOT NULL PRIMARY KEY, Val INT NOT NULL);
            GO
            SELECT CONVERT(VARCHAR(20), CAST('2020-03-15' AS DATE), 106);
            SELECT CONVERT(VARCHAR(20), CAST('2020-03-15' AS DATE), 23);
            MERGE dbo.Target AS t
            USING dbo.Source AS s ON t.Id = s.Id
            WHEN MATCHED THEN UPDATE SET t.Val = s.Val
            OUTPUT $action;
            """;

        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);
        catalog.DefaultCollation = new Collation("SQL_Latin1_General_CP1_CS_AS", CollationSource.DatabaseDefaultFromDdl);
        catalog.CatalogCollation = new Collation("SQL_Latin1_General_CP1_CI_AS", CollationSource.DatabaseDefaultFromDdl);
        catalog.CompatibilityLevel = 110;

        var at110 = LevelSemanticsScanner.Scan(result, catalog);
        Assert.Single(at110, f => f.Kind == LevelSemanticsKind.DateToStringLanguage);
        Assert.Single(at110, f => f.Kind == LevelSemanticsKind.MergeActionCollation);

        catalog.CompatibilityLevel = 120;
        Assert.Empty(LevelSemanticsScanner.Scan(result, catalog));
    }

    [Fact]
    public void ScanSchemaExpressions_InspectsPersistedComputedColumnsChecksAndFilteredIndexes()
    {
        const string sql = """
            CREATE TABLE dbo.Events (
                Id INT NOT NULL PRIMARY KEY,
                CreatedAt DATETIME NOT NULL,
                MsPart AS DATEPART(millisecond, CreatedAt) PERSISTED,
                NonPersistedPart AS DATEPART(millisecond, CreatedAt),
                CONSTRAINT CK_NullStyle CHECK (CONVERT(INT, '5', NULL) = 5)
            );
            GO
            CREATE NONCLUSTERED INDEX IX_Events_Filtered
            ON dbo.Events (Id)
            WHERE CreatedAt = CAST('2020-01-01T00:00:00.003' AS DATETIME2(3));
            """;

        var result = SqlScriptParser.ParseText("schema.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);
        catalog.CompatibilityLevel = 120;

        var levelFindings = LevelSemanticsScanner.ScanSchemaExpressions(catalog);
        var dtFindings = DateTimeEqualityScanner.ScanSchemaExpressions(catalog);

        Assert.Single(levelFindings, f => f.Kind == LevelSemanticsKind.DatetimeSubsecondPart);
        Assert.Single(levelFindings, f => f.Kind == LevelSemanticsKind.ConvertNullStyle);
        Assert.Single(dtFindings);
    }

    [Fact]
    public void DatenameSubsecondPart_OnDatetimeBelowCompat130_Fires()
    {
        const string sql = "SELECT DATENAME(ms, CAST('2024-01-01 00:00:00.007' AS datetime));";
        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = new SilentScan.Core.Catalog.DatabaseCatalog { CompatibilityLevel = 120 };

        var findings = LevelSemanticsScanner.Scan(result, catalog);
        Assert.Single(findings, f => f.Kind == LevelSemanticsKind.DatetimeSubsecondPart && f.Detail.Contains("DATENAME", StringComparison.Ordinal));
    }

    [Fact]
    public void Batch8ALevel130Gaps_FireBelow130_AndRoundMoneyAndFloat()
    {
        const string sql = """
            DECLARE @f FLOAT = 0.00035e0;
            SELECT CONVERT(SMALLMONEY, 0x00000001, NULL),
                   CONVERT(DECIMAL(10, 2), CAST(1.23 AS SQL_VARIANT), NULL),
                   CAST(@f AS MONEY),
                   ROUND(CAST(0.15e0 AS FLOAT), 1),
                   ROUND(CAST(1 AS SMALLMONEY), -16);
            """;
        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = new SilentScan.Core.Catalog.DatabaseCatalog { CompatibilityLevel = 120 };

        var findings = LevelSemanticsScanner.Scan(result, catalog);
        Assert.Equal(2, findings.Count(f => f.Kind == LevelSemanticsKind.ConvertNullStyle));
        Assert.Single(findings, f => f.Kind == LevelSemanticsKind.FloatToDecimalDigits);
        Assert.Equal(2, findings.Count(f => f.Kind == LevelSemanticsKind.BigintRoundLength));
    }
}
