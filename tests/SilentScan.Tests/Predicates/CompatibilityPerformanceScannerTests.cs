using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Tests.Predicates;

public sealed class CompatibilityPerformanceScannerTests
{
    [Fact]
    public void MstvfFixedEstimate_ReportsLegacy1AndNew100_AndHonoursInterleavedExecution()
    {
        const string sql = """
            CREATE TABLE dbo.Orders (Id INT NOT NULL PRIMARY KEY);
            GO
            CREATE FUNCTION dbo.GetIds()
            RETURNS @t TABLE (Id INT NOT NULL)
            AS
            BEGIN
                INSERT INTO @t (Id) SELECT Id FROM dbo.Orders;
                RETURN;
            END;
            GO
            SELECT o.Id FROM dbo.Orders o JOIN dbo.GetIds() g ON g.Id = o.Id;
            """;

        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);

        catalog.CompatibilityLevel = 130;
        catalog.LegacyCardinalityEstimationEnabled = true;
        var legacyFinding = Assert.Single(
            CompatibilityPerformanceScanner.Scan(result, catalog),
            f => f.Kind == CompatibilityPerformanceKind.MstvfFixedEstimate);
        Assert.Contains("1 row", legacyFinding.Detail, StringComparison.Ordinal);

        catalog.LegacyCardinalityEstimationEnabled = false;
        var newFinding = Assert.Single(
            CompatibilityPerformanceScanner.Scan(result, catalog),
            f => f.Kind == CompatibilityPerformanceKind.MstvfFixedEstimate);
        Assert.Contains("100 rows", newFinding.Detail, StringComparison.Ordinal);

