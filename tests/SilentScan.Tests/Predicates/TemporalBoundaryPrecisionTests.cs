using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class TemporalBoundaryPrecisionTests
{
    private static readonly string FixturesDir = Path.Combine(AppContext.BaseDirectory, "fixtures", "tier1");

    private static IReadOnlyList<TemporalBoundaryPrecisionFinding> ScanFixture(string fileName)
    {
        var sql = File.ReadAllText(Path.Combine(FixturesDir, fileName));
        var parseResult = SqlScriptParser.ParseText(fileName, sql);
        Assert.False(parseResult.HasErrors, string.Join("; ", parseResult.Errors.Select(e => e.Message)));

        var catalog = CatalogBuilder.Build([parseResult]);
        var lineage = LineageResolver.Resolve(catalog, [parseResult]);

        return NonSargablePredicateScanner.ScanFull(parseResult, catalog, lineage).TemporalBoundaryFindings;
    }

    private static IReadOnlyList<TemporalBoundaryPrecisionFinding> ScanSql(string upperBound)
    {
        var sql = $"CREATE TABLE dbo.Events (Id INT NOT NULL, OccurredAt DATETIME2(7) NOT NULL);{Environment.NewLine}GO{Environment.NewLine}SELECT Id FROM dbo.Events WHERE OccurredAt BETWEEN '2024-01-01' AND '{upperBound}';";
        var parseResult = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(parseResult.HasErrors, string.Join("; ", parseResult.Errors.Select(e => e.Message)));

        var catalog = CatalogBuilder.Build([parseResult]);
        var lineage = LineageResolver.Resolve(catalog, [parseResult]);

        return NonSargablePredicateScanner.ScanFull(parseResult, catalog, lineage).TemporalBoundaryFindings;
    }

    [Theory]
    [InlineData("2024-01-01 17:00")]
    [InlineData("2024-01-01 17:00:00")]
    [InlineData("2024-01-01 08:30:15.5")]
    [InlineData("2024-01-01 23:00:00")]
    public void ExplicitTimeOfDayThatIsNotTheEndOfTheDay_NeverFires(string upperBound)
    {
        Assert.Empty(ScanSql(upperBound));
    }

    [Theory]
    [InlineData("2024-01-01 23:59:59")]
    [InlineData("2024-01-01 23:59")]
    [InlineData("2024-01-01 23:59:59.999")]
    [InlineData("2024-01-01 23:59:59.997")]
    [InlineData("2024-01-01")]
    public void EndOfTheDayOrBareDateUpperBound_StillFires(string upperBound)
    {
        Assert.Single(ScanSql(upperBound));
    }

    [Fact]
    public void ThreeDigitBoundaryAgainstDateTime2Scale7_Fires()
    {
        var findings = ScanFixture("TEMPORAL_BOUNDARY_PRECISION_fires.sql");

        var finding = Assert.Single(findings);
        Assert.Equal("dbo.Events", finding.TableQualifiedName);
        Assert.Equal("OccurredAt", finding.ColumnName);
        Assert.Equal(7, finding.ColumnScale);
        Assert.Equal(3, finding.BoundaryLiteralFractionalDigits);
        Assert.Equal("2024-12-31 23:59:59.997", finding.BoundaryLiteralText);
    }

    [Fact]
    public void RangeComparisonInsteadOfBetween_NeverFires()
    {
        var findings = ScanFixture("TEMPORAL_BOUNDARY_PRECISION_clean.sql");

        Assert.Empty(findings);
    }

    [Fact]
    public void BoundaryMatchesColumnScaleExactly_NeverFires()
    {
        var findings = ScanFixture("TEMPORAL_BOUNDARY_PRECISION_matching_scale_clean.sql");

        Assert.Empty(findings);
    }

    [Fact]
    public void BareDateBoundaryWithNoTimePortion_FiresWithZeroFractionalDigits()
    {

        const string sql = """
            CREATE TABLE dbo.Sessions (Id INT NOT NULL PRIMARY KEY, StartedAt DATETIME2(3) NOT NULL);
            SELECT Id FROM dbo.Sessions WHERE StartedAt BETWEEN '2024-01-01' AND '2024-06-30';
            """;
        var parseResult = SqlScriptParser.ParseText("bare_date.sql", sql);
        Assert.False(parseResult.HasErrors);
        var catalog = CatalogBuilder.Build([parseResult]);
        var lineage = LineageResolver.Resolve(catalog, [parseResult]);

        var findings = NonSargablePredicateScanner.ScanFull(parseResult, catalog, lineage).TemporalBoundaryFindings;

        var finding = Assert.Single(findings);
        Assert.Equal(0, finding.BoundaryLiteralFractionalDigits);
        Assert.Equal(3, finding.ColumnScale);
    }

    [Fact]
    public void OrdinaryDateTimeColumn_NoDeclaredScale_NeverGuesses()
    {

        const string sql = """
            CREATE TABLE dbo.Legacy (Id INT NOT NULL PRIMARY KEY, OccurredAt DATETIME NOT NULL);
            SELECT Id FROM dbo.Legacy WHERE OccurredAt BETWEEN '2024-01-01' AND '2024-12-31 23:59:59.997';
            """;
        var parseResult = SqlScriptParser.ParseText("legacy.sql", sql);
        Assert.False(parseResult.HasErrors);
        var catalog = CatalogBuilder.Build([parseResult]);
        var lineage = LineageResolver.Resolve(catalog, [parseResult]);

        var findings = NonSargablePredicateScanner.ScanFull(parseResult, catalog, lineage).TemporalBoundaryFindings;

        Assert.Empty(findings);
    }

    [Fact]
    public void UpperBoundNotAStringLiteral_NeverFires()
    {

        const string sql = """
            CREATE TABLE dbo.Events (Id INT NOT NULL PRIMARY KEY, OccurredAt DATETIME2(7) NOT NULL);
            SELECT Id FROM dbo.Events WHERE OccurredAt BETWEEN '2024-01-01' AND GETDATE();
            """;
        var parseResult = SqlScriptParser.ParseText("nonliteral_bound.sql", sql);
        Assert.False(parseResult.HasErrors);
        var catalog = CatalogBuilder.Build([parseResult]);
        var lineage = LineageResolver.Resolve(catalog, [parseResult]);

        var findings = NonSargablePredicateScanner.ScanFull(parseResult, catalog, lineage).TemporalBoundaryFindings;

        Assert.Empty(findings);
    }

    [Fact]
    public void UnscaledDateTime2_DefaultsToScale7AndFires()
    {
        const string sql = """
            CREATE TABLE dbo.Events (Id INT NOT NULL PRIMARY KEY, OccurredAt DATETIME2 NOT NULL);
            SELECT Id FROM dbo.Events WHERE OccurredAt BETWEEN '2024-01-01' AND '2024-12-31 23:59:59.997';
            """;
        var parseResult = SqlScriptParser.ParseText("unscaled_dt2.sql", sql);
        Assert.False(parseResult.HasErrors);
        var catalog = CatalogBuilder.Build([parseResult]);
        var lineage = LineageResolver.Resolve(catalog, [parseResult]);

        var finding = Assert.Single(NonSargablePredicateScanner.ScanFull(parseResult, catalog, lineage).TemporalBoundaryFindings);
        Assert.Equal(7, finding.ColumnScale);
    }

    [Fact]
    public void ParenthesizedUpperBoundLiteral_StillFires()
    {
        const string sql = """
            CREATE TABLE dbo.Events (Id INT NOT NULL PRIMARY KEY, OccurredAt DATETIME2(3) NOT NULL);
            SELECT Id FROM dbo.Events WHERE OccurredAt >= '2024-01-01' AND OccurredAt <= ('2024-12-31');
            """;
        var parseResult = SqlScriptParser.ParseText("paren_bound.sql", sql);
        Assert.False(parseResult.HasErrors);
        var catalog = CatalogBuilder.Build([parseResult]);
        var lineage = LineageResolver.Resolve(catalog, [parseResult]);

        var finding = Assert.Single(NonSargablePredicateScanner.ScanFull(parseResult, catalog, lineage).TemporalBoundaryFindings);
        Assert.Equal("2024-12-31", finding.BoundaryLiteralText);
    }
}