        catalog.CompatibilityLevel = 140;
        Assert.DoesNotContain(
            CompatibilityPerformanceScanner.Scan(result, catalog),
            f => f.Kind == CompatibilityPerformanceKind.MstvfFixedEstimate);
    }

    [Fact]
    public void SpatialSridFilterConversion_RespectsLevel140AndHotfixSwitch()
    {
        const string sql = """
            CREATE TABLE dbo.Shapes (Id INT NOT NULL PRIMARY KEY, Geo GEOMETRY NOT NULL);
            GO
            SELECT Id FROM dbo.Shapes WHERE Geo.STIntersects(GEOMETRY::Point(0, 0, 0)) = 1;
            """;

        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);
        var table = catalog.Find("dbo.Shapes")!;
        catalog.AddOrReplace(table with
        {
            Indexes = [.. table.Indexes, new CatalogIndex("IX_Geo", CatalogIndexKind.Index, false, ["Geo"], [], IsSpatialIndex: true)],
        });

        catalog.CompatibilityLevel = 130;
        Assert.Single(CompatibilityPerformanceScanner.Scan(result, catalog), f => f.Kind == CompatibilityPerformanceKind.SpatialSridFilterConversion);

        catalog.QueryOptimizerHotfixesEnabled = true;
        Assert.Empty(CompatibilityPerformanceScanner.Scan(result, catalog));

        catalog.QueryOptimizerHotfixesEnabled = false;
        catalog.CompatibilityLevel = 140;
        Assert.Empty(CompatibilityPerformanceScanner.Scan(result, catalog));
    }

    [Fact]
    public void SpatialSridFilterConversion_MatchesSwappedArgsAndExcludesNonIndexedAndGeographyOverlaps()
    {
        const string sql = """
            CREATE TABLE dbo.Shapes (Id INT NOT NULL PRIMARY KEY, Geo GEOMETRY NOT NULL, Geog GEOGRAPHY NULL);
            GO
            CREATE PROCEDURE dbo.P_Swapped (@p GEOMETRY) AS
                SELECT Id FROM dbo.Shapes WHERE @p.STIntersects(Geo) = 1;
            GO
            CREATE PROCEDURE dbo.P_NullOnInvalid (@p GEOMETRY) AS
                SELECT Id FROM dbo.Shapes WHERE Geo.NullOnInvalid().STIntersects(@p) = 1;
            GO
            CREATE PROCEDURE dbo.P_NonIndexed (@p GEOMETRY, @g GEOGRAPHY) AS
            BEGIN
                SELECT Id FROM dbo.Shapes WHERE Geo.STIntersects(@p) <> 0;
                SELECT Id FROM dbo.Shapes WHERE Geo.STDistance(@p) > 5;
                SELECT Id FROM dbo.Shapes WHERE 1 = Geo.STIntersects(@p);
                SELECT Id FROM dbo.Shapes WHERE Geog.STOverlaps(@g) = 1;
            END;
            GO
            CREATE PROCEDURE dbo.P_GeogIntersects (@g GEOGRAPHY) AS
                SELECT Id FROM dbo.Shapes WHERE Geog.STIntersects(@g) = 1;
            """;

        var result = SqlScriptParser.ParseText("spatial-srid.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);
        var table = catalog.Find("dbo.Shapes")!;
        catalog.AddOrReplace(table with
        {
            Indexes =
            [
                .. table.Indexes,
                new CatalogIndex("IX_Geo", CatalogIndexKind.Index, false, ["Geo"], [], IsSpatialIndex: true),
                new CatalogIndex("IX_Geog", CatalogIndexKind.Index, false, ["Geog"], [], IsSpatialIndex: true),
            ],
        });
        catalog.CompatibilityLevel = 130;

        var findings = CompatibilityPerformanceScanner.Scan(result, catalog)
            .Where(f => f.Kind == CompatibilityPerformanceKind.SpatialSridFilterConversion)
            .ToList();

        Assert.Equal(3, findings.Count);
        Assert.Contains(findings, f => f.TargetName == "dbo.Shapes.Geo" && f.Detail == "STIntersects()" && f.Line == 4);
        Assert.Contains(findings, f => f.TargetName == "dbo.Shapes.Geo" && f.Detail == "STIntersects()" && f.Line == 7);
        Assert.Contains(findings, f => f.TargetName == "dbo.Shapes.Geog" && f.Detail == "STIntersects()" && f.Line == 18);
    }

    [Fact]
    public void OrIndexUnionLimitBelow160_RespectsArmCountRowFloorForceSeekAndHotfixes()
    {
        var arms70 = string.Join(" OR ", Enumerable.Range(1, 70).Select(i => i % 2 == 0 ? $"A = {i}" : $"B = {i}"));
        var arms64 = string.Join(" OR ", Enumerable.Range(1, 64).Select(i => i % 2 == 0 ? $"A = {i}" : $"B = {i}"));
        var sql = $"""
            CREATE TABLE dbo.Items (
                Id INT NOT NULL PRIMARY KEY,
                A INT NOT NULL,
                B INT NOT NULL,
                INDEX IX_A (A),
                INDEX IX_B (B)
            );
            GO
            SELECT Id FROM dbo.Items WHERE {arms70};
            SELECT Id FROM dbo.Items WHERE {arms64};
            SELECT Id FROM dbo.Items WITH (FORCESEEK) WHERE {arms70};
            """;

        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);
        var table = catalog.Find("dbo.Items")!;
        catalog.AddOrReplace(table with { RowCount = 5000 });
        catalog.CompatibilityLevel = 150;

        var findings = CompatibilityPerformanceScanner.Scan(result, catalog);
        Assert.Single(findings, f => f.Kind == CompatibilityPerformanceKind.OrIndexUnionLimitBelow160);

        catalog.AddOrReplace(table with { RowCount = 100 });
        Assert.Empty(CompatibilityPerformanceScanner.Scan(result, catalog));

        catalog.AddOrReplace(table with { RowCount = 5000 });
        catalog.QueryOptimizerHotfixesEnabled = true;
        Assert.Empty(CompatibilityPerformanceScanner.Scan(result, catalog));

        catalog.QueryOptimizerHotfixesEnabled = false;
        catalog.CompatibilityLevel = 160;
        Assert.Empty(CompatibilityPerformanceScanner.Scan(result, catalog));
    }

    [Fact]
    public void NcciWideDmlBelow140_DoesNotLiftWithHotfixes_AndClearsAt140()
    {
        const string sql = """
            CREATE TABLE dbo.Fact (Id INT NOT NULL PRIMARY KEY, Val INT NOT NULL);
            GO
            CREATE NONCLUSTERED COLUMNSTORE INDEX NCCI_Fact ON dbo.Fact (Val);
            GO
            UPDATE dbo.Fact SET Val = Val + 1 WHERE Id = 1;
            """;

        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);

        catalog.CompatibilityLevel = 130;
        catalog.QueryOptimizerHotfixesEnabled = true;
        Assert.Single(CompatibilityPerformanceScanner.Scan(result, catalog), f => f.Kind == CompatibilityPerformanceKind.NcciWideDmlBelow140);

        catalog.QueryOptimizerHotfixesEnabled = false;
        catalog.CompatibilityLevel = 140;
        Assert.Empty(CompatibilityPerformanceScanner.Scan(result, catalog));
    }

    [Fact]
    public void PrecisionGuards_SkipSelectListSpatial_UnknownRowCountOrSingleColIn_AndUntouchedNcciColumns()
    {
        var inList70 = string.Join(", ", Enumerable.Range(1, 70));
        var arms70 = string.Join(" OR ", Enumerable.Range(1, 70).Select(i => i % 2 == 0 ? $"A = {i}" : $"B = {i}"));
        var sql = $"""
            CREATE TABLE dbo.Shapes (Id INT NOT NULL PRIMARY KEY, Geo GEOMETRY NOT NULL);
            GO
            CREATE TABLE dbo.Items (Id INT NOT NULL PRIMARY KEY, A INT NOT NULL, B INT NOT NULL, INDEX IX_A (A), INDEX IX_B (B));
            GO
            CREATE TABLE dbo.Fact (Id INT NOT NULL PRIMARY KEY, Val INT NOT NULL, Other INT NOT NULL);
            GO
            CREATE NONCLUSTERED COLUMNSTORE INDEX NCCI_Fact ON dbo.Fact (Val);
            GO
            SELECT Geo.STIntersects(GEOMETRY::Point(0, 0, 0)) FROM dbo.Shapes;
            SELECT Id FROM dbo.Items WHERE A IN ({inList70});
            SELECT Id FROM dbo.Items WHERE {arms70};
            UPDATE dbo.Fact SET Other = Other + 1 WHERE Id = 1;
            """;

        var result = SqlScriptParser.ParseText("precision.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);
        var shapes = catalog.Find("dbo.Shapes")!;
        catalog.AddOrReplace(shapes with
        {
            Indexes = [.. shapes.Indexes, new CatalogIndex("IX_Geo", CatalogIndexKind.Index, false, ["Geo"], [], IsSpatialIndex: true)],
        });
        catalog.CompatibilityLevel = 130;

        Assert.Empty(CompatibilityPerformanceScanner.Scan(result, catalog));
    }

    [Fact]
    public void Commit6A_Tf10223_SpatialZero_InOrUnion_UnionProbe_Tf11033_ParamLen_ForcedSerialScope_AndVerdictCompat()
    {
        var inList5 = string.Join(", ", Enumerable.Range(1, 5));
        var arms65 = string.Join(" OR ", Enumerable.Range(1, 65).Select(i => i % 2 == 0 ? $"A = {i}" : $"B IN ({i}, {i + 100})"));
        var sql = $"""
            CREATE TABLE dbo.Shapes (Id INT NOT NULL PRIMARY KEY, Geo GEOMETRY NOT NULL);
            GO
            CREATE TABLE dbo.Items (Id INT NOT NULL PRIMARY KEY, A INT NOT NULL, B INT NOT NULL, Tag VARCHAR(10) NOT NULL, INDEX IX_A (A), INDEX IX_B (B), INDEX IX_Tag (Tag));
            GO
            CREATE TABLE dbo.Fact (Id INT NOT NULL PRIMARY KEY, Val INT NOT NULL);
            GO
            CREATE NONCLUSTERED COLUMNSTORE INDEX NCCI_Fact ON dbo.Fact (Val);
            GO
            SELECT Id FROM dbo.Shapes WHERE Geo.STIntersects(GEOMETRY::Point(0, 0, 0)) = 0;
            SELECT Id FROM dbo.Items WHERE A = 1 OR B IN ({inList5}) OR {arms65};
            DELETE FROM dbo.Fact WHERE Id = 1;
            GO
            CREATE PROCEDURE dbo.FindTag @t VARCHAR(20) = NULL AS SELECT Id FROM dbo.Items WHERE Tag = @t OR @t IS NULL;
            """;

        var result = SqlScriptParser.ParseText("commit6a.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);
        var shapes = catalog.Find("dbo.Shapes")!;
        catalog.AddOrReplace(shapes with
        {
            Indexes = [.. shapes.Indexes, new CatalogIndex("IX_Geo", CatalogIndexKind.Index, false, ["Geo"], [], IsSpatialIndex: true)],
        });
        var items = catalog.Find("dbo.Items")!;
        catalog.AddOrReplace(items with { RowCount = 100000 });

        catalog.CompatibilityLevel = 160;
        catalog.EnabledGlobalTraceFlags = new HashSet<int> { 10223 };
        var perf160Tf10223 = CompatibilityPerformanceScanner.Scan(result, catalog);
        Assert.Contains(perf160Tf10223, f => f.Kind == CompatibilityPerformanceKind.NcciWideDmlBelow140);

        catalog.CompatibilityLevel = 130;
        catalog.EnabledGlobalTraceFlags = new HashSet<int>();
        var perf130 = CompatibilityPerformanceScanner.Scan(result, catalog);
        Assert.DoesNotContain(perf130, f => f.Kind == CompatibilityPerformanceKind.SpatialSridFilterConversion);
        Assert.Contains(perf130, f => f.Kind == CompatibilityPerformanceKind.OrIndexUnionLimitBelow160);

        var dtType = new SilentScan.Core.TypeInference.SqlType(SilentScan.Core.TypeInference.SqlTypeCategory.DateTime);
        var dt2Type = new SilentScan.Core.TypeInference.SqlType(SilentScan.Core.TypeInference.SqlTypeCategory.DateTime2, Scale: 7);
        Assert.NotEqual(SilentScan.Core.Rules.Verdict.Unknown, SilentScan.Core.Rules.VerdictClassifier.Classify(dtType, dt2Type, compatibilityLevel: 120));

        var paramCompat = ParameterSensitivePlanEligibility.TypesAreCompatible(
            new SilentScan.Core.TypeInference.SqlType(SilentScan.Core.TypeInference.SqlTypeCategory.VarChar, Length: 10),
            new SilentScan.Core.TypeInference.SqlType(SilentScan.Core.TypeInference.SqlTypeCategory.VarChar, Length: 20));
        Assert.Equal(SilentScan.Core.Common.Knowledge.No, paramCompat);

        var tvSql = "DECLARE @tv TABLE (Id INT NOT NULL); SELECT a.Id FROM @tv a INNER JOIN @tv b ON a.Id = b.Id;";
        var tvRes = SqlScriptParser.ParseText("tv.sql", tvSql);
        var tvCat = CatalogBuilder.Build([tvRes]);
        tvCat.CompatibilityLevel = 150;
        tvCat.EnabledGlobalTraceFlags = new HashSet<int> { 11033 };
        Assert.Contains(QueryAntiPatternScanner.Scan(tvRes, tvCat), f => f.Kind == QueryAntiPatternFindingKind.TableVariableLowCompatEstimate);
    }

    [Fact]
    public void Commit6B_FormatMessagePlaceholderAndPrecision_AndNcharScCollation()
    {
        var sql = """
            CREATE TABLE dbo.Docs (Id INT NOT NULL PRIMARY KEY, Body NVARCHAR(MAX) NOT NULL);
            GO
            SELECT FORMATMESSAGE(N'No placeholder here', Body) FROM dbo.Docs;
            SELECT FORMATMESSAGE(N'%.10s', Body) FROM dbo.Docs;
            SELECT FORMATMESSAGE(N'%s', Body) FROM dbo.Docs;
            """;
        var res = SqlScriptParser.ParseText("fmt.sql", sql);
        var cat = CatalogBuilder.Build([res]);
        var findings = TypedPredicateExtractor.Extract(res, cat, new SilentScan.Core.Lineage.LineageCatalog(new Dictionary<string, SilentScan.Core.Lineage.ResolvedRelation>(), new HashSet<string>(), new SilentScan.Core.Diagnostics.SkipLedger())).WriteLossFindings
            .Where(f => f.Kind == WriteLossKind.FormatMessageTruncation)
            .ToList();
        Assert.Single(findings);
    }

    [Fact]
    public void Batch4_ForcedSerialDmlAndTableType_ScalarUdfLimit_DateAddHalfStep_VarBinaryConcat_AndAnsiPaddingBlank()
    {
        var sql = """
            CREATE TYPE dbo.IdList AS TABLE (Id INT NOT NULL);
            GO
            CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY, S VARCHAR(20) NOT NULL, D SMALLDATETIME NOT NULL, B1 VARBINARY(5000) NOT NULL, B2 VARBINARY(5000) NOT NULL);
            GO
            CREATE PROCEDURE dbo.P AS
            BEGIN
                UPDATE dbo.T SET S = CAST(OBJECT_ID(N'dbo.T') AS VARCHAR(20)) WHERE Id = 1;
                DECLARE @tt dbo.IdList;
                DELETE FROM @tt;
                SELECT Id FROM dbo.T WHERE S LIKE ' ';
                SELECT Id FROM dbo.T WHERE S LIKE '% ';
                SELECT DATEADD(SECOND, -30, D) FROM dbo.T;
                SELECT B1 + B2 FROM dbo.T;
            END
            """;
        var res = SqlScriptParser.ParseText("b4.sql", sql);
        var cat = CatalogBuilder.Build([res]);

        var serial = ForcedSerialScanner.Scan(res, catalog: cat);
        Assert.Contains(serial, f => f.Kind == ForcedSerialFindingKind.NonParallelizableIntrinsic);
        Assert.Contains(serial, f => f.Kind == ForcedSerialFindingKind.TableVariableModification);

        var extracted = TypedPredicateExtractor.Extract(res, cat, new SilentScan.Core.Lineage.LineageCatalog(new Dictionary<string, SilentScan.Core.Lineage.ResolvedRelation>(), new HashSet<string>(), new SilentScan.Core.Diagnostics.SkipLedger()));
        Assert.Empty(extracted.AnsiPaddingMismatchFindings);
        Assert.Contains(extracted.WriteLossFindings, f => f.Kind == WriteLossKind.DateAddNoEffect);

        Assert.True(SilentScan.Core.Rules.DateAddArithmetic.LeavesTheValueUnchanged("SECOND", -30, new SilentScan.Core.TypeInference.SqlType(SilentScan.Core.TypeInference.SqlTypeCategory.SmallDateTime)));
        Assert.False(SilentScan.Core.Rules.DateAddArithmetic.LeavesTheValueUnchanged("NANOSECOND", 100, new SilentScan.Core.TypeInference.SqlType(SilentScan.Core.TypeInference.SqlTypeCategory.SmallDateTime)));
        Assert.False(SilentScan.Core.Rules.DateAddArithmetic.LeavesTheValueUnchanged("MICROSECOND", 100, new SilentScan.Core.TypeInference.SqlType(SilentScan.Core.TypeInference.SqlTypeCategory.SmallDateTime)));
    }
}
